using System.Net.WebSockets;
using System.Text.Json;

namespace Skydive.Core;

/// <summary>Output metadata selectors supported by Voice Live standalone transcription <c>session.include</c>.</summary>
public enum DualRailIncludeSelector
{
    Segments = 0,
    Phrases = 1
}

public static class DualRailIncludeSelectorExtensions
{
    public static string ToWireValue(this DualRailIncludeSelector selector) => selector switch
    {
        DualRailIncludeSelector.Phrases => "item.input_audio_transcription.phrases",
        _ => "item.input_audio_transcription.segments"
    };
}

/// <summary>
/// Optional caller-supplied inline speaker reference (explicit opt-in ONLY, never persisted to disk).
/// </summary>
public sealed class DualRailSpeakerReference
{
    public DualRailSpeakerReference(string id, byte[] pcm16At16k, string? name = null)
    {
        Id = string.IsNullOrWhiteSpace(id) ? throw new ArgumentException("Speaker reference id is required.", nameof(id)) : id.Trim();
        Pcm16At16k = (byte[])(pcm16At16k ?? throw new ArgumentNullException(nameof(pcm16At16k))).Clone();
        Name = string.IsNullOrWhiteSpace(name) ? null : name.Trim();
    }

    public string Id { get; }
    public string? Name { get; }
    public byte[] Pcm16At16k { get; }

    internal Dictionary<string, object> ToWireObject()
    {
        var obj = new Dictionary<string, object>(3, StringComparer.Ordinal)
        {
            ["id"] = Id,
            ["audio"] = "data:audio/pcm;base64," + Convert.ToBase64String(Pcm16At16k)
        };
        if (!string.IsNullOrEmpty(Name))
            obj["name"] = Name;
        return obj;
    }
}

/// <summary>Configuration for the opt-in selective Dual-Rail cloud diarization client (macOS PR #139).</summary>
public sealed class DualRailDiarizationConfiguration
{
    public const string DefaultModel = "mai-transcribe-2";
    public const int DefaultSampleRate = 16_000;
    public const int DefaultChunkBytes = 6_400; // 200 ms @ 16 kHz mono PCM16
    public const double DefaultRequestTimeoutSeconds = 15.0;

    public DualRailDiarizationConfiguration(
        bool enabled = false,
        string model = DefaultModel,
        string? endpoint = null,
        string? language = null,
        int sampleRate = DefaultSampleRate,
        string apiVersion = "v1",
        bool diarization = true,
        bool? crossRequestSpeakerTracking = null,
        IReadOnlyList<DualRailSpeakerReference>? speakerReferences = null,
        IReadOnlyList<DualRailIncludeSelector>? include = null,
        IReadOnlyList<string>? keywords = null,
        int chunkBytes = DefaultChunkBytes,
        double requestTimeoutSeconds = DefaultRequestTimeoutSeconds)
    {
        Enabled = enabled;
        string trimmedModel = (model ?? string.Empty).Trim();
        Model = trimmedModel.Length == 0 ? DefaultModel : trimmedModel;
        string trimmedEp = (endpoint ?? string.Empty).Trim();
        Endpoint = trimmedEp.Length == 0 ? null : trimmedEp;
        string trimmedLang = (language ?? string.Empty).Trim();
        Language = trimmedLang.Length == 0 ? null : trimmedLang;
        SampleRate = sampleRate is 8_000 or 16_000 or 24_000 ? sampleRate : DefaultSampleRate;
        ApiVersion = string.IsNullOrWhiteSpace(apiVersion) ? "v1" : apiVersion.Trim();
        Diarization = diarization;
        CrossRequestSpeakerTracking = crossRequestSpeakerTracking;
        SpeakerReferences = speakerReferences is null ? null : speakerReferences.ToArray();
        Include = include is null ? [DualRailIncludeSelector.Segments, DualRailIncludeSelector.Phrases] : include.ToArray();
        Keywords = keywords is null ? [] : keywords.ToArray();
        ChunkBytes = Math.Max(640, chunkBytes);
        RequestTimeoutSeconds = double.IsFinite(requestTimeoutSeconds) && requestTimeoutSeconds > 0.0
            ? requestTimeoutSeconds
            : DefaultRequestTimeoutSeconds;
    }

    public bool Enabled { get; }
    public string Model { get; }
    public string? Endpoint { get; }
    public string? Language { get; }
    public int SampleRate { get; }
    public string ApiVersion { get; }
    public bool Diarization { get; }
    public bool? CrossRequestSpeakerTracking { get; }
    public IReadOnlyList<DualRailSpeakerReference>? SpeakerReferences { get; }
    public IReadOnlyList<DualRailIncludeSelector> Include { get; }
    public IReadOnlyList<string> Keywords { get; }
    public int ChunkBytes { get; }
    public double RequestTimeoutSeconds { get; }

    public static DualRailDiarizationConfiguration FromEnv(Func<string, string?>? envReader = null) =>
        new(
            enabled: SkydiveEnvConfig.ResolveDualRailDiarizationEnabled(envReader),
            model: SkydiveEnvConfig.ResolveDualRailModel(envReader),
            endpoint: SkydiveEnvConfig.ResolveDualRailEndpoint(envReader),
            keywords: SkydiveEnvConfig.ResolveDualRailKeywords(envReader));
}

/// <summary>
/// Strict selective trigger gate deciding whether a committed utterance fans out to cloud diarization.
/// Hard invariants: default OFF, never when auto-degraded, never on urgent brake, never on <c>&lt; 1500 ms</c>,
/// triggers ONLY when <c>MeetingAssist</c> OR (<c>voicedMs &gt;= 2000 &amp;&amp; localOverlapDetected</c>).
/// </summary>
public static class DualRailTriggerPolicy
{
    public const int MinShortTurnGuardMs = 1_500;
    public const int MinOverlapVoicedMs = 2_000;

    public static bool ShouldTrigger(
        bool enabled,
        bool isDegradedForSession,
        VoiceInteractionMode mode,
        int voicedMs,
        bool localOverlapDetected,
        bool isUrgentBrake)
    {
        if (!enabled || isDegradedForSession || isUrgentBrake || voicedMs < MinShortTurnGuardMs)
            return false;

        if (mode == VoiceInteractionMode.MeetingAssist)
            return true;

        return voicedMs >= MinOverlapVoicedMs && localOverlapDetected;
    }
}

public sealed record DiarizedTranscriptSegment(
    string? Id,
    string Speaker,
    double Start,
    double End,
    string Text);

public sealed record DiarizedTranscriptPhrase(
    string? Speaker,
    string Text,
    int OffsetMilliseconds,
    int DurationMilliseconds,
    string? Locale = null);

public sealed class DualRailDiarizationResult
{
    public DualRailDiarizationResult(
        string itemId,
        string transcript,
        IReadOnlyList<DiarizedTranscriptSegment> segments,
        IReadOnlyList<DiarizedTranscriptPhrase>? phrases = null,
        int? audioStartMs = null,
        int? audioEndMs = null,
        double? usageSeconds = null)
    {
        ItemId = itemId ?? string.Empty;
        Transcript = transcript ?? string.Empty;
        Segments = segments ?? [];
        Phrases = phrases ?? [];
        AudioStartMs = audioStartMs;
        AudioEndMs = audioEndMs;
        UsageSeconds = usageSeconds;
    }

    public string ItemId { get; }
    public string Transcript { get; }
    public IReadOnlyList<DiarizedTranscriptSegment> Segments { get; }
    public IReadOnlyList<DiarizedTranscriptPhrase> Phrases { get; }
    public int? AudioStartMs { get; }
    public int? AudioEndMs { get; }
    public double? UsageSeconds { get; }

    public IReadOnlyList<string> OrderedSpeakers
    {
        get
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var ordered = new List<string>();
            for (int i = 0; i < Segments.Count; i++)
            {
                string sp = Segments[i].Speaker;
                if (!string.IsNullOrEmpty(sp) && seen.Add(sp))
                    ordered.Add(sp);
            }
            return ordered;
        }
    }

    public string FormattedMultiSpeakerTranscript
    {
        get
        {
            if (Segments.Count == 0)
                return Transcript;
            var parts = new List<string>(Segments.Count);
            for (int i = 0; i < Segments.Count; i++)
            {
                string text = Segments[i].Text.Trim();
                if (text.Length > 0)
                    parts.Add($"[{Segments[i].Speaker}] {text}");
            }
            return parts.Count == 0 ? Transcript : string.Join(" / ", parts);
        }
    }
}

/// <summary>
/// Strictly opt-in, single-flight selective Cloud Truth Rail client implementing Voice Live standalone
/// transcription (<c>api-version=v1&amp;intent=transcription</c>) over .NET BCL <see cref="IVoiceSocketAdapter"/>
/// (macOS PR #139). Default OFF; never blocks or mutates primary ASR; latches permanent session auto-degrade
/// on unsupported diarization/include errors with structured error-code telemetry only.
/// </summary>
public sealed class DualRailDiarizationClient : IDisposable
{
    public static readonly IReadOnlySet<string> AutoDegradeErrorCodes = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "diarization_not_supported",
        "invalid_include_configuration",
        "transcription_upstream_not_configured",
        "invalid_input_audio_transcription_model"
    };

    private readonly AzureConnection? _connection;
    private readonly Func<string, string?>? _envReader;
    private readonly Func<CancellationToken, Task<IReadOnlyDictionary<string, string>>>? _headersOverride;
    private readonly Func<IVoiceSocketAdapter> _socketFactory;
    private readonly ITelemetrySink? _telemetry;

    private readonly SemaphoreSlim _singleFlight = new(1, 1);
    private readonly object _stateLock = new();
    private CancellationTokenSource? _activeTurnCts;
    private bool _isDegradedForSession;
    private string? _degradedReason;
    private int _degradationEventCount;
    private int _requestCount;
    private bool _disposed;

    public DualRailDiarizationClient(
        DualRailDiarizationConfiguration? configuration = null,
        AzureConnection? connection = null,
        Func<string, string?>? envReader = null,
        Func<CancellationToken, Task<IReadOnlyDictionary<string, string>>>? headersOverride = null,
        Func<IVoiceSocketAdapter>? socketFactory = null,
        ITelemetrySink? telemetry = null)
    {
        _envReader = envReader;
        Configuration = configuration ?? DualRailDiarizationConfiguration.FromEnv(envReader);
        _connection = connection;
        _headersOverride = headersOverride;
        _socketFactory = socketFactory ?? (() => new ClientWebSocketAdapter());
        _telemetry = telemetry;
    }

    public DualRailDiarizationConfiguration Configuration { get; }

    public bool IsDegradedForSession { get { lock (_stateLock) return _isDegradedForSession; } }
    public string? DegradedReason { get { lock (_stateLock) return _degradedReason; } }
    public int DegradationEventCount { get { lock (_stateLock) return _degradationEventCount; } }
    public int RequestCount { get { lock (_stateLock) return _requestCount; } }

    public static Uri BuildWebSocketUri(
        DualRailDiarizationConfiguration configuration,
        Func<string, string?>? envReader = null)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        string? endpoint = configuration.Endpoint
            ?? SkydiveEnvConfig.ResolveDualRailEndpoint(envReader)
            ?? SkydiveEnvConfig.ResolveAzureEndpoint(envReader);
        if (string.IsNullOrWhiteSpace(endpoint))
            throw new InvalidOperationException("missing_endpoint");

        Uri normalized = AzureConnection.NormalizeVoiceLiveEndpoint(endpoint, preserveCustomPath: false);
        if (!string.Equals(configuration.ApiVersion, "v1", StringComparison.Ordinal))
        {
            var builder = new UriBuilder(normalized)
            {
                Query = $"api-version={Uri.EscapeDataString(configuration.ApiVersion)}&intent=transcription"
            };
            return builder.Uri;
        }
        return normalized;
    }

    public static Dictionary<string, object?> MakeSessionUpdatePayload(
        DualRailDiarizationConfiguration configuration,
        int? sampleRateOverride = null)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        int effectiveRate = sampleRateOverride is 8_000 or 16_000 or 24_000
            ? sampleRateOverride.Value
            : configuration.SampleRate;

        var transcription = new Dictionary<string, object?>(6, StringComparer.Ordinal)
        {
            ["model"] = configuration.Model,
            ["diarization"] = configuration.Diarization
        };

        if (!string.IsNullOrWhiteSpace(configuration.Language) &&
            !configuration.Language.Contains(',', StringComparison.Ordinal))
        {
            transcription["language"] = configuration.Language.Trim();
        }

        // Strictly honor explicit opt-out: when CrossRequestSpeakerTracking == false,
        // NEVER flip it to true — omit speaker_references instead.
        if (configuration.CrossRequestSpeakerTracking == false)
        {
            transcription["cross_request_speaker_tracking"] = false;
        }
        else
        {
            if (configuration.CrossRequestSpeakerTracking is { } tracking)
                transcription["cross_request_speaker_tracking"] = tracking;
            if (configuration.SpeakerReferences is { Count: > 0 } refs)
            {
                transcription["speaker_references"] = refs.Take(10).Select(static r => r.ToWireObject()).ToArray();
            }
        }

        int maxKeywords = configuration.Model.Contains("2.5", StringComparison.Ordinal) ? 10_000 : 200;
        var sanitizedKeywords = new List<string>();
        for (int i = 0; i < configuration.Keywords.Count && sanitizedKeywords.Count < maxKeywords; i++)
        {
            string kw = configuration.Keywords[i].Replace(',', ' ').Trim();
            if (kw.Length == 0)
                continue;
            sanitizedKeywords.Add(kw.Length <= 50 ? kw : kw[..50]);
        }
        if (sanitizedKeywords.Count > 0)
            transcription["keywords"] = sanitizedKeywords.ToArray();

        var sessionObj = new Dictionary<string, object?>(3, StringComparer.Ordinal)
        {
            ["type"] = "transcription",
            ["audio"] = new Dictionary<string, object?>(1, StringComparer.Ordinal)
            {
                ["input"] = new Dictionary<string, object?>(3, StringComparer.Ordinal)
                {
                    ["format"] = new Dictionary<string, object?>(2, StringComparer.Ordinal)
                    {
                        ["type"] = "audio/pcm",
                        ["rate"] = effectiveRate
                    },
                    ["transcription"] = transcription,
                    ["turn_detection"] = null
                }
            }
        };

        if (configuration.Include.Count > 0)
            sessionObj["include"] = configuration.Include.Select(static s => s.ToWireValue()).ToArray();

        return new Dictionary<string, object?>(2, StringComparer.Ordinal)
        {
            ["type"] = "session.update",
            ["session"] = sessionObj
        };
    }

    public static DualRailDiarizationResult? ParseCompletedEvent(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object)
            return null;
        if (!TryGetString(root, "type", out string? type) ||
            !string.Equals(type, "conversation.item.input_audio_transcription.completed", StringComparison.Ordinal))
        {
            return null;
        }

        string itemId = TryGetString(root, "item_id", out string? id) ? id ?? string.Empty : string.Empty;
        string transcript = TryGetString(root, "transcript", out string? tr) ? tr ?? string.Empty : string.Empty;
        int? audioStartMs = TryGetInt(root, "audio_start_ms");
        int? audioEndMs = TryGetInt(root, "audio_end_ms");
        double? usageSeconds = root.TryGetProperty("usage", out JsonElement usage) && usage.ValueKind == JsonValueKind.Object
            ? TryGetDouble(usage, "seconds")
            : null;

        var segments = new List<DiarizedTranscriptSegment>();
        if (root.TryGetProperty("segments", out JsonElement segsEl) && segsEl.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement seg in segsEl.EnumerateArray())
            {
                if (seg.ValueKind != JsonValueKind.Object)
                    continue;
                string segText = TryGetString(seg, "text", out string? st) ? st ?? string.Empty : string.Empty;
                string speaker =
                    (TryGetString(seg, "speaker", out string? s1) && !string.IsNullOrEmpty(s1) ? s1 : null) ??
                    (TryGetString(seg, "speaker_id", out string? s2) && !string.IsNullOrEmpty(s2) ? s2 : null) ??
                    (TryGetString(seg, "speakerId", out string? s3) && !string.IsNullOrEmpty(s3) ? s3 : null) ??
                    (TryGetString(seg, "speaker_label", out string? s4) && !string.IsNullOrEmpty(s4) ? s4 : null) ??
                    "speaker_unknown";

                double start =
                    TryGetDouble(seg, "start") ??
                    TryGetDouble(seg, "start_seconds") ??
                    (TryGetDouble(seg, "offset_milliseconds") is { } offMs ? offMs / 1000.0 : 0.0);

                double end =
                    TryGetDouble(seg, "end") ??
                    TryGetDouble(seg, "end_seconds") ??
                    (TryGetDouble(seg, "offset_milliseconds") is { } off2 && TryGetDouble(seg, "duration_milliseconds") is { } dur2
                        ? (off2 + dur2) / 1000.0
                        : start);

                string? segId = TryGetString(seg, "id", out string? sid) ? sid : null;
                segments.Add(new DiarizedTranscriptSegment(segId, speaker, start, Math.Max(start, end), segText));
            }
        }

        var phrases = new List<DiarizedTranscriptPhrase>();
        if (root.TryGetProperty("phrases", out JsonElement phrEl) && phrEl.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement phr in phrEl.EnumerateArray())
            {
                if (phr.ValueKind != JsonValueKind.Object)
                    continue;
                string pText = TryGetString(phr, "text", out string? pt) ? pt ?? string.Empty : string.Empty;
                int offsetMs = TryGetInt(phr, "offset_milliseconds") ?? 0;
                int durationMs = TryGetInt(phr, "duration_milliseconds") ?? 0;
                string? speaker =
                    (TryGetString(phr, "speaker", out string? ps1) && !string.IsNullOrEmpty(ps1) ? ps1 : null) ??
                    (TryGetString(phr, "speaker_id", out string? ps2) && !string.IsNullOrEmpty(ps2) ? ps2 : null);
                string? locale = TryGetString(phr, "locale", out string? loc) ? loc : null;
                phrases.Add(new DiarizedTranscriptPhrase(speaker, pText, offsetMs, durationMs, locale));
            }
        }

        return new DualRailDiarizationResult(itemId, transcript, segments, phrases, audioStartMs, audioEndMs, usageSeconds);
    }

    public async Task<DualRailDiarizationResult?> DiarizeIfTriggeredAsync(
        ReadOnlyMemory<byte> pcmData,
        int sampleRate,
        VoiceInteractionMode mode,
        int voicedMs,
        bool localOverlapDetected,
        bool isUrgentBrake,
        CancellationToken ct = default)
    {
        if (pcmData.IsEmpty)
            return null;

        bool degraded;
        lock (_stateLock)
        {
            if (_disposed)
                return null;
            degraded = _isDegradedForSession;
        }

        if (!DualRailTriggerPolicy.ShouldTrigger(
                Configuration.Enabled,
                degraded,
                mode,
                voicedMs,
                localOverlapDetected,
                isUrgentBrake))
        {
            return null;
        }

        // Single-flight: skip cleanly if another Dual-Rail turn is already in flight or client was disposed concurrently.
        try
        {
            if (!_singleFlight.Wait(0))
                return null;
        }
        catch (ObjectDisposedException)
        {
            return null;
        }

        CancellationTokenSource? linkedCts = null;
        try
        {
            lock (_stateLock)
            {
                if (_disposed || _isDegradedForSession)
                    return null;
                linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                linkedCts.CancelAfter(TimeSpan.FromSeconds(Math.Max(0.5, Configuration.RequestTimeoutSeconds)));
                _activeTurnCts = linkedCts;
            }

            return await PerformDiarizationTurnAsync(pcmData, sampleRate, linkedCts.Token).ConfigureAwait(false);
        }
        finally
        {
            lock (_stateLock)
            {
                if (ReferenceEquals(_activeTurnCts, linkedCts))
                    _activeTurnCts = null;
            }
            try { linkedCts?.Dispose(); } catch { }
            try { _singleFlight.Release(); } catch (ObjectDisposedException) { }
        }
    }

    public void CancelActiveTurn()
    {
        CancellationTokenSource? active;
        lock (_stateLock)
            active = _activeTurnCts;
        try { active?.Cancel(); } catch (ObjectDisposedException) { }
    }

    public void ResetSessionDegradation()
    {
        lock (_stateLock)
        {
            _isDegradedForSession = false;
            _degradedReason = null;
        }
    }

    public void Dispose()
    {
        CancellationTokenSource? active;
        lock (_stateLock)
        {
            if (_disposed)
                return;
            _disposed = true;
            active = _activeTurnCts;
            _activeTurnCts = null;
        }
        try { active?.Cancel(); } catch (ObjectDisposedException) { }
        _singleFlight.Dispose();
    }

    private async Task<DualRailDiarizationResult?> PerformDiarizationTurnAsync(
        ReadOnlyMemory<byte> pcmData,
        int inputSampleRate,
        CancellationToken ct)
    {
        Uri uri;
        IReadOnlyDictionary<string, string> headers;
        try
        {
            uri = BuildWebSocketUri(Configuration, _envReader);
            if (_headersOverride is not null)
                headers = await _headersOverride(ct).ConfigureAwait(false);
            else if (_connection is not null)
                headers = await _connection.GetWebSocketAuthHeadersForTargetAsync(uri, ct, forTranscription: true).ConfigureAwait(false);
            else
                throw new InvalidOperationException("auth_unavailable");
        }
        catch (Exception ex)
        {
            _telemetry?.RecordEvent("voice.dual_rail_skipped", 0, new Dictionary<string, object?>
            {
                ["reason"] = "endpoint_or_auth_unavailable",
                ["model"] = Configuration.Model,
                ["error_code"] = StructuredErrorCode(ex)
            });
            return null;
        }

        int wireSampleRate = inputSampleRate is 8_000 or 16_000 or 24_000
            ? inputSampleRate
            : Configuration.SampleRate;

        await using IVoiceSocketAdapter socket = _socketFactory();
        try
        {
            await socket.ConnectAsync(uri, headers, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _telemetry?.RecordEvent("voice.dual_rail_error", 0, new Dictionary<string, object?>
            {
                ["stage"] = "connect",
                ["model"] = Configuration.Model,
                ["error_code"] = StructuredErrorCode(ex)
            });
            return null;
        }

        lock (_stateLock)
            _requestCount++;

        try
        {
            string sessionUpdateJson = JsonSerializer.Serialize(MakeSessionUpdatePayload(Configuration, wireSampleRate));
            bool sentUpdate = false;
            bool sessionReady = false;

            while (!sessionReady)
            {
                string? raw = await socket.ReceiveTextAsync(ct).ConfigureAwait(false);
                if (raw is null)
                    return null;

                using JsonDocument doc = JsonDocument.Parse(raw);
                JsonElement root = doc.RootElement;
                if (!TryGetString(root, "type", out string? eventType) || string.IsNullOrEmpty(eventType))
                    continue;

                if (string.Equals(eventType, "session.created", StringComparison.Ordinal))
                {
                    if (!sentUpdate)
                    {
                        await socket.SendTextAsync(sessionUpdateJson, ct).ConfigureAwait(false);
                        sentUpdate = true;
                    }
                }
                else if (string.Equals(eventType, "session.updated", StringComparison.Ordinal))
                {
                    sessionReady = true;
                }
                else if (TryExtractServerError(root, out string? errCode, out int? httpStatus))
                {
                    HandleServerError(errCode, httpStatus);
                    return null;
                }
            }

            int chunkBytes = Math.Max(640, Configuration.ChunkBytes);
            int offset = 0;
            while (offset < pcmData.Length)
            {
                int len = Math.Min(chunkBytes, pcmData.Length - offset);
                string base64 = Convert.ToBase64String(pcmData.Span.Slice(offset, len));
                string appendJson = JsonSerializer.Serialize(new Dictionary<string, string>(2, StringComparer.Ordinal)
                {
                    ["type"] = "input_audio_buffer.append",
                    ["audio"] = base64
                });
                await socket.SendTextAsync(appendJson, ct).ConfigureAwait(false);
                offset += len;
            }

            await socket.SendTextAsync("{\"type\":\"input_audio_buffer.commit\"}", ct).ConfigureAwait(false);

            while (true)
            {
                string? raw = await socket.ReceiveTextAsync(ct).ConfigureAwait(false);
                if (raw is null)
                    return null;

                using JsonDocument doc = JsonDocument.Parse(raw);
                JsonElement root = doc.RootElement;
                if (!TryGetString(root, "type", out string? eventType) || string.IsNullOrEmpty(eventType))
                    continue;

                if (string.Equals(eventType, "conversation.item.input_audio_transcription.completed", StringComparison.Ordinal) &&
                    ParseCompletedEvent(root) is { } parsed)
                {
                    _telemetry?.RecordEvent("voice.dual_rail_completed", 0, new Dictionary<string, object?>
                    {
                        ["model"] = Configuration.Model,
                        ["segment_count"] = parsed.Segments.Count,
                        ["speaker_count"] = parsed.OrderedSpeakers.Count,
                        ["phrase_count"] = parsed.Phrases.Count
                    });
                    return parsed;
                }

                if (TryExtractServerError(root, out string? errCode, out int? httpStatus))
                {
                    HandleServerError(errCode, httpStatus);
                    return null;
                }
            }
        }
        catch (Exception ex)
        {
            _telemetry?.RecordEvent("voice.dual_rail_error", 0, new Dictionary<string, object?>
            {
                ["stage"] = "turn",
                ["model"] = Configuration.Model,
                ["error_code"] = StructuredErrorCode(ex)
            });
            return null;
        }
        finally
        {
            using var closeCts = new CancellationTokenSource(TimeSpan.FromSeconds(1));
            try
            {
                await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "done", closeCts.Token).ConfigureAwait(false);
            }
            catch
            {
                // DisposeAsync aborts cleanly.
            }
        }
    }

    private void HandleServerError(string? code, int? httpStatus)
    {
        string? normalized = string.IsNullOrWhiteSpace(code) ? null : code.Trim().ToLowerInvariant();
        if (normalized is not null && AutoDegradeErrorCodes.Contains(normalized))
        {
            bool emitDegrade = false;
            lock (_stateLock)
            {
                if (!_isDegradedForSession)
                {
                    _isDegradedForSession = true;
                    _degradedReason = normalized;
                    _degradationEventCount++;
                    emitDegrade = true;
                }
            }

            if (emitDegrade)
            {
                var fields = new Dictionary<string, object?>
                {
                    ["reason"] = normalized,
                    ["model"] = Configuration.Model
                };
                if (httpStatus.HasValue)
                    fields["http_status"] = httpStatus.Value;
                _telemetry?.RecordEvent("voice.dual_rail_degraded", 0, fields);
            }
            return;
        }

        var errFields = new Dictionary<string, object?>
        {
            ["code"] = normalized ?? "unknown",
            ["model"] = Configuration.Model
        };
        if (httpStatus.HasValue)
            errFields["http_status"] = httpStatus.Value;
        _telemetry?.RecordEvent("voice.dual_rail_error", 0, errFields);
    }

    private static bool TryExtractServerError(JsonElement root, out string? code, out int? httpStatus)
    {
        code = null;
        httpStatus = null;
        if (!TryGetString(root, "type", out string? type) ||
            (!string.Equals(type, "error", StringComparison.Ordinal) &&
             !string.Equals(type, "conversation.item.input_audio_transcription.failed", StringComparison.Ordinal)))
        {
            return false;
        }

        if (root.TryGetProperty("error", out JsonElement errObj) && errObj.ValueKind == JsonValueKind.Object)
        {
            TryGetString(errObj, "code", out code);
            httpStatus = TryGetInt(errObj, "status") ?? TryGetInt(errObj, "http_status");
            return true;
        }

        TryGetString(root, "code", out code);
        httpStatus = TryGetInt(root, "status") ?? TryGetInt(root, "http_status");
        return true;
    }

    private static string StructuredErrorCode(Exception ex) => ex switch
    {
        OperationCanceledException => "timeout_or_canceled",
        JsonException => "invalid_json",
        WebSocketException wse => $"websocket_{wse.WebSocketErrorCode.ToString().ToLowerInvariant()}",
        HttpRequestException => "http_request_error",
        InvalidOperationException ioe when ioe.Message is "missing_endpoint" or "auth_unavailable" => ioe.Message,
        _ => ex.GetType().Name.ToLowerInvariant()
    };

    private static bool TryGetString(JsonElement obj, string propertyName, out string? value)
    {
        if (obj.TryGetProperty(propertyName, out JsonElement prop) && prop.ValueKind == JsonValueKind.String)
        {
            value = prop.GetString();
            return true;
        }
        value = null;
        return false;
    }

    private static int? TryGetInt(JsonElement obj, string propertyName)
    {
        if (!obj.TryGetProperty(propertyName, out JsonElement prop))
            return null;
        if (prop.ValueKind == JsonValueKind.Number)
        {
            if (prop.TryGetInt32(out int i))
                return i;
            if (prop.TryGetDouble(out double d) && double.IsFinite(d))
                return (int)Math.Round(d);
        }
        return null;
    }

    private static double? TryGetDouble(JsonElement obj, string propertyName)
    {
        if (!obj.TryGetProperty(propertyName, out JsonElement prop))
            return null;
        if (prop.ValueKind == JsonValueKind.Number && prop.TryGetDouble(out double d) && double.IsFinite(d))
            return d;
        return null;
    }
}
