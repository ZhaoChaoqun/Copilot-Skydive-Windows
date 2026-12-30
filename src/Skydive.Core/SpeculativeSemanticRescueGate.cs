using System.Text;
using System.Text.RegularExpressions;

namespace Skydive.Core;

/// <summary>
/// Semantic rescue category allowed by <see cref="SpeculativeSemanticRescueGate"/>.
/// Windows v1.72.0 strictly restricts post-Final semantic rescue to <see cref="Equivalent"/>
/// rewrites (never additive continuations) so an already-completed isolated speculative plan
/// can never drop a trailing clause.
/// </summary>
public enum SpeculativeSemanticRescueKind
{
    Equivalent
}

public readonly record struct SpeculativeSemanticRescueDecision(
    SpeculativeSemanticRescueKind? Kind,
    string Reason)
{
    public bool IsEligible => Kind.HasValue;
}

/// <summary>
/// Pure, zero-I/O, deterministic fail-closed pre-gate deciding whether a post-Final
/// <c>(partial, final)</c> mismatch is safe to submit to local Gemma semantic verification
/// (macOS PR #169 / #172 Windows-native alignment).
/// Never relaxes <see cref="PartialASRShadowEvaluator.StrictPromotionKey"/> or
/// <see cref="PartialASRShadowEvaluator.MatchesForSpeculativePromotion"/>.
/// </summary>
public static class SpeculativeSemanticRescueGate
{
    private static readonly Regex OverridePattern = new(
        @"改成|改为|改用|换成|换为|不对|不是|错了|不要|不用|(?:^|[\s，。；、,;]|先|然后)别(?!人|的)|\b(?:instead|rather|actually|no|not|never|don['’]?t|i meant|change to)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex ZhDictationIntroducerRegex = new(
        @"(?:发(?:一[条句个段封])?(?:消息|短信|微信|邮件|信)(?:给\S{1,6})?|回(?:复)?(?:一[条句个段])?(?:给\S{1,6})?|告诉(?:他|她|它|我|大家|\S{1,4})|跟(?:他|她|\S{1,4})|对(?:他|她|\S{1,4}))说|(?:消息|短信|邮件|回复)说|(?:发消息|发短信|回复|写)[：:]|(?:内容|正文|标题)(?:是|为)|(?:输入|打字|填入|填写|写上|写下|键入|粘贴)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex EnDictationIntroducerRegex = new(
        @"\b(?:type|enter|input|write|dictate|paste|saying|reply\s+with|reply\s+that|text\s+\w+\s+that)\b|\b(?:say|reply|message)\s*[:,\""]",
        RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex QuotedLiteralRegex = new(
        @"""[^""]*""|“[^”]*”|‘[^’]*’|「[^」]*」|『[^』]*』|`[^`]*`|(?<![A-Za-z0-9])'[^']*'",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex DigitTokenRegex = new(
        @"\d+(?:[.,:/]\d+)*",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex LeadingFillerRegex = new(
        @"^(?:(?:嗯+|呃+|额+|啊+|哦+|诶+|唉+|那个|就是说|就是)[，,、。…\s]+|(?:um+|uh+|erm+|hmm+|well)\b[,\s]+)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex InlineZhFillerRegex = new(
        @"[，,、\s]+(?:嗯+|呃+|额+|啊+|哦+|诶+)[，,、\s]+",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex InlineEnFillerRegex = new(
        @"(?:^|[,\s]+)(?:um+|uh+|erm+|hmm+)(?:[,\s]+|$)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex AsciiWordRegex = new(
        @"[A-Za-z]{2,}",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly HashSet<string> IgnoredAsciiStopWords = new(StringComparer.Ordinal)
    {
        "a", "an", "the", "to", "for", "please", "hey", "let", "um", "uh", "erm", "hmm", "well"
    };

    private static readonly string[] ClauseConnectors =
    [
        "然后", "并且", "顺便", "接着", "而且", "再帮我", " and then ", " then ", " and "
    ];

    /// <summary>
    /// Evaluates a single <c>(partial, final)</c> pair. Returns <see cref="SpeculativeSemanticRescueKind.Equivalent"/>
    /// ONLY when every safety guard passes AND stripping strictly benign fillers / polite lead-ins yields
    /// exact ordinal <see cref="PartialASRShadowEvaluator.StrictPromotionKey"/> equality.
    /// </summary>
    public static SpeculativeSemanticRescueDecision Evaluate(string? partial, string? final)
    {
        string trimmedPartial = (partial ?? string.Empty).Trim();
        string trimmedFinal = (final ?? string.Empty).Trim();
        if (trimmedPartial.Length == 0 || trimmedFinal.Length == 0)
            return new(null, "empty_input");

        if (PartialASRShadowEvaluator.MatchesForSpeculativePromotion(trimmedPartial, trimmedFinal))
            return new(null, "already_strict_match");

        if (ValidateSafetyInvariants(trimmedPartial, trimmedFinal) is { } safetyFailure)
            return new(null, safetyFailure);

        // 4. Strip strictly benign spoken fillers + case-preserving polite lead-ins (never strips "我的"/"我们的"/"请问").
        //    Require non-empty exact ORDINAL StrictPromotionKey equality (zero CJK/homophone guesswork).
        string cleanPartial = StripBenignFillersAndLeadIns(trimmedPartial);
        string cleanFinal = StripBenignFillersAndLeadIns(trimmedFinal);
        string cleanPartialKey = PartialASRShadowEvaluator.StrictPromotionKey(cleanPartial);
        string cleanFinalKey = PartialASRShadowEvaluator.StrictPromotionKey(cleanFinal);
        if (cleanPartialKey.Length == 0 || cleanFinalKey.Length == 0)
            return new(null, "empty_after_strip");

        if (!string.Equals(cleanPartialKey, cleanFinalKey, StringComparison.Ordinal))
            return new(null, "not_equivalent");

        return new(SpeculativeSemanticRescueKind.Equivalent, "filler_or_leadin_equivalent");
    }

    /// <summary>
    /// Evaluates a multi-segment Decision chain: the latest utterance segment must pass full
    /// <see cref="Evaluate"/> equivalence (including filler/lead-in stripping at the start of the
    /// latest utterance), AND the full joined chain must independently pass all cross-fragment
    /// safety invariants (zero cross-fragment dictation/quote/digit/symbol/entity/connector/override drift).
    /// </summary>
    public static SpeculativeSemanticRescueDecision EvaluateChain(
        string? latestPartial,
        string? latestFinal,
        string? fullEarly,
        string? fullFinal)
    {
        SpeculativeSemanticRescueDecision latestDecision = Evaluate(latestPartial, latestFinal);
        if (!latestDecision.IsEligible)
            return latestDecision;

        string trimmedFullEarly = (fullEarly ?? string.Empty).Trim();
        string trimmedFullFinal = (fullFinal ?? string.Empty).Trim();
        if (string.Equals(latestPartial?.Trim(), trimmedFullEarly, StringComparison.Ordinal) &&
            string.Equals(latestFinal?.Trim(), trimmedFullFinal, StringComparison.Ordinal))
        {
            return latestDecision;
        }

        if (trimmedFullEarly.Length == 0 || trimmedFullFinal.Length == 0)
            return new(null, "chain_empty_input");

        if (ValidateSafetyInvariants(trimmedFullEarly, trimmedFullFinal) is { } chainSafetyFailure)
            return new(null, $"chain_{chainSafetyFailure}");

        return latestDecision;
    }

    private static string? ValidateSafetyInvariants(string trimmedPartial, string trimmedFinal)
    {
        // 1. Zero brake / cancel / negation / redirect / self-correction override in either transcript.
        if (ActiveTurnBargeInGuard.IsExplicitCancelOrStopUtterance(trimmedPartial) ||
            ActiveTurnBargeInGuard.IsExplicitCancelOrStopUtterance(trimmedFinal) ||
            VoiceRouter.ClassifySteering(trimmedPartial) == SteeringFragment.Redirect ||
            VoiceRouter.ClassifySteering(trimmedFinal) == SteeringFragment.Redirect ||
            PartialASRShadowEvaluator.IsCorrectionTail(trimmedPartial) ||
            PartialASRShadowEvaluator.IsCorrectionTail(trimmedFinal))
        {
            return "brake_or_override";
        }

        if (OverridePattern.IsMatch(trimmedPartial) || OverridePattern.IsMatch(trimmedFinal))
            return "brake_or_override";

        // 2. Reject case-only and internal-punctuation structural diffs (exact parity with macOS #169/#172).
        PartialASRStrictDiffKind? strictDiff = PartialASRShadowEvaluator.ClassifyStrictDiff(trimmedPartial, trimmedFinal);
        if (strictDiff is PartialASRStrictDiffKind.CaseOnly)
            return "case_only";
        if (strictDiff is PartialASRStrictDiffKind.InternalPunctuation)
            return "internal_punctuation";

        // 3. Literal dictation payloads, quoted strings, digits, code/path symbols, ASCII entities,
        //    and clause connectors MUST match identically between partial and final.
        if (!string.Equals(ExtractDictationPayload(trimmedPartial), ExtractDictationPayload(trimmedFinal), StringComparison.Ordinal))
            return "dictation_mismatch";

        if (!SequenceEqualsOrdinal(ExtractQuotedLiterals(trimmedPartial), ExtractQuotedLiterals(trimmedFinal)))
            return "quoted_literal_mismatch";

        if (!SequenceEqualsOrdinal(ExtractDigitTokens(trimmedPartial), ExtractDigitTokens(trimmedFinal)))
            return "digit_mismatch";

        if (!string.Equals(ExtractPreservedCodeSymbols(trimmedPartial), ExtractPreservedCodeSymbols(trimmedFinal), StringComparison.Ordinal))
            return "symbol_mismatch";

        if (!SequenceEqualsOrdinal(ExtractAsciiEntityTokens(trimmedPartial), ExtractAsciiEntityTokens(trimmedFinal)))
            return "ascii_entity_mismatch";

        if (HasClauseConnectorDifference(trimmedPartial, trimmedFinal))
            return "clause_connector_mismatch";

        return null;
    }

    internal static string StripBenignFillersAndLeadIns(string text)
    {
        string current = text.Trim();
        while (current.Length > 0)
        {
            string before = current;
            current = StripBenignSpokenFillers(current);
            current = PartialASRShadowEvaluator.StripLeadingSpokenLeadIns(current);
            if (string.Equals(current, before, StringComparison.Ordinal))
                break;
        }
        return current.Trim();
    }

    internal static string StripBenignSpokenFillers(string text)
    {
        string current = text.Trim();
        while (current.Length > 0)
        {
            Match m = LeadingFillerRegex.Match(current);
            if (!m.Success || m.Index != 0 || m.Length <= 0)
                break;
            string next = current[m.Length..].Trim();
            if (string.Equals(next, current, StringComparison.Ordinal))
                break;
            current = next;
        }

        while (true)
        {
            string next = InlineZhFillerRegex.Replace(current, " ");
            if (string.Equals(next, current, StringComparison.Ordinal))
                break;
            current = next;
        }

        while (true)
        {
            string next = InlineEnFillerRegex.Replace(current, " ");
            if (string.Equals(next, current, StringComparison.Ordinal))
                break;
            current = next;
        }

        return current.Trim();
    }

    internal static string? ExtractDictationPayload(string text)
    {
        Match zh = ZhDictationIntroducerRegex.Match(text);
        Match en = EnDictationIntroducerRegex.Match(text);
        int matchEnd;
        if (zh.Success && en.Success)
            matchEnd = zh.Index <= en.Index ? zh.Index + zh.Length : en.Index + en.Length;
        else if (zh.Success)
            matchEnd = zh.Index + zh.Length;
        else if (en.Success)
            matchEnd = en.Index + en.Length;
        else
            return null;

        ReadOnlySpan<char> remainder = text.AsSpan(matchEnd);
        int start = 0;
        while (start < remainder.Length && (char.IsWhiteSpace(remainder[start]) || remainder[start] is '：' or ':' or '，' or ',' or '、'))
            start++;
        string key = PartialASRShadowEvaluator.StrictPromotionKey(remainder[start..].ToString());
        return key.Length == 0 ? null : key;
    }

    internal static string[] ExtractQuotedLiterals(string text)
    {
        MatchCollection matches = QuotedLiteralRegex.Matches(text);
        if (matches.Count == 0)
            return [];
        string[] result = new string[matches.Count];
        for (int i = 0; i < matches.Count; i++)
            result[i] = matches[i].Value;
        return result;
    }

    internal static string[] ExtractDigitTokens(string text)
    {
        MatchCollection matches = DigitTokenRegex.Matches(text);
        if (matches.Count == 0)
            return [];
        string[] result = new string[matches.Count];
        for (int i = 0; i < matches.Count; i++)
            result[i] = matches[i].Value;
        return result;
    }

    internal static string ExtractPreservedCodeSymbols(string text)
    {
        StringBuilder? sb = null;
        foreach (char c in text)
        {
            if (c is '+' or '-' or '$' or '%' or '#' or '/' or '@' or ':' or '\\')
            {
                sb ??= new StringBuilder();
                sb.Append(c);
            }
        }
        return sb?.ToString() ?? string.Empty;
    }

    internal static string[] ExtractAsciiEntityTokens(string text)
    {
        MatchCollection matches = AsciiWordRegex.Matches(text);
        if (matches.Count == 0)
            return [];
        List<string>? tokens = null;
        for (int i = 0; i < matches.Count; i++)
        {
            string lower = matches[i].Value.ToLowerInvariant();
            if (IgnoredAsciiStopWords.Contains(lower))
                continue;
            tokens ??= [];
            tokens.Add(lower);
        }
        return tokens is null ? [] : tokens.ToArray();
    }

    private static bool HasClauseConnectorDifference(string partial, string final)
    {
        string lp = partial.ToLowerInvariant();
        string lf = final.ToLowerInvariant();
        foreach (string connector in ClauseConnectors)
        {
            if (CountOccurrences(lp, connector) != CountOccurrences(lf, connector))
                return true;
        }
        return false;
    }

    private static int CountOccurrences(string haystack, string needle)
    {
        int count = 0;
        int idx = 0;
        while ((idx = haystack.IndexOf(needle, idx, StringComparison.Ordinal)) >= 0)
        {
            count++;
            idx += needle.Length;
        }
        return count;
    }

    private static bool SequenceEqualsOrdinal(string[] a, string[] b)
    {
        if (a.Length != b.Length)
            return false;
        for (int i = 0; i < a.Length; i++)
        {
            if (!string.Equals(a[i], b[i], StringComparison.Ordinal))
                return false;
        }
        return true;
    }
}
