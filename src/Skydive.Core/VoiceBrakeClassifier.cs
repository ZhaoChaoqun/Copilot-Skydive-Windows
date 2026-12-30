namespace Skydive.Core;

public enum VoiceBrakeIntentKind
{
    None,
    BrakeOnly,
    BrakeAndSteer
}

/// <summary>
/// Distinguishes pure cancellation (<see cref="VoiceBrakeIntentKind.BrakeOnly"/>) from compound
/// cancellation + replacement goal (<see cref="VoiceBrakeIntentKind.BrakeAndSteer"/>, e.g.
/// <c>"别发，改成明天下午再发"</c>).
/// </summary>
public readonly record struct VoiceBrakeIntent(
    VoiceBrakeIntentKind Kind,
    string? Reason = null,
    string? CorrectionText = null)
{
    public static VoiceBrakeIntent None => new(VoiceBrakeIntentKind.None);
    public static VoiceBrakeIntent BrakeOnly(string reason) => new(VoiceBrakeIntentKind.BrakeOnly, reason);
    public static VoiceBrakeIntent BrakeAndSteer(string reason, string correctionText) =>
        new(VoiceBrakeIntentKind.BrakeAndSteer, reason, correctionText);
}

/// <summary>
/// Stateless 0 ms bilingual (ZH/EN) directive brake / cancel / negation classifier
/// (aligned 1:1 with macOS PR #190 <c>VoiceBrakeClassifier.swift</c>).
/// Strictly distinguishes standalone or clause-level cancellation directives from normal object
/// noun phrases containing <c>"取消"</c>/<c>"cancel"</c> (e.g. <c>"cancel my meeting"</c>,
/// <c>"取消订单流程"</c> -&gt; <see cref="VoiceBrakeIntentKind.None"/>) and pacing requests
/// (<c>"不要太快"</c> -&gt; <see cref="VoiceBrakeIntentKind.None"/>).
/// </summary>
public static class VoiceBrakeClassifier
{
    private readonly record struct LeadingBrakeMatch(
        string Remainder,
        bool HadExplicitSeparator,
        bool RequiresSeparatorForCompound);

    private static readonly char[] SeparatorLeadChars =
    [
        ' ', '\t', '\r', '\n', '\u3000',
        '，', ',', '。', '.', ';', '；', ':', '：', '!', '！', '?', '？', '、', '—', '-'
    ];

    private static readonly char[] PunctuationSeparatorChars =
    [
        ',', '.', ';', ':', '!', '?', '，', '。', '；', '：', '！', '？', '—', '-'
    ];

    private static readonly char[] TrailingClauseBoundaryChars =
    [
        ' ', '\t', '\r', '\n', '\u3000',
        '。', '.', ',', '，', '!', '！', '?', '？', ';', '；', ':', '：', '、', '…'
    ];

    private static readonly char[] ClauseSplitChars =
    [
        '，', ',', '。', '.', ';', '；', '!', '！', '?', '？', '\n'
    ];

    private static readonly string[] ClauseConnectors =
    [
        "然后", "还是", "干脆", " and then ", " then ", " and "
    ];

    private static readonly (string Prefix, bool RequiresSeparator)[] CnPrefixes =
    [
        ("别发送了", false), ("不要发送了", false), ("别发送", false), ("不要发送", false),
        ("别发了", false), ("不要发了", false), ("别发", false), ("不要发", false),
        ("别点了", false), ("不要点了", false), ("别点", false), ("不要点", false),
        ("别打开", false), ("不要打开", false), ("别开了", false), ("不要开了", false), ("别开", false), ("不要开", false),
        ("停一下", false), ("停下", false), ("算了吧", false), ("算了", false),
        ("不对", true), ("错了", true), ("不是", true), ("不要了", false), ("不用了", false),
        ("取消吧", false), ("取消", true), ("停止", true), ("停", true), ("不要", true)
    ];

    private static readonly (string Prefix, bool RequiresSeparator)[] EnPrefixes =
    [
        ("cancel that", false), ("cancel it", false),
        ("never mind", false), ("nevermind", false), ("forget it", false), ("scratch that", false),
        ("don't send", false), ("dont send", false), ("do not send", false),
        ("don't open", false), ("dont open", false), ("do not open", false),
        ("don't click", false), ("dont click", false), ("do not click", false),
        ("stop right now", false), ("cancel right now", false), ("abort right now", false),
        ("stop immediately", false), ("cancel immediately", false), ("abort immediately", false),
        ("stop everything", false), ("cancel everything", false), ("abort everything", false),
        ("stop it", false), ("stop now", false),
        ("abort", true), ("cancel", true), ("stop", true), ("wait", true), ("nope", true), ("no", true)
    ];

    private static readonly string[] StrongDirectiveNegationsZh =
    [
        "算了", "算了吧", "别开", "别打开", "别启动", "不要开", "不要打开", "不要启动",
        "不用开", "不用打开", "不用了", "别发", "不要发", "别点", "不要点", "别删", "不要删"
    ];

    private static readonly string[] StrongDirectiveNegationsEn =
    [
        " never mind ", " nevermind ", " forget it ", " scratch that ",
        " cancel that ", " cancel it ", " abort that ", " abort it ",
        " dont open ", " do not open ", " dont launch ", " do not launch ",
        " dont start ", " do not start ", " dont send ", " do not send ",
        " stop opening ", " stop launching "
    ];

    private static readonly HashSet<string> DirectiveClausesZh = new(StringComparer.Ordinal)
    {
        "取消", "取消吧", "取消掉", "取消了", "先取消", "先取消吧", "还是取消", "还是取消吧",
        "算了", "算了吧", "不要", "不要了", "不用", "不用了", "停止", "停下", "停一下"
    };

    private static readonly HashSet<string> DirectiveClausesEn = new(StringComparer.Ordinal)
    {
        "cancel", "cancelit", "cancelthat", "abort", "stop", "stopit",
        "stoprightnow", "cancelrightnow", "abortrightnow",
        "stopimmediately", "cancelimmediately", "abortimmediately",
        "stopeverything", "canceleverything", "aborteverything",
        "nevermind", "forgetit", "scratchthat"
    };

    private static readonly string[] CnPolitePrefixes = ["麻烦你", "麻烦", "请先", "请", "先"];

    private static readonly ActiveTurnBargeInGuard DefaultFillerGuard = new();

    public static VoiceBrakeIntent ClassifyBrakeIntent(string? text)
    {
        string trimmed = (text ?? string.Empty).Trim();
        if (trimmed.Length == 0)
            return VoiceBrakeIntent.None;

        // Explicit hold/pause phrases ("wait", "hold on", "等一下", "稍等") are NEVER emergency stops.
        if (LlamaGemmaDecisionClient.IsExplicitHoldPhrase(trimmed))
            return VoiceBrakeIntent.None;

        List<string> segments = ActiveTurnBargeInGuard.NormalizeSegments(trimmed);
        if (ActiveTurnBargeInGuard.IsStandaloneBrake(segments))
            return VoiceBrakeIntent.BrakeOnly("active_turn_brake");

        // 1. Check leading brake/cancel prefix followed by a substantive replacement clause.
        if (TryExtractLeadingBrakePrefix(trimmed, out LeadingBrakeMatch leading))
        {
            string remainder = leading.Remainder.Trim(TrailingClauseBoundaryChars);
            if (remainder.Length == 0)
                return VoiceBrakeIntent.BrakeOnly("negation_detected");

            List<string> remSegments = ActiveTurnBargeInGuard.NormalizeSegments(remainder);
            if (ActiveTurnBargeInGuard.IsStandaloneBrake(remSegments) ||
                IsPureDirectiveCancelClause(remainder) ||
                IsPureFiller(remainder))
            {
                return VoiceBrakeIntent.BrakeOnly("negation_detected");
            }

            // Object-taking verbs like "取消订单流程" / "cancel my meeting" without an explicit separator are tasks, not brakes.
            if (leading.RequiresSeparatorForCompound && !leading.HadExplicitSeparator)
                return VoiceBrakeIntent.None;

            return VoiceBrakeIntent.BrakeAndSteer("compound_brake_and_steer", remainder);
        }

        // 2. Unambiguous inline directive negations.
        string compactZh = string.Concat(segments);
        for (int i = 0; i < StrongDirectiveNegationsZh.Length; i++)
        {
            if (compactZh.Contains(StrongDirectiveNegationsZh[i], StringComparison.Ordinal))
                return VoiceBrakeIntent.BrakeOnly("negation_detected");
        }

        string joinedWords = " " + string.Join(' ', segments) + " ";
        for (int i = 0; i < StrongDirectiveNegationsEn.Length; i++)
        {
            if (joinedWords.Contains(StrongDirectiveNegationsEn[i], StringComparison.Ordinal))
                return VoiceBrakeIntent.BrakeOnly("negation_detected");
        }

        // 3. Clause-level check for ambiguous cancel tokens ("取消", "停止", "停下", "不要", "cancel", "abort", "stop").
        foreach (string clause in SplitIntoClauses(trimmed))
        {
            if (IsPureDirectiveCancelClause(clause))
                return VoiceBrakeIntent.BrakeOnly("negation_detected");
        }

        return VoiceBrakeIntent.None;
    }

    public static bool ContainsNegationOrCancel(string? text) =>
        ClassifyBrakeIntent(text).Kind != VoiceBrakeIntentKind.None;

    private static bool TryExtractLeadingBrakePrefix(string text, out LeadingBrakeMatch match)
    {
        match = default;
        string trimmed = StripLeadingPolitePrefix(text);
        if (trimmed.Length == 0)
            return false;

        string compactStart = string.Concat(ActiveTurnBargeInGuard.NormalizeSegments(trimmed));
        if (compactStart.StartsWith("不要太快", StringComparison.Ordinal) ||
            compactStart.StartsWith("不要太慢", StringComparison.Ordinal) ||
            compactStart.StartsWith("不要这么快", StringComparison.Ordinal))
        {
            return false;
        }

        for (int i = 0; i < CnPrefixes.Length; i++)
        {
            (string prefix, bool requiresSep) = CnPrefixes[i];
            if (!trimmed.StartsWith(prefix, StringComparison.Ordinal))
                continue;

            string rawAfter = trimmed[prefix.Length..];
            bool hadSep = rawAfter.Length > 0 && Array.IndexOf(SeparatorLeadChars, rawAfter[0]) >= 0;
            string cleanedAfter = rawAfter.Trim(SeparatorLeadChars);
            match = new LeadingBrakeMatch(cleanedAfter, hadSep, requiresSep);
            return true;
        }

        string lower = trimmed.ToLowerInvariant();
        for (int i = 0; i < EnPrefixes.Length; i++)
        {
            (string prefix, bool requiresSep) = EnPrefixes[i];
            if (!lower.StartsWith(prefix, StringComparison.Ordinal))
                continue;

            if (prefix.Length < trimmed.Length && char.IsLetterOrDigit(trimmed[prefix.Length]))
                continue;

            string rawAfter = trimmed[prefix.Length..];
            bool hadPunctSep = rawAfter.Length > 0 && Array.IndexOf(PunctuationSeparatorChars, rawAfter[0]) >= 0;
            string cleanedAfter = rawAfter.Trim(SeparatorLeadChars);
            match = new LeadingBrakeMatch(cleanedAfter, hadPunctSep, requiresSep);
            return true;
        }

        return false;
    }

    private static string StripLeadingPolitePrefix(string text)
    {
        string current = text.Trim();
        while (current.Length > 0)
        {
            bool stripped = false;
            for (int i = 0; i < CnPolitePrefixes.Length; i++)
            {
                string prefix = CnPolitePrefixes[i];
                if (current.StartsWith(prefix, StringComparison.Ordinal))
                {
                    current = current[prefix.Length..].Trim();
                    stripped = true;
                    break;
                }
            }
            if (!stripped && current.StartsWith("please", StringComparison.OrdinalIgnoreCase))
            {
                if (current.Length == 6 || !char.IsLetterOrDigit(current[6]))
                {
                    current = current[6..].Trim(SeparatorLeadChars);
                    stripped = true;
                }
            }
            if (!stripped)
                break;
        }
        return current;
    }

    private static List<string> SplitIntoClauses(string text)
    {
        var clauses = new List<string>();
        string[] pieces = text.Split(ClauseSplitChars, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        for (int i = 0; i < pieces.Length; i++)
        {
            string piece = pieces[i];
            if (piece.Length == 0)
                continue;
            clauses.Add(piece);
            for (int c = 0; c < ClauseConnectors.Length; c++)
            {
                string connector = ClauseConnectors[c];
                int idx = piece.IndexOf(connector, StringComparison.OrdinalIgnoreCase);
                if (idx >= 0)
                {
                    string after = piece[(idx + connector.Length)..].Trim();
                    if (after.Length > 0)
                        clauses.Add(after);
                }
            }
        }
        return clauses;
    }

    private static bool IsPureDirectiveCancelClause(string clause)
    {
        string trimmed = clause.Trim(TrailingClauseBoundaryChars);
        if (trimmed.Length == 0)
            return false;
        List<string> segments = ActiveTurnBargeInGuard.NormalizeSegments(trimmed);
        if (segments.Count == 0)
            return false;
        if (ActiveTurnBargeInGuard.IsStandaloneBrake(segments))
            return true;
        string compact = string.Concat(segments);
        return DirectiveClausesZh.Contains(compact) || DirectiveClausesEn.Contains(compact);
    }

    private static bool IsPureFiller(string text)
    {
        List<string> segments = ActiveTurnBargeInGuard.NormalizeSegments(text);
        if (segments.Count == 0)
            return true;
        ActiveTurnBargeInDecision decision = DefaultFillerGuard.Evaluate(segments, peakRms: null, isBrake: false);
        return !decision.ShouldAllow &&
               decision.Reason is "filler_fragment" or "empty_after_normalization";
    }
}

public enum ActionReviewVoiceOutcomeKind
{
    None,
    Approve,
    Cancel
}

public readonly record struct ActionReviewVoiceMatch(
    ActionReviewVoiceOutcomeKind Kind,
    ReviewActionKind? ApprovedActionKind = null)
{
    public static ActionReviewVoiceMatch None => new(ActionReviewVoiceOutcomeKind.None);
    public static ActionReviewVoiceMatch Cancel => new(ActionReviewVoiceOutcomeKind.Cancel);
    public static ActionReviewVoiceMatch Approve(ReviewActionKind actionKind) =>
        new(ActionReviewVoiceOutcomeKind.Approve, actionKind);
}

/// <summary>
/// Pure, stateless voice-intent matcher for pending Confirm Gate action reviews (extracted from
/// <c>AgentSession.Reviews.cs</c> so Confirm Gate and <see cref="CloudDecisionSidecar.DeterministicFallbackRoute"/>
/// share ONE canonical matcher; actual approval authority remains strictly bound to onset UID,
/// generation, near-field RMS, non-repaired transcript, action-kind match, and no voice payment inside <c>AgentSession</c>).
/// </summary>
public static class ActionReviewVoiceMatcher
{
    /// <summary>
    /// Partials may ONLY cancel a pending review on a standalone cancel/stop brake (never approve Confirm Gate).
    /// </summary>
    public static bool ShouldCancelOnPartial(string? transcript)
    {
        string trimmed = (transcript ?? string.Empty).Trim();
        if (trimmed.Length == 0 || LlamaGemmaDecisionClient.IsExplicitHoldPhrase(trimmed))
            return false;

        List<string> segments = ActiveTurnBargeInGuard.NormalizeSegments(trimmed);
        return ActiveTurnBargeInGuard.IsStandaloneBrake(segments) ||
               VoiceBrakeClassifier.ClassifyBrakeIntent(trimmed).Kind == VoiceBrakeIntentKind.BrakeOnly;
    }

    /// <summary>
    /// Evaluates an authoritative Final transcript against canonical Confirm Gate cancel and
    /// action-specific approval phrases (preserving exact Windows <see cref="ReviewActionKind"/> matching).
    /// </summary>
    public static ActionReviewVoiceMatch EvaluateFinalTranscript(string? transcript)
    {
        List<string> segments = ActiveTurnBargeInGuard.NormalizeSegments(transcript);
        if (segments.Count == 0)
            return ActionReviewVoiceMatch.None;

        string compact = string.Concat(segments);
        bool brake = ActiveTurnBargeInGuard.IsStandaloneBrake(segments);
        bool cancel = brake ||
            compact.Contains("不要", StringComparison.Ordinal) ||
            compact.Contains("别发", StringComparison.Ordinal) ||
            compact.Contains("取消", StringComparison.Ordinal) ||
            compact.Contains("算了", StringComparison.Ordinal) ||
            segments.Any(static word => word is "not" or "dont" or "cancel" or "stop" or "never" or "no");

        if (cancel)
            return ActionReviewVoiceMatch.Cancel;

        string phrase = segments.Any(static s => s.Any(char.IsAsciiLetter))
            ? string.Join(' ', segments)
            : compact;
        ReviewActionKind? intent = phrase switch
        {
            "确认发送" or "确认发" or "发送吧" or "发吧" or "同意发送" or "confirm send" or "send it" or "yes send it" => ReviewActionKind.Send,
            "确认删除" or "删除吧" or "同意删除" or "confirm delete" or "delete it" or "yes delete it" => ReviewActionKind.Delete,
            "确认提交" or "confirm submit" => ReviewActionKind.Submit,
            "确认" or "确认执行" or "批准" or "同意执行" or "approve" or "confirm" or "go ahead" or "yes confirm" => ReviewActionKind.Pacing,
            _ => null
        };

        return intent.HasValue
            ? ActionReviewVoiceMatch.Approve(intent.Value)
            : ActionReviewVoiceMatch.None;
    }
}
