using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Skydive.Core;

public sealed record MemoryExecutedCommand(
    string Tool,
    string RawLine,
    bool Ok,
    string? Error = null);

public sealed record MemoryTrajectoryRecord(
    string UserPrompt,
    IReadOnlyList<string>? FrontmostApps = null,
    IReadOnlyList<MemoryExecutedCommand>? ExecutedCommands = null,
    bool Interrupted = false,
    bool AppliedLongTermMemoryPatch = false,
    DateTimeOffset? Timestamp = null)
{
    public IReadOnlyList<string> EffectiveFrontmostApps => FrontmostApps ?? [];
    public IReadOnlyList<MemoryExecutedCommand> EffectiveExecutedCommands => ExecutedCommands ?? [];
}

public enum MemoryConsolidationReason
{
    ExplicitUserCue,
    FallbackRetryPattern,
    SessionWrapUp
}

public static class MemoryConsolidationReasonExtensions
{
    public static string ToWireValue(this MemoryConsolidationReason reason) => reason switch
    {
        MemoryConsolidationReason.ExplicitUserCue => "explicit_user_cue",
        MemoryConsolidationReason.FallbackRetryPattern => "fallback_retry_pattern",
        MemoryConsolidationReason.SessionWrapUp => "session_wrap_up",
        _ => "unknown"
    };
}

public sealed record MemoryConsolidationPatch(
    [property: JsonPropertyName("memory_add")] IReadOnlyList<string>? MemoryAdd = null,
    [property: JsonPropertyName("memory_remove")] IReadOnlyList<string>? MemoryRemove = null,
    [property: JsonPropertyName("preferences_add")] IReadOnlyList<string>? PreferencesAdd = null,
    [property: JsonPropertyName("preferences_remove")] IReadOnlyList<string>? PreferencesRemove = null)
{
    public IReadOnlyList<string> EffectiveMemoryAdd => MemoryAdd ?? [];
    public IReadOnlyList<string> EffectiveMemoryRemove => MemoryRemove ?? [];
    public IReadOnlyList<string> EffectivePreferencesAdd => PreferencesAdd ?? [];
    public IReadOnlyList<string> EffectivePreferencesRemove => PreferencesRemove ?? [];

    public bool IsEmpty =>
        EffectiveMemoryAdd.Count == 0 &&
        EffectiveMemoryRemove.Count == 0 &&
        EffectivePreferencesAdd.Count == 0 &&
        EffectivePreferencesRemove.Count == 0;
}

public sealed record MemoryConsolidationResult(
    MemoryConsolidationReason Reason,
    IReadOnlyList<string>? AddedMemory = null,
    IReadOnlyList<string>? RemovedMemory = null,
    IReadOnlyList<string>? AddedPreferences = null,
    IReadOnlyList<string>? RemovedPreferences = null,
    bool Skipped = false,
    string? SkipReason = null)
{
    public IReadOnlyList<string> EffectiveAddedMemory => AddedMemory ?? [];
    public IReadOnlyList<string> EffectiveRemovedMemory => RemovedMemory ?? [];
    public IReadOnlyList<string> EffectiveAddedPreferences => AddedPreferences ?? [];
    public IReadOnlyList<string> EffectiveRemovedPreferences => RemovedPreferences ?? [];

    public bool DidMutate =>
        EffectiveAddedMemory.Count > 0 ||
        EffectiveRemovedMemory.Count > 0 ||
        EffectiveAddedPreferences.Count > 0 ||
        EffectiveRemovedPreferences.Count > 0;

    public IReadOnlyList<string> NoticeLines
    {
        get
        {
            var lines = new List<string>();
            foreach (string item in EffectiveAddedMemory)
                lines.Add($"+ Added to memory.md: {item}");
            foreach (string item in EffectiveRemovedMemory)
                lines.Add($"- Removed from memory.md: {item}");
            foreach (string item in EffectiveAddedPreferences)
                lines.Add($"+ Added to preferences.md: {item}");
            foreach (string item in EffectiveRemovedPreferences)
                lines.Add($"- Removed from preferences.md: {item}");
            return lines;
        }
    }
}

/// <summary>
/// Pure, deterministic event-gated trigger deciding whether a trajectory batch merits background memory distillation.
/// Guarantees zero triggers on repetitive rapid keyboard bursts or pure small talk (aligned 1:1 with macOS PR #45).
/// </summary>
public static class MemoryConsolidationTrigger
{
    private static readonly string[] ChineseCueSubstrings =
    [
        "记住", "记一下", "记下来", "帮我记",
        "以后", "下次", "默认", "别再", "不要再",
        "每次", "习惯", "我喜欢", "我偏好", "偏好"
    ];

    private static readonly string[] EnglishCuePhrases =
    [
        "from now on", "default to", "next time",
        "never again", "don't ever", "do not ever"
    ];

    private static readonly Regex[] EnglishCueWordRegexes =
    [
        new(@"\bremember\b", RegexOptions.Compiled | RegexOptions.CultureInvariant),
        new(@"\balways\b", RegexOptions.Compiled | RegexOptions.CultureInvariant),
        new(@"\bprefer\b", RegexOptions.Compiled | RegexOptions.CultureInvariant)
    ];

    private static readonly HashSet<string> ClearOrRetargetKeyTokens = new(StringComparer.OrdinalIgnoreCase)
    {
        "cmd+a", "command+a", "meta+a", "ctrl+a", "control+a",
        "backspace", "delete", "forwarddelete", "esc", "escape",
        "cmd+backspace", "cmd+delete", "ctrl+backspace", "ctrl+delete", "ctrl+u",
        "cmd+f", "cmd+k", "cmd+l", "ctrl+f", "ctrl+k", "ctrl+l"
    };

    private static readonly HashSet<string> SubmitKeyTokens = new(StringComparer.OrdinalIgnoreCase)
    {
        "enter", "return", "kp_enter"
    };

    private static readonly HashSet<string> SubstantiveNonPressTools = new(StringComparer.OrdinalIgnoreCase)
    {
        "text", "click", "hotkey", "hold", "confirm"
    };

    private static readonly HashSet<string> RecoverySubstantiveTools = new(StringComparer.OrdinalIgnoreCase)
    {
        "text", "click", "hotkey", "press", "hold", "scroll"
    };

    public static MemoryConsolidationReason? Evaluate(
        IReadOnlyList<MemoryTrajectoryRecord> records,
        bool isSessionEnding = false)
    {
        if (records is null || records.Count == 0)
            return null;
        if (MatchesExplicitUserCue(records))
            return MemoryConsolidationReason.ExplicitUserCue;
        if (MatchesFallbackRetryPattern(records))
            return MemoryConsolidationReason.FallbackRetryPattern;
        if (MatchesSubstantiveWrapUp(records, isSessionEnding))
            return MemoryConsolidationReason.SessionWrapUp;
        return null;
    }

    public static bool MatchesExplicitUserCue(IReadOnlyList<MemoryTrajectoryRecord> records)
    {
        foreach (var record in records)
        {
            if (record.AppliedLongTermMemoryPatch)
                continue;
            string prompt = (record.UserPrompt ?? string.Empty).Trim();
            if (prompt.Length == 0)
                continue;
            foreach (string cue in ChineseCueSubstrings)
            {
                if (prompt.Contains(cue, StringComparison.Ordinal))
                    return true;
            }
            string lower = prompt.ToLowerInvariant();
            foreach (string phrase in EnglishCuePhrases)
            {
                if (lower.Contains(phrase, StringComparison.Ordinal))
                    return true;
            }
            foreach (var regex in EnglishCueWordRegexes)
            {
                if (regex.IsMatch(lower))
                    return true;
            }
        }
        return false;
    }

    public static bool MatchesFallbackRetryPattern(IReadOnlyList<MemoryTrajectoryRecord> records) =>
        records.Any(static record => HasRetryWithinTurn(record.EffectiveExecutedCommands));

    private static bool HasRetryWithinTurn(IReadOnlyList<MemoryExecutedCommand> commands)
    {
        if (commands.Count < 2)
            return false;

        // (a) Text replacement / query fallback followed by successful interaction.
        string? lastTextPayload = null;
        bool sawClearOrRetarget = false;
        bool sawReplacedText = false;

        foreach (var cmd in commands)
        {
            string tool = (cmd.Tool ?? string.Empty).Trim().ToLowerInvariant();
            string key = tool is "press" or "hotkey" ? ExtractKeyToken(cmd.RawLine) : string.Empty;
            bool submit = tool == "press" && SubmitKeyTokens.Contains(key);
            bool retarget = cmd.Ok && ClearOrRetargetKeyTokens.Contains(key);
            if (sawReplacedText && cmd.Ok && (tool is "click" or "text" || submit))
                return true;
            if (cmd.Ok && (tool == "click" || submit || (tool == "hotkey" && !retarget)))
            {
                lastTextPayload = null;
                sawClearOrRetarget = false;
                sawReplacedText = false;
                continue;
            }

            if (tool == "text")
            {
                string payload = ExtractTextPayload(cmd.RawLine);
                if (payload.Length == 0)
                    continue;
                if (lastTextPayload is not null)
                {
                    if (sawClearOrRetarget && !string.Equals(payload, lastTextPayload, StringComparison.Ordinal))
                    {
                        sawReplacedText = true;
                        lastTextPayload = payload;
                        sawClearOrRetarget = false;
                    }
                    else if (!string.Equals(payload, lastTextPayload, StringComparison.Ordinal))
                    {
                        lastTextPayload = payload;
                        sawClearOrRetarget = false;
                    }
                }
                else
                {
                    lastTextPayload = payload;
                    sawClearOrRetarget = false;
                }
            }
            else if (retarget && lastTextPayload is not null && !sawReplacedText)
            {
                sawClearOrRetarget = true;
            }
        }

        // (b) Error diagnostic followed by recovery.
        bool sawFailure = false;
        foreach (var cmd in commands)
        {
            string tool = (cmd.Tool ?? string.Empty).Trim().ToLowerInvariant();
            if (!cmd.Ok)
                sawFailure = true;
            else if (sawFailure && RecoverySubstantiveTools.Contains(tool))
                return true;
        }

        return false;
    }

    public static bool MatchesSubstantiveWrapUp(
        IReadOnlyList<MemoryTrajectoryRecord> records,
        bool isSessionEnding)
    {
        if (!isSessionEnding)
            return false;
        if (!records.Any(static r => !string.IsNullOrWhiteSpace(r.UserPrompt)))
            return false;
        if (!records.Any(static r => !r.Interrupted))
            return false;

        var commands = records.SelectMany(static r => r.EffectiveExecutedCommands).ToList();
        if (commands.Count == 0)
            return false;

        int pressCount = commands.Count(static c => string.Equals(c.Tool, "press", StringComparison.OrdinalIgnoreCase));
        int textCount = commands.Count(static c => string.Equals(c.Tool, "text", StringComparison.OrdinalIgnoreCase) && c.Ok);
        if (pressCount >= 6 && textCount == 0 && (double)pressCount / commands.Count >= 0.75)
            return false;

        var distinctSignatures = new HashSet<string>(StringComparer.Ordinal);
        foreach (var cmd in commands)
        {
            if (!cmd.Ok)
                continue;
            string tool = (cmd.Tool ?? string.Empty).Trim().ToLowerInvariant();
            if (!SubstantiveNonPressTools.Contains(tool))
                continue;
            string normalizedLine = (cmd.RawLine ?? string.Empty).Trim().ToLowerInvariant();
            distinctSignatures.Add($"{tool}:{normalizedLine}");
        }

        return distinctSignatures.Count >= 2;
    }

    private static string ExtractTextPayload(string? rawLine)
    {
        string trimmed = (rawLine ?? string.Empty).Trim();
        if (trimmed.StartsWith("text ", StringComparison.OrdinalIgnoreCase))
            return trimmed[5..].Trim().ToLowerInvariant();
        return trimmed.ToLowerInvariant();
    }

    private static string ExtractKeyToken(string? rawLine)
    {
        string trimmed = (rawLine ?? string.Empty).Trim().ToLowerInvariant();
        if (trimmed.StartsWith("press ", StringComparison.Ordinal))
            return trimmed[6..].Trim();
        if (trimmed.StartsWith("hotkey ", StringComparison.Ordinal))
            return trimmed[7..].Trim();
        return trimmed;
    }
}

/// <summary>
/// Off-hot-path plain-text memory distiller backed by `/openai/v1/responses`
/// (`store: false`, `stream: false`, `reasoning.effort = none`, `max_output_tokens = 300`, ZERO screenshots)
/// with local precompiled secret/JWT/OTP/URL-token/coordinate/greeting filtering and generation-fenced writes
/// (aligned 1:1 with macOS PR #45 `MemoryConsolidator`).
/// </summary>
public sealed class MemoryConsolidator : IDisposable
{
    public const double DefaultCooldownSeconds = 30.0;
    public const int DefaultMaxOutputTokens = 300;
    public const string MemoryConsolidationEnvVar = "SKYDIVE_MEMORY_CONSOLIDATION";

    public const string DistillerSystemPrompt = """
        You are a concise cross-session memory distiller for a desktop assistant.
        Inspect the existing long-term memory files (`memory.md`, `preferences.md`) and the recent user prompts + compact tool trajectory.
        Extract ONLY durable, reusable knowledge worth remembering across future sessions, and return STRICT JSON ONLY (no markdown fences, no commentary):
        {"memory_add": ["..."], "memory_remove": ["..."], "preferences_add": ["..."], "preferences_remove": ["..."]}

        What TO capture (only when clearly evidenced by the trajectory or explicit user instruction):
        1. Entity, contact, or project aliases & working search queries (for non-Latin/Chinese names, include both the native form and the romanized/search form when observed).
        2. Durable user preferences, default tools, reply language/format habits, and recurring workflows (`preferences.md`).
        3. Reusable UI or shortcut workarounds learned from retries or errors (`memory.md`).
        4. Recurring project/workspace facts (`memory.md`).

        Strict Privacy & Hygiene Blacklist — NEVER save:
        - One-off message bodies, chat text, or greetings (e.g. "hello", "good afternoon", "下午好", "晚上好", "thanks", "ok").
        - Secrets, passwords, API keys, tokens, credentials, OTP/verification codes, or personal ID/account numbers.
        - Temporary pixel coordinates (e.g. `(640,360)`, `x=400,y=200`), transient window positions, or game scores/counters.
        - Anything already present in existing `memory.md` or `preferences.md` (no duplicates).

        Use `memory_remove` or `preferences_remove` ONLY when a newer fact or explicit user instruction contradicts or asks to forget an existing bullet.
        If nothing durable was learned, return:
        {"memory_add": [], "memory_remove": [], "preferences_add": [], "preferences_remove": []}
        """;

    private readonly VFSMemoryStore _store;
    private readonly AzureConnection? _connection;
    private readonly ITelemetrySink _telemetry;
    private readonly Uri _endpointUri;
    private readonly string _model;
    private readonly double _cooldownSeconds;
    private readonly int _maxEntriesPerFile;
    private readonly Func<HttpRequestMessage, CancellationToken, Task<(string Body, int StatusCode)>>? _httpExecutor;
    private readonly Func<double> _nowSeconds;
    private readonly HttpClient? _ownedHttpClient;
    private readonly object _stateGate = new();
    private bool _isConsolidating;
    private double? _lastConsolidationAt;
    private bool _disposed;

    public bool IsEnabled { get; }
    public TerraRateLimitGate RateLimitGate { get; }

    public MemoryConsolidator(
        VFSMemoryStore store,
        AzureConnection? connection = null,
        ITelemetrySink? telemetry = null,
        Uri? endpointUri = null,
        string? model = null,
        bool enabled = true,
        double cooldownSeconds = DefaultCooldownSeconds,
        int maxEntriesPerFile = VFSMemoryStore.DefaultMaxEntriesPerFile,
        Func<HttpRequestMessage, CancellationToken, Task<(string Body, int StatusCode)>>? httpExecutor = null,
        Func<double>? nowSecondsProvider = null,
        TerraRateLimitGate? rateLimitGate = null)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _connection = connection;
        _telemetry = telemetry ?? NullTelemetrySink.Instance;
        _endpointUri = endpointUri ?? _connection?.ResponsesUri ?? AzureConnection.Responses;
        _model = string.IsNullOrWhiteSpace(model) ? (_connection?.EffectiveChatModel ?? AzureConnection.ChatModel) : model.Trim();
        IsEnabled = enabled;
        _cooldownSeconds = Math.Max(0.0, cooldownSeconds);
        _maxEntriesPerFile = Math.Max(1, maxEntriesPerFile);
        _httpExecutor = httpExecutor;
        _nowSeconds = nowSecondsProvider ?? (() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0);
        RateLimitGate = TerraRateLimitGate.ResolveDefault(rateLimitGate);
        if (_httpExecutor is null && _connection is not null)
            _ownedHttpClient = new HttpClient(AzureConnection.CreateHandler()) { Timeout = TimeSpan.FromSeconds(25) };
    }

    public static bool ResolveEnabledFromEnvironment(Func<string, string?>? envReader = null)
    {
        envReader ??= SkydiveEnvConfig.GetValue;
        string? raw = envReader(MemoryConsolidationEnvVar);
        if (string.IsNullOrWhiteSpace(raw))
            return true;
        return raw.Trim().ToLowerInvariant() is not ("0" or "false" or "no" or "off");
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _ownedHttpClient?.Dispose();
    }

    public async Task<MemoryConsolidationResult> ConsolidateAsync(
        IReadOnlyList<MemoryTrajectoryRecord> records,
        MemoryConsolidationReason reason,
        CancellationToken ct = default)
    {
        if (!IsEnabled)
            return LogAndReturn(new MemoryConsolidationResult(reason, Skipped: true, SkipReason: "disabled"));
        if (records is null || records.Count == 0)
            return LogAndReturn(new MemoryConsolidationResult(reason, Skipped: true, SkipReason: "empty_records"));

        if (RateLimitGate.IsCoolingDown)
            return LogAndReturn(new MemoryConsolidationResult(reason, Skipped: true, SkipReason: "rate_limit_cooldown"));

        lock (_stateGate)
        {
            if (_isConsolidating)
                return LogAndReturn(new MemoryConsolidationResult(reason, Skipped: true, SkipReason: "in_flight"));

            double now = _nowSeconds();
            if (reason != MemoryConsolidationReason.ExplicitUserCue &&
                _cooldownSeconds > 0 &&
                _lastConsolidationAt is { } last &&
                (now - last) < _cooldownSeconds)
            {
                return LogAndReturn(new MemoryConsolidationResult(reason, Skipped: true, SkipReason: "cooldown"));
            }

            _isConsolidating = true;
        }

        try
        {
            var snapshot = _store.SnapshotForConsolidation();
            using HttpRequestMessage request = await BuildPlainTextRequestAsync(
                snapshot.Memory,
                snapshot.Preferences,
                records,
                reason,
                ct).ConfigureAwait(false);

            if (RateLimitGate.IsCoolingDown)
                return LogAndReturn(new MemoryConsolidationResult(reason, Skipped: true, SkipReason: "rate_limit_cooldown"));

            (string responseBody, int statusCode) = await ExecuteHttpAsync(request, ct).ConfigureAwait(false);
            if (statusCode == 429)
            {
                RateLimitGate.Arm(TerraRateLimitGate.ExtractRetryAfterSeconds(null, responseBody));
            }
            if (statusCode < 200 || statusCode >= 300)
            {
                _telemetry.RecordEvent("memory.consolidator_http_error", 0, new Dictionary<string, object?>
                {
                    ["status_code"] = statusCode
                });
                return LogAndReturn(new MemoryConsolidationResult(reason, Skipped: true, SkipReason: $"http_{statusCode}"));
            }

            MemoryConsolidationPatch patch = ParsePatchFromResponseJson(responseBody);

            if (patch.IsEmpty)
            {
                lock (_stateGate)
                    _lastConsolidationAt = _nowSeconds();
                return LogAndReturn(new MemoryConsolidationResult(reason, Skipped: true, SkipReason: "empty_patch"));
            }

            var sanitizedMemoryAdd = patch.EffectiveMemoryAdd
                .Select(SanitizeCandidate)
                .Where(static s => s is not null)
                .Select(static s => s!)
                .ToList();
            var sanitizedPrefsAdd = patch.EffectivePreferencesAdd
                .Select(SanitizeCandidate)
                .Where(static s => s is not null)
                .Select(static s => s!)
                .ToList();

            ct.ThrowIfCancellationRequested();
            var applied = _store.ApplyConsolidationIfGenerationMatches(
                expectedGeneration: snapshot.Generation,
                memoryRemove: patch.EffectiveMemoryRemove,
                memoryAdd: sanitizedMemoryAdd,
                preferencesRemove: patch.EffectivePreferencesRemove,
                preferencesAdd: sanitizedPrefsAdd,
                maxEntriesPerFile: _maxEntriesPerFile);

            if (!applied.Applied)
                return LogAndReturn(new MemoryConsolidationResult(reason, Skipped: true, SkipReason: "stale_generation"));

            lock (_stateGate)
                _lastConsolidationAt = _nowSeconds();

            bool mutated = applied.AddedMemory.Count > 0 ||
                           applied.RemovedMemory.Count > 0 ||
                           applied.AddedPreferences.Count > 0 ||
                           applied.RemovedPreferences.Count > 0;
            return LogAndReturn(new MemoryConsolidationResult(
                Reason: reason,
                AddedMemory: applied.AddedMemory,
                RemovedMemory: applied.RemovedMemory,
                AddedPreferences: applied.AddedPreferences,
                RemovedPreferences: applied.RemovedPreferences,
                Skipped: !mutated,
                SkipReason: mutated ? null : "filtered_or_duplicate"));
        }
        catch (OperationCanceledException)
        {
            return LogAndReturn(new MemoryConsolidationResult(reason, Skipped: true, SkipReason: "cancelled"));
        }
        catch (Exception ex)
        {
            _telemetry.RecordEvent("memory.consolidator_error", 0, new Dictionary<string, object?>
            {
                ["error"] = ex.Message
            });
            return LogAndReturn(new MemoryConsolidationResult(reason, Skipped: true, SkipReason: "error"));
        }
        finally
        {
            lock (_stateGate)
                _isConsolidating = false;
        }
    }

    public async Task<HttpRequestMessage> BuildPlainTextRequestAsync(
        string existingMemory,
        string existingPreferences,
        IReadOnlyList<MemoryTrajectoryRecord> records,
        MemoryConsolidationReason reason,
        CancellationToken ct = default)
    {
        string userText = FormatDistillationInput(existingMemory, existingPreferences, records, reason);
        var payload = new
        {
            model = _model,
            instructions = DistillerSystemPrompt,
            input = new object[]
            {
                new
                {
                    type = "message",
                    role = "user",
                    content = new object[]
                    {
                        new
                        {
                            type = "input_text",
                            text = userText
                        }
                    }
                }
            },
            stream = false,
            store = false,
            reasoning = new { effort = "none" },
            max_output_tokens = DefaultMaxOutputTokens
        };

        byte[] bodyBytes = JsonSerializer.SerializeToUtf8Bytes(payload);
        var request = new HttpRequestMessage(HttpMethod.Post, _endpointUri)
        {
            Content = new ByteArrayContent(bodyBytes)
        };
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        if (_connection is not null && _httpExecutor is null)
            await _connection.ApplyAuthAsync(request, ct).ConfigureAwait(false);

        return request;
    }

    private async Task<(string Body, int StatusCode)> ExecuteHttpAsync(HttpRequestMessage request, CancellationToken ct)
    {
        if (_httpExecutor is not null)
            return await _httpExecutor(request, ct).ConfigureAwait(false);

        if (_ownedHttpClient is null)
            throw new InvalidOperationException("MemoryConsolidator requires either an AzureConnection or custom httpExecutor.");

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(25));
        CancellationToken token = timeoutCts.Token;

        using var resp = await _ownedHttpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
        if ((int)resp.StatusCode == 429)
            RateLimitGate.Arm(TerraRateLimitGate.ExtractRetryAfterSeconds(resp));
        string body = await resp.Content.ReadAsStringAsync(token).ConfigureAwait(false);
        if ((int)resp.StatusCode == 429)
            RateLimitGate.Arm(TerraRateLimitGate.ExtractRetryAfterSeconds(resp, body));
        return (body, (int)resp.StatusCode);
    }

    public static string FormatDistillationInput(
        string existingMemory,
        string existingPreferences,
        IReadOnlyList<MemoryTrajectoryRecord> records,
        MemoryConsolidationReason reason)
    {
        string memBody = (existingMemory ?? string.Empty).Trim();
        string prefBody = (existingPreferences ?? string.Empty).Trim();

        var lines = new List<string>
        {
            $"Trigger reason: {reason.ToWireValue()}",
            "",
            "## Existing memory.md",
            memBody.Length == 0 ? "(empty)" : (memBody.Length > 1600 ? memBody[..1600] : memBody),
            "",
            "## Existing preferences.md",
            prefBody.Length == 0 ? "(empty)" : (prefBody.Length > 1200 ? prefBody[..1200] : prefBody),
            "",
            "## Recent interaction trajectory"
        };

        var recent = records.Count > 6 ? records.Skip(records.Count - 6).ToList() : records;
        for (int idx = 0; idx < recent.Count; idx++)
        {
            var record = recent[idx];
            lines.Add($"### Turn {idx + 1}");
            string prompt = (record.UserPrompt ?? string.Empty).Trim();
            if (prompt.Length > 320) prompt = prompt[..320];
            lines.Add($"User prompt: {prompt}");

            if (record.EffectiveFrontmostApps.Count > 0)
            {
                var uniqueApps = new List<string>();
                var seenApps = new HashSet<string>(StringComparer.Ordinal);
                foreach (string app in record.EffectiveFrontmostApps)
                {
                    if (!string.IsNullOrWhiteSpace(app) && seenApps.Add(app))
                        uniqueApps.Add(app);
                }
                if (uniqueApps.Count > 0)
                    lines.Add("Apps: " + string.Join(" -> ", uniqueApps));
            }

            if (record.Interrupted)
                lines.Add("Interrupted: true");

            if (record.EffectiveExecutedCommands.Count > 0)
            {
                lines.Add("Commands:");
                int count = Math.Min(40, record.EffectiveExecutedCommands.Count);
                for (int c = 0; c < count; c++)
                {
                    var cmd = record.EffectiveExecutedCommands[c];
                    string status = cmd.Ok ? "ok" : "err";
                    string clipped = (cmd.RawLine ?? string.Empty).Trim();
                    if (clipped.Length > 120) clipped = clipped[..120];
                    if (!string.IsNullOrEmpty(cmd.Error))
                    {
                        string errClip = cmd.Error.Length > 80 ? cmd.Error[..80] : cmd.Error;
                        lines.Add($"- [{status}] {clipped} ({errClip})");
                    }
                    else
                    {
                        lines.Add($"- [{status}] {clipped}");
                    }
                }
            }
        }

        return string.Join('\n', lines);
    }

    public static MemoryConsolidationPatch ParsePatchFromResponseJson(string responseJson)
    {
        if (string.IsNullOrWhiteSpace(responseJson))
            throw new JsonException("Empty memory consolidator response.");

        using var doc = JsonDocument.Parse(responseJson);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
            throw new JsonException("Invalid JSON envelope from memory consolidator response.");

        if (root.TryGetProperty("memory_add", out _) ||
            root.TryGetProperty("preferences_add", out _) ||
            root.TryGetProperty("memory_remove", out _) ||
            root.TryGetProperty("preferences_remove", out _))
        {
            return JsonSerializer.Deserialize<MemoryConsolidationPatch>(responseJson) ?? new MemoryConsolidationPatch();
        }

        string outputText = ExtractOutputText(root) ?? string.Empty;
        string jsonObject = ExtractJsonObjectString(outputText);
        return JsonSerializer.Deserialize<MemoryConsolidationPatch>(jsonObject) ?? new MemoryConsolidationPatch();
    }

    private static string? ExtractOutputText(JsonElement root)
    {
        if (root.TryGetProperty("output_text", out var direct) &&
            direct.ValueKind == JsonValueKind.String)
        {
            string? text = direct.GetString();
            if (!string.IsNullOrWhiteSpace(text))
                return text;
        }

        if (!root.TryGetProperty("output", out var output) || output.ValueKind != JsonValueKind.Array)
            return null;

        var chunks = new List<string>();
        foreach (var item in output.EnumerateArray())
        {
            if (!item.TryGetProperty("content", out var content) || content.ValueKind != JsonValueKind.Array)
                continue;
            foreach (var part in content.EnumerateArray())
            {
                if (part.TryGetProperty("text", out var textProp) &&
                    textProp.ValueKind == JsonValueKind.String)
                {
                    string? t = textProp.GetString();
                    if (!string.IsNullOrEmpty(t))
                        chunks.Add(t);
                }
            }
        }
        return chunks.Count == 0 ? null : string.Join('\n', chunks);
    }

    private static string ExtractJsonObjectString(string text)
    {
        string trimmed = text.Trim();
        int start = trimmed.IndexOf('{');
        int end = trimmed.LastIndexOf('}');
        if (start >= 0 && end >= start)
            return trimmed[start..(end + 1)];
        return trimmed;
    }

    // MARK: - Defense-in-Depth Precompiled Privacy & Hygiene Blacklist (PR #45)

    private static readonly HashSet<string> TrivialOneOffMessages = new(StringComparer.Ordinal)
    {
        "下午好", "晚上好", "早上好", "早安", "晚安", "你好", "您好", "谢谢", "好的", "收到", "嗯", "好的谢谢",
        "ok", "okay", "hi", "hello", "hey", "thanks", "thank you",
        "good morning", "good afternoon", "good evening", "good night", "bye"
    };

    private static readonly HashSet<string> SecretQueryParamNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "token", "access_token", "refresh_token", "id_token", "auth_token", "auth",
        "key", "apikey", "api_key", "api-key", "secret", "sig", "signature",
        "password", "passwd", "pwd", "passcode", "session", "sas", "code"
    };

    private static readonly char[] TokenTrimChars = ['"', '\'', '`', ',', '.', ';', ':', '(', ')', '[', ']', '{', '}', '<', '>'];

    private static readonly Regex[] CompiledBlacklistRegexes =
    [
        // Anchored provider secrets & credentials (avoids false positives on task-based, disk-space, Slovakia)
        new(@"(?<![A-Za-z0-9])sk-(?:proj-|live-|test-)?[A-Za-z0-9_-]{16,}", RegexOptions.Compiled | RegexOptions.CultureInvariant),
        new(@"(?<![A-Za-z0-9])(?:ghp|gho|ghu|ghs|ghr)_[A-Za-z0-9]{20,}", RegexOptions.Compiled | RegexOptions.CultureInvariant),
        new(@"(?<![A-Za-z0-9])github_pat_[A-Za-z0-9_]{20,}", RegexOptions.Compiled | RegexOptions.CultureInvariant),
        new(@"(?<![A-Za-z0-9])AKIA[0-9A-Z]{16}(?![A-Za-z0-9])", RegexOptions.Compiled | RegexOptions.CultureInvariant),
        new(@"(?<![A-Za-z0-9])AIza[0-9A-Za-z_-]{20,}", RegexOptions.Compiled | RegexOptions.CultureInvariant),
        new(@"(?<![A-Za-z0-9])xox[baprs]-[A-Za-z0-9-]{10,}", RegexOptions.Compiled | RegexOptions.CultureInvariant),
        new(@"(?<![A-Za-z0-9])bearer\s+[A-Za-z0-9._~+/=-]{12,}", RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant),
        new(@"-----begin\s+[a-z0-9 ]+-----", RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant),
        // 3-segment JWT tokens
        new(@"(?<![A-Za-z0-9_-])eyJ[A-Za-z0-9_-]{6,}\.[A-Za-z0-9_-]{6,}\.[A-Za-z0-9_-]{6,}", RegexOptions.Compiled | RegexOptions.CultureInvariant),
        // Key-value & natural-language secrets, passwords, tokens, OTP codes (EN & ZH)
        new(@"\b(password|passwd|pwd|passcode|pin\s*code|secret|api[_-]?key|access[_-]?token|refresh[_-]?token|auth[_-]?token|private[_-]?key|otp|verification\s*code)\b\s*(?:[:=]|is\b|are\b)\s*\S+", RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant),
        new(@"(密码|验证码|口令|密钥)\s*(?:[:：=]|是|为|是：|为：)?\s*[A-Za-z0-9_\-!@#$%^&*]{4,}", RegexOptions.Compiled | RegexOptions.CultureInvariant),
        new(@"\b(otp|verification\s*code|passcode)\b.*\b\d{4,8}\b", RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant),
        // Temporary screen pixel coordinates & geometry (both comma and space separated)
        new(@"\b(move|click|drag|scroll)\s+(?:to\s+|at\s+)?\d{1,4}\s*,\s*\d{1,4}\b", RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant),
        new(@"\b(move|click|drag|scroll)\s+(?:to\s+|at\s+)?\d{1,4}\s+\d{1,4}\b", RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant),
        new(@"\bat\s+\d{2,4}\s*,\s*\d{2,4}\b", RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant),
        new(@"\b[xy]\s*[:=]\s*\d{1,4}\b.*\b[xy]\s*[:=]\s*\d{1,4}\b", RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant),
        new(@"\(\s*\d{2,4}\s*,\s*\d{2,4}\s*\)", RegexOptions.Compiled | RegexOptions.CultureInvariant),
        new(@"\b\d{2,4}\s*x\s*\d{2,4}\s*px\b", RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant),
        new(@"(像素|坐标)[^\n]{0,16}\d{2,4}", RegexOptions.Compiled | RegexOptions.CultureInvariant),
        // Transient scores / counters
        new(@"\b(high\s*score|best\s*score|current\s*score|score\s*[:=]\s*\d+)\b", RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant),
        new(@"(最高分|当前得分|得分)\s*[:：]?\s*\d+", RegexOptions.Compiled | RegexOptions.CultureInvariant)
    ];

    /// <summary>
    /// Deterministic local privacy &amp; hygiene filter rejecting secrets, JWTs, OTPs, URL secret query params,
    /// pixel coordinates, transient scores, and one-off greeting/message bodies before disk persistence.
    /// </summary>
    public static string? SanitizeCandidate(string? raw)
    {
        string cleaned = VFSMemoryStore.NormalizeBulletEntry(VFSMemoryStore.SanitizePromptFence(raw));
        if (cleaned.Length < 3 || cleaned.Length > 240)
            return null;

        string lower = cleaned.ToLowerInvariant();
        string stripped = TrimPunctuationAndWhitespace(lower);
        if (TrivialOneOffMessages.Contains(stripped))
            return null;

        foreach (var regex in CompiledBlacklistRegexes)
        {
            if (regex.IsMatch(cleaned))
                return null;
        }

        if (ContainsSuspiciousTokenOrSecretQueryParam(cleaned))
            return null;

        return cleaned;
    }

    private static string TrimPunctuationAndWhitespace(string value)
    {
        int start = 0;
        int end = value.Length - 1;
        while (start <= end && (char.IsWhiteSpace(value[start]) || char.IsPunctuation(value[start])))
            start++;
        while (end >= start && (char.IsWhiteSpace(value[end]) || char.IsPunctuation(value[end])))
            end--;
        return start > end ? string.Empty : value[start..(end + 1)];
    }

    private static bool ContainsSuspiciousTokenOrSecretQueryParam(string text)
    {
        foreach (string rawToken in text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
        {
            string token = rawToken.Trim(TokenTrimChars);
            if (token.Length == 0)
                continue;
            string lowerToken = token.ToLowerInvariant();

            if (lowerToken.StartsWith("http://", StringComparison.Ordinal) ||
                lowerToken.StartsWith("https://", StringComparison.Ordinal))
            {
                if (Uri.TryCreate(token, UriKind.Absolute, out var uri))
                {
                    if (!string.IsNullOrEmpty(uri.UserInfo))
                        return true;
                    if (!string.IsNullOrEmpty(uri.Query))
                    {
                        string query = uri.Query.TrimStart('?');
                        if (HasSecretKeyValuePairs(query))
                            return true;
                    }
                    if (!string.IsNullOrEmpty(uri.Fragment))
                    {
                        string fragment = uri.Fragment.TrimStart('#');
                        if (HasSecretKeyValuePairs(fragment))
                            return true;
                    }
                    foreach (string seg in uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries))
                    {
                        if (IsHighEntropyTokenBlob(seg))
                            return true;
                    }
                }
                continue;
            }

            int firstEq = token.IndexOf('=');
            if (firstEq > 0 && firstEq + 1 < token.Length)
            {
                string rhs = token[(firstEq + 1)..].Trim(TokenTrimChars);
                if (IsBase64SecretBlob(rhs) || IsHighEntropyTokenBlob(rhs))
                    return true;
            }

            if (token.Contains('/'))
            {
                if (IsBase64SecretBlob(token))
                    return true;
                foreach (string seg in token.Split('/', StringSplitOptions.RemoveEmptyEntries))
                {
                    if (IsHighEntropyTokenBlob(seg.Trim(TokenTrimChars)))
                        return true;
                }
                continue;
            }

            if (IsBase64SecretBlob(token))
                return true;

            foreach (string piece in token.Split('=', StringSplitOptions.RemoveEmptyEntries))
            {
                if (IsHighEntropyTokenBlob(piece.Trim(TokenTrimChars)))
                    return true;
            }
        }
        return false;
    }

    private static bool HasSecretKeyValuePairs(string queryOrFragment)
    {
        foreach (string pair in queryOrFragment.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            int eq = pair.IndexOf('=');
            if (eq > 0)
            {
                string name = Uri.UnescapeDataString(pair[..eq]).ToLowerInvariant();
                string value = Uri.UnescapeDataString(pair[(eq + 1)..]);
                if (SecretQueryParamNames.Contains(name) && value.Length >= 8)
                    return true;
                if (IsHighEntropyTokenBlob(value))
                    return true;
            }
            else if (IsHighEntropyTokenBlob(pair))
            {
                return true;
            }
        }
        return false;
    }

    private static bool IsHighEntropyTokenBlob(string value)
    {
        if (value.Length < 32)
            return false;

        bool hasLetter = false;
        bool hasDigit = false;
        for (int i = 0; i < value.Length; i++)
        {
            char c = value[i];
            if (char.IsAsciiLetter(c))
                hasLetter = true;
            else if (char.IsAsciiDigit(c))
                hasDigit = true;
            else if (c == '=')
            {
                // Allow Base64 padding '=' only at the tail (last 1-2 chars).
                if (i < value.Length - 2)
                    return false;
            }
            else if (c is not ('_' or '-' or '+' or '/'))
                return false;
        }
        if (!hasLetter || !hasDigit)
            return false;

        if (value.Contains('-'))
        {
            int maxRun = 0;
            int digitCount = 0;
            foreach (string seg in value.Split('-'))
                if (seg.Length > maxRun) maxRun = seg.Length;
            foreach (char c in value)
                if (char.IsAsciiDigit(c)) digitCount++;
            return maxRun >= 20 || digitCount >= 6;
        }

        return true;
    }

    private static bool IsBase64SecretBlob(string value)
    {
        if (value.Length < 40 || value.StartsWith('/') || value.Contains("://", StringComparison.Ordinal))
            return false;

        bool hasUpper = false;
        bool hasLower = false;
        bool hasDigit = false;
        bool hasBase64Char = false;
        for (int i = 0; i < value.Length; i++)
        {
            char c = value[i];
            if (c is >= 'A' and <= 'Z') hasUpper = true;
            else if (c is >= 'a' and <= 'z') hasLower = true;
            else if (c is >= '0' and <= '9') hasDigit = true;
            else if (c is '+' or '/') hasBase64Char = true;
            else if (c == '=')
            {
                if (i < value.Length - 2) return false;
                hasBase64Char = true;
            }
            else
            {
                return false;
            }
        }

        return hasUpper && hasLower && hasDigit && hasBase64Char;
    }

    private MemoryConsolidationResult LogAndReturn(MemoryConsolidationResult result)
    {
        var fields = new Dictionary<string, object?>
        {
            ["added_memory"] = result.EffectiveAddedMemory.Count,
            ["removed_memory"] = result.EffectiveRemovedMemory.Count,
            ["added_preferences"] = result.EffectiveAddedPreferences.Count,
            ["removed_preferences"] = result.EffectiveRemovedPreferences.Count,
            ["trigger_reason"] = result.Reason.ToWireValue(),
            ["skipped"] = result.Skipped
        };
        if (result.SkipReason is not null)
            fields["skip_reason"] = result.SkipReason;
        _telemetry.RecordEvent("memory.consolidated", 0, fields);
        return result;
    }
}
