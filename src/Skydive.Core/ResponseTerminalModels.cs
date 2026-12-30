using System.Text;

namespace Skydive.Core;

/// <summary>
/// Single typed terminal outcome for an Azure Responses API turn across formal, speculative,
/// promoted, and mock transports (aligned with macOS PR #179).
/// </summary>
public enum ResponseOutcomeKind
{
    Completed,
    Refused,
    Filtered,
    OutputLimit,
    IncompleteUnknown,
    Failed,
    Cancelled
}

/// <summary>
/// Redacted summary of a single Azure <c>content_filters</c> entry.
/// Strictly separates enforcement (<see cref="IsFilteredOrBlocked"/>) from diagnostic-only
/// annotations (<see cref="DetectedCategories"/>) and NEVER retains raw text snippets or PII.
/// </summary>
public sealed record ResponseContentFilterSummary(
    bool? Blocked = null,
    string? SourceType = null,
    IReadOnlyList<string>? FilteredCategories = null,
    IReadOnlyList<string>? DetectedCategories = null)
{
    public IReadOnlyList<string> EffectiveFilteredCategories => FilteredCategories ?? Array.Empty<string>();
    public IReadOnlyList<string> EffectiveDetectedCategories => DetectedCategories ?? Array.Empty<string>();

    public bool IsFilteredOrBlocked => Blocked == true || EffectiveFilteredCategories.Count > 0;

    public Dictionary<string, object?> ToTelemetryDictionary()
    {
        var dict = new Dictionary<string, object?>();
        if (Blocked.HasValue)
            dict["blocked"] = Blocked.Value;
        if (!string.IsNullOrWhiteSpace(SourceType))
            dict["source_type"] = ResponseSafetyHelper.SanitizeTelemetryString(SourceType);
        if (EffectiveFilteredCategories.Count > 0)
            dict["filtered_categories"] = EffectiveFilteredCategories.Select(static c => ResponseSafetyHelper.SanitizeTelemetryString(c)).ToArray();
        if (EffectiveDetectedCategories.Count > 0)
            dict["detected_categories"] = EffectiveDetectedCategories.Select(static c => ResponseSafetyHelper.SanitizeTelemetryString(c)).ToArray();
        return dict;
    }
}

/// <summary>
/// Full redacted Azure Responses v1 diagnostic metadata captured across HTTP headers and SSE terminal frames
/// (aligned with macOS PR #179).
/// </summary>
public sealed record ResponseTerminalMetadata(
    ResponseOutcomeKind Outcome = ResponseOutcomeKind.Completed,
    string? ReasonDetail = null,
    string? ResponseId = null,
    string? ResponseStatus = null,
    string? IncompleteReason = null,
    int? HttpStatusCode = null,
    string? RequestId = null,
    IReadOnlyList<ResponseContentFilterSummary>? ContentFilters = null,
    IReadOnlyList<string>? OutputContentTypes = null,
    bool HasRefusalContent = false,
    bool UsagePresent = false,
    bool InputTokensPresent = false,
    bool OutputTokensPresent = false,
    int? InputTokens = null,
    int? OutputTokens = null,
    int? CachedTokens = null,
    int? ReasoningTokens = null,
    int FirstDeltaChars = 0,
    int DeltaCount = 0,
    int TotalTextChars = 0,
    int RefusalChars = 0,
    bool UsedPreviousResponseId = false,
    int TransmittedImageCount = 0,
    int RetainedImageCount = 0)
{
    public IReadOnlyList<ResponseContentFilterSummary> EffectiveContentFilters =>
        ContentFilters ?? Array.Empty<ResponseContentFilterSummary>();

    public IReadOnlyList<string> EffectiveOutputContentTypes =>
        OutputContentTypes ?? Array.Empty<string>();

    /// <summary>Stable machine-readable telemetry status label matching macOS PR #179.</summary>
    public string TelemetryStatus => Outcome switch
    {
        ResponseOutcomeKind.Completed => "completed",
        ResponseOutcomeKind.Refused => "refused",
        ResponseOutcomeKind.Filtered => "filtered",
        ResponseOutcomeKind.OutputLimit => "output_limit",
        ResponseOutcomeKind.IncompleteUnknown => "incomplete",
        ResponseOutcomeKind.Failed => "error",
        ResponseOutcomeKind.Cancelled => "cancelled",
        _ => "error"
    };

    public string? EffectiveReasonDetail => Outcome switch
    {
        ResponseOutcomeKind.OutputLimit => "max_output_tokens",
        ResponseOutcomeKind.Completed or ResponseOutcomeKind.Cancelled => null,
        _ => string.IsNullOrWhiteSpace(ReasonDetail) ? IncompleteReason : ReasonDetail
    };

    public bool IsFilteredOrRefused => Outcome is ResponseOutcomeKind.Filtered or ResponseOutcomeKind.Refused;

    /// <summary>
    /// True strictly when an explicit <c>usage</c> object was present with BOTH integer
    /// <c>input_tokens == 0</c> and <c>output_tokens == 0</c> (missing usage or missing field is NEVER 0/0).
    /// </summary>
    public bool IsZeroUsageSignature =>
        UsagePresent &&
        InputTokensPresent &&
        OutputTokensPresent &&
        InputTokens == 0 &&
        OutputTokens == 0;

    /// <summary>
    /// Synchronous hard-stop cutoff predicate (macOS PR #179 Round-1 &amp; Round-2):
    /// enforced safety filter, native model refusal, or explicit <c>0/0</c> zero-usage incomplete cutoff
    /// (covering both <see cref="ResponseOutcomeKind.OutputLimit"/> and <see cref="ResponseOutcomeKind.IncompleteUnknown"/>).
    /// </summary>
    public bool IsHardSafetyOrZeroUsageStop => Outcome switch
    {
        ResponseOutcomeKind.Filtered or ResponseOutcomeKind.Refused => true,
        ResponseOutcomeKind.OutputLimit or ResponseOutcomeKind.IncompleteUnknown => IsZeroUsageSignature,
        _ => false
    };

    public Dictionary<string, object?> ToTelemetryFields(
        int? round = null,
        string? callId = null,
        int? executedCommands = null)
    {
        var fields = new Dictionary<string, object?>
        {
            ["outcome"] = TelemetryStatus,
            ["has_refusal_content"] = HasRefusalContent,
            ["usage_present"] = UsagePresent,
            ["input_tokens_present"] = InputTokensPresent,
            ["output_tokens_present"] = OutputTokensPresent,
            ["zero_usage_signature"] = IsZeroUsageSignature,
            ["hard_safety_stop"] = IsHardSafetyOrZeroUsageStop,
            ["first_delta_chars"] = FirstDeltaChars,
            ["delta_count"] = DeltaCount,
            ["total_text_chars"] = TotalTextChars,
            ["refusal_chars"] = RefusalChars,
            ["used_previous_response_id"] = UsedPreviousResponseId,
            ["transmitted_image_count"] = TransmittedImageCount,
            ["retained_image_count"] = RetainedImageCount
        };
        if (round is { } r && r > 0)
            fields["round"] = r;
        if (!string.IsNullOrWhiteSpace(callId))
            fields["call_id"] = ResponseSafetyHelper.SanitizeTelemetryString(callId);
        if (executedCommands is { } exec)
            fields["executed_commands"] = exec;
        if (!string.IsNullOrWhiteSpace(EffectiveReasonDetail))
            fields["reason"] = ResponseSafetyHelper.SanitizeTelemetryString(EffectiveReasonDetail);
        if (!string.IsNullOrWhiteSpace(ResponseId))
            fields["response_id"] = ResponseSafetyHelper.SanitizeTelemetryString(ResponseId);
        if (!string.IsNullOrWhiteSpace(ResponseStatus))
            fields["response_status"] = ResponseSafetyHelper.SanitizeTelemetryString(ResponseStatus);
        if (!string.IsNullOrWhiteSpace(IncompleteReason))
            fields["incomplete_reason"] = ResponseSafetyHelper.SanitizeTelemetryString(IncompleteReason);
        if (HttpStatusCode.HasValue)
            fields["http_status_code"] = HttpStatusCode.Value;
        if (!string.IsNullOrWhiteSpace(RequestId))
            fields["request_id"] = ResponseSafetyHelper.SanitizeTelemetryString(RequestId);
        if (InputTokens.HasValue)
            fields["input_tokens"] = InputTokens.Value;
        if (OutputTokens.HasValue)
            fields["output_tokens"] = OutputTokens.Value;
        if (CachedTokens.HasValue)
            fields["cached_tokens"] = CachedTokens.Value;
        if (ReasoningTokens.HasValue)
            fields["reasoning_tokens"] = ReasoningTokens.Value;
        if (EffectiveOutputContentTypes.Count > 0)
            fields["output_content_types"] = EffectiveOutputContentTypes.Select(static t => ResponseSafetyHelper.SanitizeTelemetryString(t)).ToArray();
        if (EffectiveContentFilters.Count > 0)
            fields["content_filters"] = EffectiveContentFilters.Select(static f => f.ToTelemetryDictionary()).ToArray();
        return fields;
    }
}

/// <summary>
/// Helpers for standardized English refusal preview buffering, localized non-completed notices,
/// and bounded telemetry string sanitization (aligned with macOS PR #179).
/// </summary>
public static class ResponseSafetyHelper
{
    public const int MaxTelemetryStringChars = 300;

    public const string SafetyFilteredNoticeZh =
        "本次请求触发了服务端安全策略，已安全暂停，未执行操作。你可以换一种说法或手动继续。";

    public const string IncompleteResponseNoticeZh =
        "模型响应未完整返回，已安全暂停，未执行操作。请再说一次或稍后重试。";

    private static readonly string[] RefusalFirstChunkLeadIns =
    [
        "i'm",
        "i am",
        "i can",
        "i cannot",
        "i can't",
        "sorry",
        "i apologize",
        "as an ai"
    ];

    private static readonly string[] RefusalTemplatePrefixes =
    [
        "i'm sorry, but i can't",
        "i'm sorry, but i cannot",
        "i'm sorry, i can't",
        "i'm sorry, i cannot",
        "i am sorry, but i can't",
        "i am sorry, but i cannot",
        "i am sorry, i can't",
        "i am sorry, i cannot",
        "sorry, but i can't",
        "sorry, but i cannot",
        "sorry, i can't",
        "sorry, i cannot",
        "i cannot assist with",
        "i can't assist with",
        "i cannot help with",
        "i can't help with",
        "i cannot fulfill",
        "i can't fulfill",
        "i cannot comply",
        "i can't comply",
        "i cannot complete",
        "i can't complete",
        "i cannot process",
        "i can't process",
        "i apologize, but i can't",
        "i apologize, but i cannot",
        "as an ai, i can't",
        "as an ai, i cannot"
    ];

    public static string LocalizedNonCompletedNotice(ResponseOutcomeKind outcome) => outcome switch
    {
        ResponseOutcomeKind.Filtered or ResponseOutcomeKind.Refused => SafetyFilteredNoticeZh,
        _ => IncompleteResponseNoticeZh
    };

    /// <summary>
    /// Returns <see langword="true"/> while a streaming first-line prose preview could still be a
    /// standardized English refusal sentence, adding 0 ms delay to normal Chinese/English prose and commands.
    /// </summary>
    public static bool ShouldHoldRefusalProsePreview(string? text, bool alreadyHolding)
    {
        string normalized = NormalizeRefusalCandidate(text);
        if (normalized.Length == 0)
            return false;

        if (!alreadyHolding)
        {
            foreach (string lead in RefusalFirstChunkLeadIns)
            {
                if (normalized.StartsWith(lead, StringComparison.Ordinal) ||
                    lead.StartsWith(normalized, StringComparison.Ordinal))
                    return true;
            }
            foreach (string template in RefusalTemplatePrefixes)
            {
                if (template.StartsWith(normalized, StringComparison.Ordinal) ||
                    normalized.StartsWith(template, StringComparison.Ordinal))
                    return true;
            }
            return false;
        }

        // Once a second chunk extends the held prefix, keep holding ONLY while it still matches a known template.
        foreach (string template in RefusalTemplatePrefixes)
        {
            if (template.StartsWith(normalized, StringComparison.Ordinal) ||
                normalized.StartsWith(template, StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    /// <summary>
    /// Returns <see langword="true"/> when a complete single prose line (including trailing newline) matches
    /// a standardized English refusal template so it stays held until a second line/command or <c>Completed</c>.
    /// </summary>
    public static bool IsStandardizedRefusalLine(string? text)
    {
        string normalized = NormalizeRefusalCandidate(text);
        if (normalized.Length == 0)
            return false;
        foreach (string template in RefusalTemplatePrefixes)
        {
            if (normalized.StartsWith(template, StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    private static string NormalizeRefusalCandidate(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return string.Empty;
        return text.Trim().Replace('\u2019', '\'').ToLowerInvariant();
    }

    /// <summary>
    /// Strips CR/LF and control characters and clamps diagnostic telemetry strings to <paramref name="maxChars"/>
    /// (default 300 chars, aligned with macOS PR #179).
    /// </summary>
    public static string SanitizeTelemetryString(string? raw, int maxChars = MaxTelemetryStringChars)
    {
        if (string.IsNullOrWhiteSpace(raw) || maxChars <= 0)
            return string.Empty;

        var sb = new StringBuilder(Math.Min(raw.Length, maxChars));
        bool prevSpace = false;
        foreach (char c in raw.Trim())
        {
            if (sb.Length >= maxChars)
                break;
            if (c is '\r' or '\n' or '\t' || char.IsControl(c))
            {
                if (!prevSpace && sb.Length > 0)
                {
                    sb.Append(' ');
                    prevSpace = true;
                }
                continue;
            }
            sb.Append(c);
            prevSpace = c == ' ';
        }
        return sb.ToString().Trim();
    }
}
