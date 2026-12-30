using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Skydive.Core;

/// <summary>Scores admitted speech. Explicit active mode may offer one isolated plan, never an input permit.</summary>
public sealed class CloudDecisionSidecar : IDisposable
{
    private const string Path = "/providers/microsoft/v1/systemone";
    private const double PredecessorInactivityTtlMs = UnactedVoiceFragmentBuffer.DefaultMaxWindowSeconds * 1000.0;
    private const double PredecessorMaxRetentionMs = 2.0 * PredecessorInactivityTtlMs;
    private static readonly Regex Words = new("[A-Za-z0-9]+", RegexOptions.NonBacktracking);
    private readonly object _gate = new();
    private readonly DecisionBackend _backend;
    private readonly AzureConnection? _connection;
    private readonly HttpClient? _http;
    private readonly ILocalDecisionPredictor? _localPredictor;
    private readonly ITelemetrySink _telemetry;
    private readonly Func<string?> _foreground;
    private readonly Func<double> _nowMs;
    private readonly string _deployment;
    private readonly string? _key;
    private readonly int _minElapsedMs, _cadenceMs, _timeoutMs;
    private readonly double _threshold;
    private readonly CancellationTokenSource _shutdown = new();
    private long _sequence;
    private long _evalSequence;
    private long _lastDeliveredEvalSeq;
    private Chain? _chain;
    private Sample? _latest;
    private Sample? _pending;
    private Sample? _inFlight;
    private Guid? _cloudRouteFlightToken;
    private double _lastPostMs = double.NegativeInfinity;
    private double _lastCloudRouteStartedMs = double.NegativeInfinity;
    private bool _draining, _disposed;
    private Task _drain = Task.CompletedTask;

    private sealed record Predecessor(string Uid, string? Text, double? CapturedMs);

    private sealed class Chain(long id, string uid, double startMs)
    {
        public long Id { get; } = id;
        public double StartMs { get; } = startMs;
        public string Uid { get; set; } = uid;
        public double? StoppedMs { get; set; }
        public double? LastPredecessorActivityMs { get; set; }
        public List<Predecessor> Predecessors { get; } = [];
        public string Partial { get; set; } = string.Empty;
        public string? LastScored { get; set; }
        public bool Claimed { get; set; }
    }

    private sealed record Sample(Chain Chain, string Uid, string Partial, (string Uid, string Text)[] Predecessors, string Text, double ElapsedMs)
    {
        public long EvalSeq { get; set; }
        public double? SentMs { get; set; }
        public int DeltaChars { get; set; }
        public Proposal? Proposal { get; set; }
    }

    internal sealed record Proposal(long ChainId, string Uid, string Partial,
        (string Uid, string Text)[] Predecessors, string App, double ElapsedMs,
        long EvalSeq = 0, bool SalvagedPostStop = false);

    internal bool IsActive { get; }
    internal DecisionBackend Backend => _backend;
    internal bool SupportsSemanticHandoffVerification
    {
        get
        {
            lock (_gate)
                return !_disposed && _backend == DecisionBackend.Local && IsActive && _localPredictor is not null;
        }
    }
    internal event Action<Proposal>? PlanSuggested;
    internal Task WhenIdle { get { lock (_gate) return _drain; } }

    public static CloudDecisionSidecar? FromEnvironment(AzureConnection cachedConnection, ITelemetrySink telemetry,
        Func<string?> foreground) => FromEnvironment(() => cachedConnection, telemetry, foreground);

    public static CloudDecisionSidecar? FromEnvironment(Func<AzureConnection> cachedConnectionFactory, ITelemetrySink telemetry,
        Func<string?> foreground) => TelemetryLogger.IsRunningUnderTestHarness ? null :
        Create(cachedConnectionFactory, telemetry, foreground, SkydiveEnvConfig.GetValue);

    internal static CloudDecisionSidecar? Create(AzureConnection connection, ITelemetrySink telemetry, Func<string?> foreground,
        Func<string, string?> read, HttpMessageHandler? handler = null, Func<double>? nowMs = null,
        ILocalDecisionPredictor? localPredictor = null) =>
        Create(() => connection, telemetry, foreground, read, handler, nowMs, localPredictor);

    internal static DecisionBackend ParseBackend(Func<string, string?> read)
    {
        string? raw = read(SkydiveEnvConfig.DecisionBackendEnvVar)?.Trim().ToLowerInvariant();
        return raw switch
        {
            null or "" or "cloud" => DecisionBackend.Cloud,
            "local" => DecisionBackend.Local,
            _ => DecisionBackend.Invalid
        };
    }

    internal static CloudDecisionSidecar? Create(Func<AzureConnection> connectionFactory, ITelemetrySink telemetry, Func<string?> foreground,
        Func<string, string?> read, HttpMessageHandler? handler = null, Func<double>? nowMs = null,
        ILocalDecisionPredictor? localPredictor = null)
    {
        CloudDecisionSidecar? Disabled(string reason)
        {
            telemetry.RecordEvent("voice.cloud_decision_disabled", 0, new Dictionary<string, object?> { ["reason"] = reason });
            return null;
        }

        DecisionBackend backend = ParseBackend(read);
        if (backend == DecisionBackend.Invalid)
            return Disabled("invalid_backend");

        string? mode = read("SKYDIVE_CLOUD_DECISION_MODE")?.Trim().ToLowerInvariant();
        if (mode is "off" or "0" or "false" or "no" or "disabled" or "none")
            return null;
        if (mode is not (null or "" or "shadow" or "observe" or "dryrun" or "dry_run" or "active"))
            return Disabled("unsupported_mode");

        Func<double> clock = nowMs ?? (() => Stopwatch.GetTimestamp() * 1000.0 / Stopwatch.Frequency);

        if (backend == DecisionBackend.Local)
        {
            Uri? localUri = LlamaGemmaDecisionClient.ResolveLoopbackLocalUrl(read(SkydiveEnvConfig.DecisionLocalUrlEnvVar));
            if (localUri is null)
                return Disabled("non_loopback_local_url");

            ILocalDecisionPredictor predictor = localPredictor ?? new LlamaGemmaDecisionClient(localUri, handler);
            // Windows safety invariant: local backend defaults to shadow (observe-only) unless active is explicitly configured!
            return new CloudDecisionSidecar(
                backend: DecisionBackend.Local,
                connection: null,
                localPredictor: predictor,
                telemetry: telemetry,
                foreground: foreground,
                endpoint: null,
                deployment: "gemma-local",
                key: null,
                active: mode == "active",
                read: read,
                handler: null,
                nowMs: clock);
        }

        string? deployment = read("SKYDIVE_DECISION_DEPLOYMENT")?.Trim();
        if (string.IsNullOrEmpty(deployment))
            return null;

        if (deployment.Length > 128 || deployment.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_' or '.')))
            return Disabled("invalid_deployment");
        if (ResolveEndpoint(read) is not { } endpoint)
            return Disabled("missing_or_untrusted_endpoint");
        string? key = read("SKYDIVE_DECISION_API_KEY")?.Trim();
        if (key?.Any(c => c is < '!' or > '~') == true)
            return Disabled("invalid_decision_key");

        return new CloudDecisionSidecar(
            backend: DecisionBackend.Cloud,
            connection: connectionFactory(),
            localPredictor: null,
            telemetry: telemetry,
            foreground: foreground,
            endpoint: endpoint,
            deployment: deployment,
            key: key,
            active: mode == "active",
            read: read,
            handler: handler ?? AzureConnection.CreateHandler(),
            nowMs: clock);
    }

    private CloudDecisionSidecar(
        DecisionBackend backend,
        AzureConnection? connection,
        ILocalDecisionPredictor? localPredictor,
        ITelemetrySink telemetry,
        Func<string?> foreground,
        Uri? endpoint,
        string deployment,
        string? key,
        bool active,
        Func<string, string?> read,
        HttpMessageHandler? handler,
        Func<double> nowMs)
    {
        _backend = backend;
        _connection = connection;
        _localPredictor = localPredictor;
        _telemetry = telemetry;
        _foreground = foreground;
        _nowMs = nowMs;
        _deployment = deployment;
        _key = key;
        IsActive = active;
        int Milliseconds(string name, int fallback, int min, int max) =>
            int.TryParse(read(name), NumberStyles.Integer, CultureInfo.InvariantCulture, out int value) &&
            value >= min && value <= max ? value : fallback;
        if (backend == DecisionBackend.Local)
        {
            _minElapsedMs = Milliseconds("SKYDIVE_DECISION_MIN_ELAPSED_MS", 0, 0, 60_000);
            _cadenceMs = Milliseconds("SKYDIVE_DECISION_CADENCE_MS", 0, 0, 60_000);
            _timeoutMs = Milliseconds("SKYDIVE_DECISION_TIMEOUT_MS", 850, 10, 3000);
            _threshold = ResolveLocalThreshold(read);
        }
        else
        {
            _minElapsedMs = Milliseconds("SKYDIVE_DECISION_MIN_ELAPSED_MS", 1200, 1200, 60_000);
            _cadenceMs = Milliseconds("SKYDIVE_DECISION_CADENCE_MS", 400, 400, 60_000);
            _timeoutMs = Milliseconds("SKYDIVE_DECISION_TIMEOUT_MS", 850, 10, 3000);
            _threshold = double.TryParse(read("SKYDIVE_DECISION_THRESHOLD"), NumberStyles.Float, CultureInfo.InvariantCulture,
                out double value) && double.IsFinite(value) && value is >= 0 and <= 1 ? value : 0.85;
            _http = new HttpClient(handler!)
            {
                BaseAddress = endpoint!,
                Timeout = TimeSpan.FromSeconds(3),
                MaxResponseContentBufferSize = 64 * 1024
            };
        }
    }

    private static double ResolveLocalThreshold(Func<string, string?> read)
    {
        if (double.TryParse(read(SkydiveEnvConfig.GemmaDecisionThresholdEnvVar), NumberStyles.Float, CultureInfo.InvariantCulture, out double gemmaVal) &&
            double.IsFinite(gemmaVal) && gemmaVal is > 0.0 and < 1.0)
        {
            return gemmaVal;
        }
        return 0.85;
    }

    internal void WarmUp()
    {
        if (_backend != DecisionBackend.Local || _localPredictor is null)
            return;
        lock (_gate)
        {
            if (_disposed)
                return;
        }
        _ = Task.Run(async () =>
        {
            try { await _localPredictor.WarmUpAsync(_shutdown.Token).ConfigureAwait(false); }
            catch { /* best-effort local slot pre-warm */ }
        }, CancellationToken.None);
    }

    /// <summary>
    /// Post-Final semantic compatibility verification (macOS #169/#172) strictly gated to
    /// <see cref="DecisionBackend.Local"/> + explicit <c>active</c> mode. Uses an independent
    /// CTS and bounded 350 ms monotonic budget without entering <c>DrainAsync</c> or touching
    /// <c>_inFlight</c>. Never runs on cloud or shadow modes.
    /// </summary>
    internal async Task<LocalHandoffVerdict> VerifyEarlyHandoffCompatibilityAsync(
        string dispatchedPartial,
        string finalTranscript,
        CancellationToken ct = default)
    {
        const double budgetMs = LlamaGemmaDecisionClient.DefaultHandoffTimeoutSeconds * 1000.0;
        ILocalDecisionPredictor? predictor;
        CancellationTokenSource? verifyCts = null;
        lock (_gate)
        {
            if (_disposed || _backend != DecisionBackend.Local || !IsActive || _localPredictor is null)
                return LocalHandoffVerdict.Abstain("unsupported");
            predictor = _localPredictor;
            // Create the linked CTS under _gate while !_disposed so concurrent Dispose() cannot
            // race _shutdown.Dispose() between checking _disposed and reading _shutdown.Token!
            verifyCts = CancellationTokenSource.CreateLinkedTokenSource(ct, _shutdown.Token);
        }

        using (verifyCts)
        {
            double deadlineMs = _nowMs() + budgetMs;
            verifyCts.CancelAfter(TimeSpan.FromMilliseconds(budgetMs));

            try
            {
                Task<LocalHandoffVerdict> flight = predictor.VerifyEarlyHandoffCompatibilityAsync(
                    dispatchedPartial, finalTranscript, verifyCts.Token);
                _ = flight.ContinueWith(
                    static t => _ = t.Exception,
                    TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously);
                LocalHandoffVerdict verdict = await flight.WaitAsync(TimeSpan.FromMilliseconds(budgetMs), verifyCts.Token)
                    .ConfigureAwait(false);
                if (_nowMs() >= deadlineMs)
                    return LocalHandoffVerdict.Abstain("timeout");
                return verdict;
            }
            catch (TimeoutException)
            {
                try { verifyCts.Cancel(); } catch { }
                return LocalHandoffVerdict.Abstain("timeout");
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested || _shutdown.IsCancellationRequested)
            {
                return LocalHandoffVerdict.Abstain("cancelled");
            }
            catch (OperationCanceledException)
            {
                return LocalHandoffVerdict.Abstain("timeout");
            }
            catch (ObjectDisposedException)
            {
                return LocalHandoffVerdict.Abstain("cancelled");
            }
            catch
            {
                return LocalHandoffVerdict.Abstain("local_server_unreachable");
            }
        }
    }

    internal static Uri? ResolveEndpoint(Func<string, string?> read)
    {
        string? raw = read("SKYDIVE_DECISION_ENDPOINT")?.Trim();
        bool custom = !string.IsNullOrEmpty(raw);
        if (!custom)
        {
            raw = read("SKYDIVE_RESPONSES_ENDPOINT")?.Trim();
            if (string.IsNullOrEmpty(raw))
                raw = SkydiveEnvConfig.ResolveAzureEndpoint(read);
        }
        if (string.IsNullOrEmpty(raw) || raw.Contains('\\') || raw.Any(char.IsControl))
            return null;
        if (!raw.Contains("://", StringComparison.Ordinal))
            raw = "https://" + raw;
        if (!Uri.TryCreate(raw, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps ||
            !uri.IsDefaultPort || uri.UserInfo.Length != 0 || uri.HostNameType != UriHostNameType.Dns ||
            (custom && (uri.AbsolutePath.TrimEnd('/') is not ("" or Path) || uri.Query.Length != 0 || uri.Fragment.Length != 0)))
            return null;
        string host = uri.IdnHost;
        int dot = host.IndexOf('.');
        if (dot is < 1 or > 63 || host[0] == '-' || host[dot - 1] == '-' ||
            host[..dot].Any(c => !char.IsAsciiLetterOrDigit(c) && c != '-') || host[..dot] == AzureConnection.DefaultResource)
            return null;
        if (host[dot..] != ".services.ai.azure.com" &&
            (custom || host[dot..] is not (".openai.azure.com" or ".cognitiveservices.azure.com")))
            return null;
        return new Uri($"https://{host[..dot]}.services.ai.azure.com{Path}");
    }

    internal void Start(string? uid, bool preempted)
    {
        lock (_gate)
        {
            if (_disposed)
                return;
            var previous = _chain;
            ClearLocked();
            if (string.IsNullOrWhiteSpace(uid))
                return;
            double now = _nowMs();
            if (!preempted)
            {
                _chain = new Chain(++_sequence, uid, now);
                return;
            }
            // Do not score a headless trailing clause while a superseded Final is unbound.
            if (previous?.StoppedMs is not { } stopped || now - stopped is < 0 or > 1200 ||
                uid == previous.Uid || previous.Predecessors.Any(p => p.Uid == uid))
                return;
            PruneExpiredPredecessorsLocked(previous, now);
            if (previous.Predecessors.Count >= UnactedVoiceFragmentBuffer.DefaultMaxFragments)
                return;
            previous.Predecessors.Add(new Predecessor(previous.Uid, null, null));
            previous.Uid = uid;
            previous.Partial = string.Empty;
            previous.StoppedMs = null;
            _chain = previous;
        }
    }

    internal void Stop(string? uid, bool allowSalvage = true)
    {
        lock (_gate)
        {
            if (_chain is not { } chain || uid != chain.Uid)
                return;
            chain.StoppedMs ??= _nowMs();
            // Never launch a new Decision HTTP request after SpeechStopped; only allow a single
            // already-in-flight verdict that is STILL the latest sample (not superseded or retracted) to finish (#159).
            _pending = null;
            if (allowSalvage && _inFlight is { } active && ReferenceEquals(_latest, active) &&
                ReferenceEquals(active.Chain, chain) && active.Uid == uid)
            {
                _latest = active;
            }
            else
            {
                chain.Partial = string.Empty;
                _latest = null;
            }
        }
    }

    internal void DeferFinal(string uid, string text)
    {
        lock (_gate)
        {
            if (_chain is not { } chain)
                return;
            double now = _nowMs();
            PruneExpiredPredecessorsLocked(chain, now);
            int index = chain.Predecessors.FindIndex(p => p.Uid == uid);
            if (index < 0 || chain.Predecessors[index].Text is not null)
                return;
            if (string.IsNullOrWhiteSpace(text) || PartialASRShadowEvaluator.IsCorrectionTail(text))
            {
                ClearLocked();
                return;
            }
            chain.Predecessors[index] = new Predecessor(uid, text, now);
            chain.LastPredecessorActivityMs = now;
            PruneExpiredPredecessorsLocked(chain, now);
            QueueLatestLocked(chain);
        }
    }

    internal void NoteSpeechActivity(string? uid)
    {
        lock (_gate)
        {
            if (_chain is not { StoppedMs: null } chain || uid is null || uid != chain.Uid)
                return;
            double now = _nowMs();
            PruneExpiredPredecessorsLocked(chain, now);
            if (chain.Predecessors.Any(static p => p.CapturedMs.HasValue))
                chain.LastPredecessorActivityMs = now;
        }
    }

    internal void Partial(string uid, string text)
    {
        lock (_gate)
        {
            if (_chain is not { StoppedMs: null } chain || uid != chain.Uid)
                return;
            if (text.Length > PersistentVoiceClient.MaxTranscriptChars || text.Contains('\uFFFD') ||
                PartialASRShadowEvaluator.IsCorrectionTail(text))
            {
                ClearLocked();
                return;
            }
            double now = _nowMs();
            PruneExpiredPredecessorsLocked(chain, now);
            string trimmed = text.Trim();
            if (trimmed.Length > 0 && !VoiceBargeInPolicy.ShouldDropNoiseFinalTranscript(trimmed, hasActiveTurn: false) &&
                chain.Predecessors.Any(static p => p.CapturedMs.HasValue))
            {
                chain.LastPredecessorActivityMs = now;
            }
            chain.Partial = trimmed;
            QueueLatestLocked(chain);
        }
    }

    private static bool PredecessorsMatchLocked(Chain chain, (string Uid, string Text)[] expected)
    {
        if (chain.Predecessors.Count != expected.Length)
            return false;
        for (int i = 0; i < expected.Length; i++)
        {
            if (chain.Predecessors[i].Uid != expected[i].Uid || chain.Predecessors[i].Text != expected[i].Text)
                return false;
        }
        return true;
    }

    private static void PruneExpiredPredecessorsLocked(Chain chain, double now)
    {
        if (chain.Predecessors.Count == 0)
        {
            chain.LastPredecessorActivityMs = null;
            return;
        }
        double? latestResolved = null;
        foreach (var p in chain.Predecessors)
        {
            if (p.CapturedMs is { } c && (latestResolved is null || c > latestResolved.Value))
                latestResolved = c;
        }
        if (latestResolved is null)
        {
            chain.LastPredecessorActivityMs = null;
            return;
        }
        double anchor = chain.LastPredecessorActivityMs is { } last ? Math.Max(last, latestResolved.Value) : latestResolved.Value;
        if (now < anchor || now - anchor > PredecessorInactivityTtlMs)
        {
            chain.Predecessors.RemoveAll(static p => p.CapturedMs.HasValue);
            chain.LastPredecessorActivityMs = null;
        }
        else
        {
            chain.Predecessors.RemoveAll(p => p.CapturedMs is { } c && (now < c || now - c > PredecessorMaxRetentionMs));
            if (!chain.Predecessors.Any(static p => p.CapturedMs.HasValue))
                chain.LastPredecessorActivityMs = null;
        }
        while (chain.Predecessors.Count > UnactedVoiceFragmentBuffer.DefaultMaxFragments)
        {
            int oldestResolved = chain.Predecessors.FindIndex(static p => p.CapturedMs.HasValue);
            if (oldestResolved < 0)
                break;
            chain.Predecessors.RemoveAt(oldestResolved);
        }
    }

    private void QueueLatestLocked(Chain chain)
    {
        double now = _nowMs();
        PruneExpiredPredecessorsLocked(chain, now);
        double elapsed = now - chain.StartMs;
        if (chain.Claimed || chain.StoppedMs.HasValue || chain.Partial.Length == 0 || elapsed < _minElapsedMs ||
            chain.Predecessors.Any(p => p.Text is null))
        {
            _pending = _latest = null;
            return;
        }
        string text = chain.Predecessors.Count == 0 ? chain.Partial :
            PersistentVoiceClient.JoinContinuationSegments([.. chain.Predecessors.Select(p => p.Text!), chain.Partial]);
        if (text.Length > PersistentVoiceClient.MaxTranscriptChars ||
            (IsActive && (PartialASRShadowEvaluator.IsCorrectionTail(text) ||
                VoiceRouter.ClassifySteering(text) == SteeringFragment.Redirect)))
        {
            ClearLocked();
            return;
        }
        if (_latest?.Text == text)
            return;
        var predecessors = chain.Predecessors.Count == 0
            ? Array.Empty<(string Uid, string Text)>()
            : chain.Predecessors.Select(static p => (p.Uid, p.Text!)).ToArray();
        _latest = _pending = new Sample(chain, chain.Uid, chain.Partial, predecessors, text, elapsed);
        if (!_draining)
        {
            _draining = true;
            _drain = Task.Run(DrainAsync);
        }
    }

    internal bool IsSameForeground(Proposal proposal) => _foreground() == proposal.App;

    internal bool TryClaim(Proposal proposal)
    {
        lock (_gate)
        {
            if (!IsActive || _disposed || !ReferenceEquals(_latest?.Proposal, proposal) ||
                _chain is not { Claimed: false } chain ||
                chain.Id != proposal.ChainId || chain.Uid != proposal.Uid)
                return false;
            if (chain.StoppedMs is null)
            {
                if (proposal.SalvagedPostStop || chain.Partial != proposal.Partial)
                    return false;
            }
            else if (!proposal.SalvagedPostStop || _latest?.Partial != proposal.Partial)
            {
                return false;
            }
            chain.Claimed = true;
            _latest = _pending = null;
            return true;
        }
    }

    // Clearing an utterance never releases the HTTP slot held by the running drain.
    internal void Reset(string? uid = null)
    {
        lock (_gate)
        {
            if (uid is null || _chain?.Uid == uid)
                ClearLocked();
        }
    }

    private void ClearLocked()
    {
        _chain = null;
        _latest = _pending = null;
    }

    private async Task DrainAsync()
    {
        while (true)
        {
            Sample sample;
            double wait;
            CancellationToken shutdownToken;
            lock (_gate)
            {
                if (_disposed || _pending is null || _cloudRouteFlightToken.HasValue)
                {
                    // Event-driven handoff: if RouteViaCloudSystemOneAsync holds the physical flight,
                    // preserve _pending intact and let ReleaseFlightIfOwned re-wake DrainAsync!
                    _draining = false;
                    return;
                }
                shutdownToken = _shutdown.Token;
                sample = _pending;
                wait = _lastPostMs + _cadenceMs - _nowMs();
                if (wait <= 0)
                    _pending = null;
            }
            try
            {
                if (wait > 0)
                    await Task.Delay((int)Math.Ceiling(wait), shutdownToken).ConfigureAwait(false);
                else if (HasMeaningfulChange(sample.Chain.LastScored, sample.Text))
                {
                    if (_backend == DecisionBackend.Local)
                        await ScoreLocalAsync(sample, shutdownToken).ConfigureAwait(false);
                    else
                        await ScoreAsync(sample, shutdownToken).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (shutdownToken.IsCancellationRequested) { return; }
            catch (ObjectDisposedException) when (_disposed) { return; }
            catch (AssistantException) { Record(sample, "auth_unavailable"); }
            catch (JsonException) { Record(sample, "malformed_response"); }
            catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException)
            {
                Record(sample, "transport_failed");
            }
        }
    }

    private async Task ScoreLocalAsync(Sample sample, CancellationToken ct)
    {
        ILocalDecisionPredictor predictor = _localPredictor!;
        // Share ONE monotonic logical timeout budget across setup + dual-slot inference (aligned with macOS).
        double deadlineMs = _nowMs() + _timeoutMs;

        // Ensure local setup (/health, /tokenize, /apply-template) BEFORE marking _inFlight or assigning eval_seq,
        // then re-verify latest/StoppedMs/predecessor TTL!
        using (var setupTimeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            setupTimeoutCts.CancelAfter(TimeSpan.FromMilliseconds(_timeoutMs));
            string? setupError = await predictor.EnsureSetupAsync(setupTimeoutCts.Token).ConfigureAwait(false);
            if (setupError is not null)
            {
                bool timedOut = setupTimeoutCts.IsCancellationRequested && !ct.IsCancellationRequested;
                Record(sample, timedOut ? "timeout" : setupError);
                return;
            }
        }

        lock (_gate)
            if (!ReferenceEquals(_latest, sample)) return;

        string? app = _foreground();
        if (string.IsNullOrWhiteSpace(app))
        {
            Record(sample, "desktop_unavailable");
            lock (_gate)
                if (ReferenceEquals(_latest, sample)) ClearLocked();
            return;
        }

        using var liveCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        Task<LocalDecisionOutcome> flight;
        bool timedOutBeforeDispatch = false;
        lock (_gate)
        {
            if (!ReferenceEquals(_latest, sample) || sample.Chain.StoppedMs.HasValue)
                return;
            double now = _nowMs();
            if (now >= deadlineMs)
            {
                timedOutBeforeDispatch = true;
                flight = Task.FromResult(LocalDecisionOutcome.Abstain("timeout"));
            }
            else
            {
                PruneExpiredPredecessorsLocked(sample.Chain, now);
                if (!PredecessorsMatchLocked(sample.Chain, sample.Predecessors))
                {
                    _latest = null;
                    QueueLatestLocked(sample.Chain);
                    return;
                }
                sample.EvalSeq = ++_evalSequence;
                sample.DeltaChars = Math.Max(1, Math.Abs(sample.Text.Length - (sample.Chain.LastScored?.Length ?? 0)));
                sample.SentMs = _lastPostMs = now;
                sample.Chain.LastScored = sample.Text;
                _inFlight = sample;
                // Initiate flight atomically with _inFlight under _gate (mirroring ScoreAsync's _http.SendAsync),
                // with allowSetup: false so a concurrently invalidated setup abstains synchronously rather than
                // starting an async re-setup after _inFlight is published.
                flight = predictor.ClassifyAsync(sample.Text, app, "idle", liveCts.Token, allowSetup: false);
            }
        }

        if (timedOutBeforeDispatch)
        {
            Record(sample, "timeout");
            return;
        }

        try
        {
            LocalDecisionOutcome outcome;
            double waitMs = deadlineMs - _nowMs();
            if (waitMs <= 0)
            {
                Record(sample, "timeout");
                try { liveCts.Cancel(); } catch { }
                try { _ = await flight.WaitAsync(ct).ConfigureAwait(false); }
                catch { /* drained or shutdown */ }
                return;
            }
            try
            {
                outcome = await flight.WaitAsync(TimeSpan.FromMilliseconds(waitMs), ct).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                Record(sample, "timeout");
                try { liveCts.Cancel(); } catch { }
                // Preserve strict physical single-flight on slots 0/1: drain the actual flight before
                // releasing _inFlight or allowing DrainAsync to dispatch the next pending sample!
                try { _ = await flight.WaitAsync(ct).ConfigureAwait(false); }
                catch { /* drained or shutdown */ }
                return;
            }

            if (!outcome.HasScores)
            {
                Record(sample, outcome.AbstainReason ?? "local_server_unreachable");
                return;
            }

            lock (_gate)
                if (!ReferenceEquals(_latest, sample)) return;
            if (_foreground() == app)
                Record(sample, null, outcome.Start, outcome.Cancel, app, deadlineMs: deadlineMs);
            else
                Record(sample, "desktop_changed");
        }
        finally
        {
            lock (_gate)
            {
                if (ReferenceEquals(_inFlight, sample))
                    _inFlight = null;
            }
        }
    }

    private async Task ScoreAsync(Sample sample, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, _http!.BaseAddress) { Version = HttpVersion.Version20 };
        if (string.IsNullOrEmpty(_key))
            request.Headers.Authorization = await _connection!.AuthorizeAsync(ct).ConfigureAwait(false);
        else
            request.Headers.Add("api-key", _key);

        lock (_gate)
            if (!ReferenceEquals(_latest, sample)) return;
        string? app = _foreground();
        if (string.IsNullOrWhiteSpace(app))
        {
            Record(sample, "desktop_unavailable");
            lock (_gate)
                if (ReferenceEquals(_latest, sample)) ClearLocked();
            return;
        }
        request.Content = JsonContent.Create(new
        {
            model = _deployment,
            state = new { user_partial_transcript = sample.Text, frontmost_app = app, active_turn_status = "idle" },
            questions = new
            {
                can_start_now = new
                {
                    type = "noul",
                    instructions = "Can a desktop assistant safely start one concrete, reversible leading step in user_partial_transcript now? Judge the first step, not whether the sentence is complete. 首步明确且安全可逆即可，不必等整句说完。",
                    criteria = new
                    {
                        @true = "Action and target are clear for a reversible step (open/switch an app or page, view/check/search a stated query, zoom/resize/move window, draw, play a game). 打开 Teams 然后…、去 Chrome 搜一下…、帮我开一局 2048…、把字体调大一点、画一朵花、Can you go to 2048.",
                        @false = "Filler, bare lead-in, incomplete/truncated verb or target (呃、帮我、打开、打开微…、把那个仓库删、open the…), pure how/why advisory question (怎么…、为什么…、如何…、how do I…), or direct irreversible commit/destructive action with no earlier navigation step (删除/清空/发送消息/给某人发/发邮件/支付/delete/send/pay/submit). Never guess a missing target or query."
                    }
                },
                is_cancel_or_correction = new
                {
                    type = "noul",
                    instructions = "Does the speaker retract, stop or correct a previous request?",
                    criteria = new { @true = "A cancellation, negation or change of intent.", @false = "A request or additive detail." }
                }
            }
        });

        Task<HttpResponseMessage> flight;
        lock (_gate)
        {
            if (!ReferenceEquals(_latest, sample) || sample.Chain.StoppedMs.HasValue)
                return;
            if (_cloudRouteFlightToken.HasValue)
            {
                // Preserve latest pending sample while RouteViaCloudSystemOneAsync holds physical flight;
                // ReleaseFlightIfOwned will wake DrainAsync event-driven when the route POST finishes.
                if (_pending is null)
                    _pending = sample;
                return;
            }
            double now = _nowMs();
            PruneExpiredPredecessorsLocked(sample.Chain, now);
            if (!PredecessorsMatchLocked(sample.Chain, sample.Predecessors))
            {
                // Predecessor expired during cadence/auth wait: never upload expired speech text; re-queue live tail only.
                _latest = null;
                QueueLatestLocked(sample.Chain);
                return;
            }
            sample.EvalSeq = ++_evalSequence;
            sample.DeltaChars = Math.Max(1, Math.Abs(sample.Text.Length - (sample.Chain.LastScored?.Length ?? 0)));
            sample.SentMs = _lastPostMs = now;
            sample.Chain.LastScored = sample.Text;
            _inFlight = sample;
            flight = _http.SendAsync(request, ct);
        }
        try
        {
            HttpResponseMessage reply;
            try
            {
                reply = await flight.WaitAsync(TimeSpan.FromMilliseconds(_timeoutMs)).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                Record(sample, "timeout");
                // A timed-out response cannot contribute a verdict. Drain it before releasing _inFlight or sending the next POST.
                try { using var late = await flight.ConfigureAwait(false); }
                catch (Exception ex) when (ex is OperationCanceledException or HttpRequestException or IOException) { }
                return;
            }
            using (reply)
            {
                if (reply.StatusCode != HttpStatusCode.OK)
                {
                    Record(sample, (int)reply.StatusCode is >= 300 and < 400 ? "redirect_rejected" : $"http_{(int)reply.StatusCode}");
                    return;
                }
                byte[] bytes = await reply.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
                if (!TryReadScores(bytes, out double start, out double cancel))
                    Record(sample, "malformed_response");
                else
                {
                    lock (_gate)
                        if (!ReferenceEquals(_latest, sample)) return;
                    if (_foreground() == app)
                        Record(sample, null, start, cancel, app);
                    else
                        Record(sample, "desktop_changed");
                }
            }
        }
        finally
        {
            lock (_gate)
            {
                if (ReferenceEquals(_inFlight, sample))
                    _inFlight = null;
            }
        }
    }

    private void Record(Sample sample, string? reason, double? start = null, double? cancel = null, string? app = null, double? deadlineMs = null)
    {
        Proposal? proposal = null;
        lock (_gate)
        {
            if (!ReferenceEquals(sample, _latest))
                return;
            if (sample.EvalSeq == 0)
                sample.EvalSeq = ++_evalSequence;
            if (sample.EvalSeq <= _lastDeliveredEvalSeq)
                return;
            _lastDeliveredEvalSeq = sample.EvalSeq;
            double now = _nowMs();
            if (reason is null && deadlineMs.HasValue && now >= deadlineMs.Value)
                reason = "timeout";
            PruneExpiredPredecessorsLocked(sample.Chain, now);
            bool predecessorsUnchanged = PredecessorsMatchLocked(sample.Chain, sample.Predecessors);
            if (!predecessorsUnchanged && reason is null)
                reason = "predecessor_expired";
            bool postStopSalvaged = sample.Chain.StoppedMs.HasValue;
            bool correction;
            bool positive;
            if (_backend == DecisionBackend.Local)
            {
                // macOS Platt-calibrated Gemma cancel threshold (0.32847715446080833), independent from cloud 0.15/0.85!
                correction = reason is null && cancel >= LlamaGemmaDecisionClient.GemmaCancelThreshold;
                positive = reason is null && !correction && start >= _threshold;
            }
            else
            {
                correction = reason is null && cancel >= 0.85;
                positive = reason is null && start >= _threshold && cancel <= 0.15;
            }
            string outcome = reason is not null ? "abstain" : correction ? "cancel_or_correction" :
                !positive ? "hold" : IsActive ? "plan_eligible" : "shadow_would_dispatch";
            if (IsActive && positive && app is not null && !sample.Chain.Claimed && predecessorsUnchanged)
            {
                var chain = sample.Chain;
                proposal = sample.Proposal = new Proposal(chain.Id, sample.Uid, sample.Partial,
                    sample.Predecessors, app, sample.ElapsedMs, sample.EvalSeq, postStopSalvaged);
            }
            _telemetry.RecordEvent("voice.cloud_decision_tick", 0, new Dictionary<string, object?>
            {
                ["chain_id"] = $"chain_{sample.Chain.Id}", ["eval_seq"] = sample.EvalSeq,
                ["backend"] = _backend == DecisionBackend.Local ? "local" : "cloud",
                ["mode"] = IsActive ? "active" : "shadow", ["outcome"] = outcome,
                ["would_dispatch"] = positive, ["post_stop_salvaged"] = postStopSalvaged,
                ["elapsed_ms"] = Math.Round(sample.ElapsedMs, 1),
                ["delta_chars"] = sample.DeltaChars,
                ["latency_ms"] = sample.SentMs is { } sent ? Math.Round(Math.Max(0, now - sent), 1) : null,
                ["can_start_now"] = start, ["is_cancel_or_correction"] = cancel, ["abstain_reason"] = reason
            });
        }
        // The session takes its own admission locks before atomically claiming this exact sample.
        if (proposal is not null)
            PlanSuggested?.Invoke(proposal);
    }

    // ── 5-Class Single-Track Semantic Router Bridge (macOS PR #190) ──

    private static readonly IReadOnlyDictionary<SemanticVoiceRouteDecision, double> EmptyRouteProbabilities =
        new Dictionary<SemanticVoiceRouteDecision, double>();

    private static IReadOnlyDictionary<SemanticVoiceRouteDecision, double> OneHotRouteProbabilities(
        SemanticVoiceRouteDecision winner) => new Dictionary<SemanticVoiceRouteDecision, double>
    {
        [SemanticVoiceRouteDecision.Wait] = winner == SemanticVoiceRouteDecision.Wait ? 1.0 : 0.0,
        [SemanticVoiceRouteDecision.Ambient] = winner == SemanticVoiceRouteDecision.Ambient ? 1.0 : 0.0,
        [SemanticVoiceRouteDecision.Run] = winner == SemanticVoiceRouteDecision.Run ? 1.0 : 0.0,
        [SemanticVoiceRouteDecision.Redirect] = winner == SemanticVoiceRouteDecision.Redirect ? 1.0 : 0.0,
        [SemanticVoiceRouteDecision.Stop] = winner == SemanticVoiceRouteDecision.Stop ? 1.0 : 0.0
    };

    /// <summary>
    /// Warms up the 1-slot 5-class semantic router (<c>id_slot=0</c> for local Gemma; no-op for cloud/disposed).
    /// </summary>
    public async Task WarmUpRouterAsync(CancellationToken ct = default)
    {
        ILocalDecisionPredictor? predictor;
        lock (_gate)
        {
            if (_disposed || _backend != DecisionBackend.Local)
                return;
            predictor = _localPredictor;
        }
        if (predictor is not null)
            await predictor.WarmUpRouterAsync(ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Unified 5-class semantic router (<c>wait / ambient / run / redirect / stop</c>) across all 3 session
    /// states (<c>idle</c>, <c>running</c>, <c>confirm_pending</c>). Honors Windows shadow/off safety policy:
    /// when not explicitly <c>active</c>, always delegates to <see cref="DeterministicFallbackRoute"/>.
    /// </summary>
    public async Task<VoiceRouterVerdict> RouteAsync(
        VoiceRouterInput input,
        string frontmostApp = "",
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(input);

        if (ct.IsCancellationRequested)
        {
            return new VoiceRouterVerdict(
                SemanticVoiceRouteDecision.Wait,
                EmptyRouteProbabilities,
                0.0,
                "cancelled");
        }

        lock (_gate)
        {
            if (_disposed || _shutdown.IsCancellationRequested)
            {
                return new VoiceRouterVerdict(
                    SemanticVoiceRouteDecision.Wait,
                    EmptyRouteProbabilities,
                    0.0,
                    "cancelled");
            }
        }

        string trimmed = (input.Text ?? string.Empty).Trim();
        if (trimmed.Length == 0)
        {
            return new VoiceRouterVerdict(
                SemanticVoiceRouteDecision.Wait,
                OneHotRouteProbabilities(SemanticVoiceRouteDecision.Wait),
                0.0,
                "empty_input");
        }

        // 0ms deterministic pure emergency brake FIRST — overrides Other, Overlap, model & fallback.
        if (LlamaGemmaDecisionClient.IsPureEmergencyBrake(trimmed))
        {
            return new VoiceRouterVerdict(
                SemanticVoiceRouteDecision.Stop,
                OneHotRouteProbabilities(SemanticVoiceRouteDecision.Stop),
                0.0,
                "brake_only");
        }

        // 0ms high-confidence non-owner short-circuit to Ambient.
        if (input.LiveSpeaker == LiveSpeakerHint.Other)
        {
            return new VoiceRouterVerdict(
                SemanticVoiceRouteDecision.Ambient,
                OneHotRouteProbabilities(SemanticVoiceRouteDecision.Ambient),
                0.0,
                "speaker_other");
        }

        if (!IsActive)
            return DeterministicFallbackRoute(input, reason: "router_disabled");

        if (_backend == DecisionBackend.Local)
        {
            ILocalDecisionPredictor? predictor = _localPredictor;
            if (predictor is null)
                return DeterministicFallbackRoute(input, reason: "local_model_missing");
            return await predictor.RouteAsync(input, ct).ConfigureAwait(false);
        }

        if (_backend == DecisionBackend.Cloud)
            return await RouteViaCloudSystemOneAsync(input, frontmostApp, ct).ConfigureAwait(false);

        return DeterministicFallbackRoute(input, reason: "invalid_backend");
    }

    private async Task<VoiceRouterVerdict> RouteViaCloudSystemOneAsync(
        VoiceRouterInput input,
        string frontmostApp,
        CancellationToken ct)
    {
        string trimmed = (input.Text ?? string.Empty).Trim();

        // Confirm Gate stays strictly deterministic/fail-closed on cloud backend (never approve partial).
        if (input.State == VoiceRouterState.ConfirmPending)
            return DeterministicFallbackRoute(input, reason: "cloud_confirm_gate");

        if (input.LiveSpeaker == LiveSpeakerHint.Overlap)
        {
            return new VoiceRouterVerdict(
                SemanticVoiceRouteDecision.Wait,
                EmptyRouteProbabilities,
                0.0,
                "speaker_overlap");
        }

        Guid flightToken = Guid.NewGuid();
        double startedMs;
        CancellationToken shutdownToken;
        lock (_gate)
        {
            if (_disposed || _shutdown.IsCancellationRequested || ct.IsCancellationRequested)
            {
                return new VoiceRouterVerdict(
                    SemanticVoiceRouteDecision.Wait,
                    EmptyRouteProbabilities,
                    0.0,
                    "cancelled");
            }
            shutdownToken = _shutdown.Token;

            // Single-flight mutual exclusion shared with legacy shadow/active pump: never stack concurrent cloud HTTP calls.
            if (_inFlight is not null || _cloudRouteFlightToken.HasValue)
                return DeterministicFallbackRoute(input, reason: "cloud_in_flight");

            startedMs = _nowMs();
            // Cadence throttle applies strictly to streaming partials; Finals bypass cadence so completions never stall.
            if (!input.SpeechConfirmed &&
                _cadenceMs > 0 &&
                double.IsFinite(_lastCloudRouteStartedMs) &&
                (startedMs - _lastCloudRouteStartedMs) < _cadenceMs)
            {
                return new VoiceRouterVerdict(
                    SemanticVoiceRouteDecision.Wait,
                    EmptyRouteProbabilities,
                    0.0,
                    "cloud_cadence_throttle");
            }

            if (_http is null || _http.BaseAddress is null ||
                !string.Equals(_http.BaseAddress.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            {
                return DeterministicFallbackRoute(input, reason: "missing_or_insecure_endpoint");
            }

            _cloudRouteFlightToken = flightToken;
            _lastCloudRouteStartedMs = startedMs;
        }

        void ReleaseFlightIfOwned()
        {
            lock (_gate)
            {
                if (_cloudRouteFlightToken == flightToken)
                {
                    _cloudRouteFlightToken = null;
                    if (!_disposed && _pending is not null && !_draining)
                    {
                        _draining = true;
                        _drain = Task.Run(DrainAsync);
                    }
                }
            }
        }

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, shutdownToken);
        bool IsCanceled() => ct.IsCancellationRequested || shutdownToken.IsCancellationRequested || linkedCts.IsCancellationRequested;
        HttpRequestMessage? request = null;
        bool handedOffToShieldedDrain = false;
        try
        {
            request = new HttpRequestMessage(HttpMethod.Post, _http!.BaseAddress) { Version = HttpVersion.Version20 };
            try
            {
                if (string.IsNullOrEmpty(_key))
                    request.Headers.Authorization = await _connection!.AuthorizeAsync(linkedCts.Token).ConfigureAwait(false);
                else
                    request.Headers.Add("api-key", _key);
            }
            catch (OperationCanceledException) when (IsCanceled())
            {
                double cancelMs = Math.Max(0.0, _nowMs() - startedMs);
                return new VoiceRouterVerdict(SemanticVoiceRouteDecision.Wait, EmptyRouteProbabilities, cancelMs, "cancelled");
            }
            catch
            {
                if (IsCanceled())
                {
                    double cancelMs = Math.Max(0.0, _nowMs() - startedMs);
                    return new VoiceRouterVerdict(SemanticVoiceRouteDecision.Wait, EmptyRouteProbabilities, cancelMs, "cancelled");
                }
                double authFailMs = Math.Max(0.0, _nowMs() - startedMs);
                return DeterministicFallbackRoute(input, reason: "auth_failed", latencyMs: authFailMs);
            }

            string effectiveApp = string.IsNullOrWhiteSpace(frontmostApp)
                ? (_foreground() ?? string.Empty)
                : frontmostApp.Trim();

            // Strict pre-POST cancellation check directly on source tokens (immune to CancelAsync callback lag):
            // never upload voice transcript after caller/shutdown cancellation!
            if (IsCanceled())
            {
                double cancelMs = Math.Max(0.0, _nowMs() - startedMs);
                return new VoiceRouterVerdict(SemanticVoiceRouteDecision.Wait, EmptyRouteProbabilities, cancelMs, "cancelled");
            }

            request.Content = JsonContent.Create(new
            {
                model = _deployment,
                state = new
                {
                    user_partial_transcript = trimmed,
                    frontmost_app = effectiveApp,
                    active_turn_status = input.State == VoiceRouterState.Running ? "active" : "idle"
                },
                questions = new
                {
                    can_start_now = new
                    {
                        type = "noul",
                        instructions = LlamaGemmaDecisionClient.CanStartNowInstructions,
                        criteria = new
                        {
                            @true = LlamaGemmaDecisionClient.CanStartNowTrueCriteria,
                            @false = LlamaGemmaDecisionClient.CanStartNowFalseCriteria
                        }
                    },
                    is_cancel_or_correction = new
                    {
                        type = "noul",
                        instructions = LlamaGemmaDecisionClient.CancelInstructions,
                        criteria = new
                        {
                            @true = LlamaGemmaDecisionClient.CancelTrueCriteria,
                            @false = LlamaGemmaDecisionClient.CancelFalseCriteria
                        }
                    }
                }
            });

            // Send with shutdownToken so logical timeout / caller cancel keeps physical single-flight
            // reserved until the underlying HTTP task actually finishes draining (no overlapping POSTs!).
            Task<HttpResponseMessage> flight = _http.SendAsync(request, shutdownToken);
            HttpResponseMessage reply;
            try
            {
                reply = await flight.WaitAsync(TimeSpan.FromMilliseconds(_timeoutMs), linkedCts.Token).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                handedOffToShieldedDrain = true;
                HttpRequestMessage reqToDispose = request;
                _ = flight.ContinueWith(
                    t =>
                    {
                        try { if (t.IsCompletedSuccessfully) t.Result.Dispose(); } catch { }
                        try { reqToDispose.Dispose(); } catch { }
                        ReleaseFlightIfOwned();
                    },
                    CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
                double timeoutMs = Math.Max(0.0, _nowMs() - startedMs);
                if (IsCanceled())
                    return new VoiceRouterVerdict(SemanticVoiceRouteDecision.Wait, EmptyRouteProbabilities, timeoutMs, "cancelled");
                return DeterministicFallbackRoute(input, reason: "cloud_timeout", latencyMs: timeoutMs);
            }
            catch (OperationCanceledException) when (IsCanceled())
            {
                handedOffToShieldedDrain = true;
                HttpRequestMessage reqToDispose = request;
                _ = flight.ContinueWith(
                    t =>
                    {
                        try { if (t.IsCompletedSuccessfully) t.Result.Dispose(); } catch { }
                        try { reqToDispose.Dispose(); } catch { }
                        ReleaseFlightIfOwned();
                    },
                    CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
                double cancelMs = Math.Max(0.0, _nowMs() - startedMs);
                return new VoiceRouterVerdict(SemanticVoiceRouteDecision.Wait, EmptyRouteProbabilities, cancelMs, "cancelled");
            }

            using (reply)
            {
                double latencyMs = Math.Max(0.0, _nowMs() - startedMs);
                if (IsCanceled())
                    return new VoiceRouterVerdict(SemanticVoiceRouteDecision.Wait, EmptyRouteProbabilities, latencyMs, "cancelled");

                int statusCode = (int)reply.StatusCode;
                if (statusCode != 200)
                {
                    string reason = statusCode is >= 300 and < 400 ? "cloud_redirect_rejected" : $"cloud_http_{statusCode}";
                    return DeterministicFallbackRoute(input, reason: reason, latencyMs: latencyMs);
                }

                byte[] bytes = await reply.Content.ReadAsByteArrayAsync(linkedCts.Token).ConfigureAwait(false);
                latencyMs = Math.Max(0.0, _nowMs() - startedMs);
                if (IsCanceled())
                    return new VoiceRouterVerdict(SemanticVoiceRouteDecision.Wait, EmptyRouteProbabilities, latencyMs, "cancelled");

                bool parsed;
                double start = 0.0, cancel = 0.0;
                try { parsed = TryReadScores(bytes, out start, out cancel); }
                catch (JsonException) { parsed = false; }
                if (!parsed)
                    return DeterministicFallbackRoute(input, reason: "cloud_malformed_response", latencyMs: latencyMs);

                double pCancel = Math.Clamp(cancel, 0.0, 1.0);
                double pStart = Math.Clamp(start, 0.0, 1.0);

                if (pCancel >= 0.85)
                {
                    if (input.State == VoiceRouterState.Running)
                    {
                        bool isBrakeOnly = VoiceBrakeClassifier.ClassifyBrakeIntent(trimmed).Kind == VoiceBrakeIntentKind.BrakeOnly;
                        SemanticVoiceRouteDecision decision = isBrakeOnly
                            ? SemanticVoiceRouteDecision.Stop
                            : SemanticVoiceRouteDecision.Redirect;
                        return new VoiceRouterVerdict(
                            decision,
                            new Dictionary<SemanticVoiceRouteDecision, double>
                            {
                                [decision] = pCancel,
                                [SemanticVoiceRouteDecision.Run] = pStart
                            },
                            latencyMs,
                            "cloud_cancel_or_correction");
                    }
                    if (ActiveTurnBargeInGuard.IsExplicitCancelOrStopUtterance(trimmed))
                    {
                        return new VoiceRouterVerdict(
                            SemanticVoiceRouteDecision.Stop,
                            new Dictionary<SemanticVoiceRouteDecision, double>
                            {
                                [SemanticVoiceRouteDecision.Stop] = pCancel,
                                [SemanticVoiceRouteDecision.Run] = pStart
                            },
                            latencyMs,
                            "cloud_idle_cancel");
                    }
                }

                if (pStart >= _threshold && pCancel <= 0.15)
                {
                    return new VoiceRouterVerdict(
                        SemanticVoiceRouteDecision.Run,
                        new Dictionary<SemanticVoiceRouteDecision, double>
                        {
                            [SemanticVoiceRouteDecision.Run] = pStart,
                            [SemanticVoiceRouteDecision.Stop] = pCancel
                        },
                        latencyMs,
                        null);
                }

                // Restrict final_anti_drop_convergence on Cloud SystemOne strictly to Idle:
                // while Running, low-start non-cancel Finals stay Ambient (never aborting or re-triggering!).
                if (input.State == VoiceRouterState.Idle &&
                    input.SpeechConfirmed &&
                    !LlamaGemmaDecisionClient.IsExplicitHoldPhrase(trimmed))
                {
                    return new VoiceRouterVerdict(
                        SemanticVoiceRouteDecision.Run,
                        new Dictionary<SemanticVoiceRouteDecision, double>
                        {
                            [SemanticVoiceRouteDecision.Run] = pStart,
                            [SemanticVoiceRouteDecision.Stop] = pCancel
                        },
                        latencyMs,
                        "final_anti_drop_convergence");
                }

                if (input.State == VoiceRouterState.Running &&
                    input.SpeechConfirmed &&
                    !LlamaGemmaDecisionClient.IsExplicitHoldPhrase(trimmed))
                {
                    return new VoiceRouterVerdict(
                        SemanticVoiceRouteDecision.Ambient,
                        new Dictionary<SemanticVoiceRouteDecision, double>
                        {
                            [SemanticVoiceRouteDecision.Ambient] = Math.Max(0.0, 1.0 - pStart),
                            [SemanticVoiceRouteDecision.Run] = pStart,
                            [SemanticVoiceRouteDecision.Stop] = pCancel
                        },
                        latencyMs,
                        "cloud_running_low_start_ambient");
                }

                return new VoiceRouterVerdict(
                    SemanticVoiceRouteDecision.Wait,
                    new Dictionary<SemanticVoiceRouteDecision, double>
                    {
                        [SemanticVoiceRouteDecision.Wait] = Math.Max(0.0, 1.0 - pStart),
                        [SemanticVoiceRouteDecision.Run] = pStart,
                        [SemanticVoiceRouteDecision.Stop] = pCancel
                    },
                    latencyMs,
                    null);
            }
        }
        catch (OperationCanceledException) when (IsCanceled())
        {
            double cancelMs = Math.Max(0.0, _nowMs() - startedMs);
            return new VoiceRouterVerdict(SemanticVoiceRouteDecision.Wait, EmptyRouteProbabilities, cancelMs, "cancelled");
        }
        catch
        {
            double errMs = Math.Max(0.0, _nowMs() - startedMs);
            if (IsCanceled())
                return new VoiceRouterVerdict(SemanticVoiceRouteDecision.Wait, EmptyRouteProbabilities, errMs, "cancelled");
            return DeterministicFallbackRoute(input, reason: "cloud_transport_failed", latencyMs: errMs);
        }
        finally
        {
            if (!handedOffToShieldedDrain)
            {
                try { request?.Dispose(); } catch { }
                ReleaseFlightIfOwned();
            }
        }
    }

    /// <summary>
    /// Deterministic 5-class fallback preserving all safety invariants when decision sidecar is
    /// off/shadow/null or cloud scoring is unavailable (aligned 1:1 with macOS PR #190 Round-2).
    /// Callable statically even when <see cref="CloudDecisionSidecar"/> is <c>null</c>.
    /// </summary>
    public static VoiceRouterVerdict DeterministicFallbackRoute(
        VoiceRouterInput input,
        string reason = "router_disabled",
        double latencyMs = 0.0)
    {
        ArgumentNullException.ThrowIfNull(input);

        string trimmed = (input.Text ?? string.Empty).Trim();
        if (trimmed.Length == 0)
        {
            return new VoiceRouterVerdict(
                SemanticVoiceRouteDecision.Wait,
                OneHotRouteProbabilities(SemanticVoiceRouteDecision.Wait),
                latencyMs,
                "empty_input");
        }

        if (LlamaGemmaDecisionClient.IsPureEmergencyBrake(trimmed))
        {
            return new VoiceRouterVerdict(
                SemanticVoiceRouteDecision.Stop,
                OneHotRouteProbabilities(SemanticVoiceRouteDecision.Stop),
                latencyMs,
                "brake_only");
        }

        if (input.LiveSpeaker == LiveSpeakerHint.Other)
        {
            return new VoiceRouterVerdict(
                SemanticVoiceRouteDecision.Ambient,
                OneHotRouteProbabilities(SemanticVoiceRouteDecision.Ambient),
                latencyMs,
                "speaker_other");
        }

        if (input.State == VoiceRouterState.ConfirmPending)
        {
            if (!input.SpeechConfirmed)
            {
                if (ActionReviewVoiceMatcher.ShouldCancelOnPartial(trimmed))
                {
                    return new VoiceRouterVerdict(
                        SemanticVoiceRouteDecision.Stop,
                        EmptyRouteProbabilities,
                        latencyMs,
                        "fallback:confirm_partial_cancel");
                }
                return new VoiceRouterVerdict(
                    SemanticVoiceRouteDecision.Wait,
                    EmptyRouteProbabilities,
                    latencyMs,
                    "fallback:confirm_partial_wait");
            }

            if (input.LiveSpeaker == LiveSpeakerHint.Overlap)
            {
                return new VoiceRouterVerdict(
                    SemanticVoiceRouteDecision.Wait,
                    EmptyRouteProbabilities,
                    latencyMs,
                    "speaker_overlap");
            }

            ActionReviewVoiceMatch reviewMatch = ActionReviewVoiceMatcher.EvaluateFinalTranscript(trimmed);
            return reviewMatch.Kind switch
            {
                ActionReviewVoiceOutcomeKind.Cancel => new VoiceRouterVerdict(
                    SemanticVoiceRouteDecision.Stop,
                    EmptyRouteProbabilities,
                    latencyMs,
                    "fallback:confirm_final_cancel"),
                ActionReviewVoiceOutcomeKind.Approve => new VoiceRouterVerdict(
                    SemanticVoiceRouteDecision.Run,
                    EmptyRouteProbabilities,
                    latencyMs,
                    "fallback:confirm_final_approve"),
                _ => new VoiceRouterVerdict(
                    SemanticVoiceRouteDecision.Run,
                    EmptyRouteProbabilities,
                    latencyMs,
                    "fallback:confirm_final_correction")
            };
        }

        if (input.LiveSpeaker == LiveSpeakerHint.Overlap)
        {
            return new VoiceRouterVerdict(
                SemanticVoiceRouteDecision.Wait,
                EmptyRouteProbabilities,
                latencyMs,
                "speaker_overlap");
        }

        List<string> segments = ActiveTurnBargeInGuard.NormalizeSegments(trimmed);
        if (input.State == VoiceRouterState.Running)
        {
            if (LlamaGemmaDecisionClient.IsExplicitHoldPhrase(trimmed))
            {
                return new VoiceRouterVerdict(
                    SemanticVoiceRouteDecision.Wait,
                    EmptyRouteProbabilities,
                    latencyMs,
                    "fallback:explicit_hold");
            }
            if (!input.SpeechConfirmed)
            {
                if (ActiveTurnBargeInGuard.IsStandaloneBrake(segments))
                {
                    return new VoiceRouterVerdict(
                        SemanticVoiceRouteDecision.Stop,
                        EmptyRouteProbabilities,
                        latencyMs,
                        "fallback:partial_brake");
                }
                return new VoiceRouterVerdict(
                    SemanticVoiceRouteDecision.Wait,
                    EmptyRouteProbabilities,
                    latencyMs,
                    $"fallback:{reason}");
            }

            VoiceBrakeIntent brakeIntent = VoiceBrakeClassifier.ClassifyBrakeIntent(trimmed);
            if (brakeIntent.Kind == VoiceBrakeIntentKind.BrakeOnly)
            {
                return new VoiceRouterVerdict(
                    SemanticVoiceRouteDecision.Stop,
                    EmptyRouteProbabilities,
                    latencyMs,
                    "fallback:final_brake");
            }
            if (brakeIntent.Kind == VoiceBrakeIntentKind.BrakeAndSteer)
            {
                return new VoiceRouterVerdict(
                    SemanticVoiceRouteDecision.Redirect,
                    EmptyRouteProbabilities,
                    latencyMs,
                    "fallback:brake_and_redirect");
            }
            if (ActiveTurnBargeInGuard.IsStandaloneBrake(segments))
            {
                return new VoiceRouterVerdict(
                    SemanticVoiceRouteDecision.Stop,
                    EmptyRouteProbabilities,
                    latencyMs,
                    "fallback:final_brake");
            }
            // Under offline/disabled fallback while Running, ordinary non-brake Finals route as
            // non-preemptive Run (preserving active SSE without aborting, draining follow-ups cleanly).
            return new VoiceRouterVerdict(
                SemanticVoiceRouteDecision.Run,
                EmptyRouteProbabilities,
                latencyMs,
                $"fallback:{reason}");
        }

        // State == Idle
        if (!input.SpeechConfirmed)
        {
            return new VoiceRouterVerdict(
                SemanticVoiceRouteDecision.Wait,
                EmptyRouteProbabilities,
                latencyMs,
                $"fallback:{reason}");
        }
        if (LlamaGemmaDecisionClient.IsExplicitHoldPhrase(trimmed))
        {
            return new VoiceRouterVerdict(
                SemanticVoiceRouteDecision.Wait,
                EmptyRouteProbabilities,
                latencyMs,
                "fallback:explicit_hold");
        }

        VoiceBrakeIntent idleIntent = VoiceBrakeClassifier.ClassifyBrakeIntent(trimmed);
        if (idleIntent.Kind == VoiceBrakeIntentKind.BrakeAndSteer)
        {
            return new VoiceRouterVerdict(
                SemanticVoiceRouteDecision.Run,
                EmptyRouteProbabilities,
                latencyMs,
                "fallback:idle_compound_redirect");
        }
        if (idleIntent.Kind == VoiceBrakeIntentKind.BrakeOnly ||
            ActiveTurnBargeInGuard.IsExplicitCancelOrStopUtterance(trimmed))
        {
            return new VoiceRouterVerdict(
                SemanticVoiceRouteDecision.Stop,
                EmptyRouteProbabilities,
                latencyMs,
                "fallback:idle_cancel");
        }
        return new VoiceRouterVerdict(
            SemanticVoiceRouteDecision.Run,
            EmptyRouteProbabilities,
            latencyMs,
            $"fallback:{reason}");
    }

    internal static bool TryReadScores(byte[] data, out double start, out double cancel)
    {
        start = cancel = 0;
        using var doc = JsonDocument.Parse(data);
        var root = doc.RootElement;
        return root.ValueKind == JsonValueKind.Object && root.TryGetProperty("answers", out var answers) &&
            answers.ValueKind == JsonValueKind.Object && Read(answers, "can_start_now", out start) &&
            Read(answers, "is_cancel_or_correction", out cancel);

        static bool Read(JsonElement answers, string name, out double score)
        {
            score = 0;
            return answers.TryGetProperty(name, out var entry) && entry.ValueKind == JsonValueKind.Object &&
                (!entry.TryGetProperty("type", out var type) || (type.ValueKind == JsonValueKind.String && type.ValueEquals("noul"))) &&
                entry.TryGetProperty("noul", out var n) && n.ValueKind == JsonValueKind.Number &&
                n.TryGetDouble(out score) && score is >= 0 and <= 1;
        }
    }

    internal static bool HasMeaningfulChange(string? previous, string current)
    {
        if (string.IsNullOrWhiteSpace(current)) return false;
        if (string.IsNullOrEmpty(previous)) return true;
        if (previous == current) return false;
        static IEnumerable<Rune> Cjk(string text) => text.EnumerateRunes().Where(r =>
            r.Value is >= 0x3400 and <= 0x4dbf or >= 0x4e00 and <= 0x9fff or >= 0xf900 and <= 0xfaff or >= 0x20000 and <= 0x2fa1f);
        using var old = Cjk(previous).GetEnumerator();
        bool changed = false;
        foreach (var rune in Cjk(current))
        {
            if (changed) return true;
            changed = !old.MoveNext() || old.Current != rune;
        }
        var before = Words.Matches(previous);
        var after = Words.Matches(current);
        if (after.Count > before.Count) return true;
        for (int i = 0; i < after.Count; ++i)
        {
            if (!after[i].Value.Equals(before[i].Value, StringComparison.OrdinalIgnoreCase) &&
                !(i == after.Count - 1 && after[i].Value.StartsWith(before[i].Value, StringComparison.OrdinalIgnoreCase)))
                return true;
        }
        return false;
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            PlanSuggested = null;
            ClearLocked();
        }
        _shutdown.Cancel();
        _http?.Dispose();
        _localPredictor?.Dispose();
        _shutdown.Dispose();
    }
}
