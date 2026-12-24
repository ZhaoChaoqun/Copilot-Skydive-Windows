using System.Globalization;
using System.Text;

namespace Skydive.Core;

public readonly record struct ActiveTurnBargeInDecision(bool ShouldAllow, string Reason)
{
    public static ActiveTurnBargeInDecision Allow(string reason) => new(true, reason);
    public static ActiveTurnBargeInDecision Ignore(string reason) => new(false, reason);
}

/// <summary>
/// Pure, app-agnostic bilingual (EN/ZH) guard evaluated <b>only while an active turn is running</b>
/// to prevent far-field office chatter and brief conversational filler fragments from accidentally
/// interrupting an in-flight turn, while preserving crisp intentional barge-in and directional commands
/// (aligned 1:1 with macOS PR #39 `ActiveTurnBargeInGuard`).
/// </summary>
public sealed class ActiveTurnBargeInGuard
{
    private static readonly HashSet<string> ExactControlCommands = new(StringComparer.Ordinal)
    {
        // Chinese control / barge-in commands
        "停", "停停", "停停停", "停下", "停一下", "停住", "停止", "别动", "不要动",
        "别发", "别点", "不要发", "不要点", "取消", "算了", "算了吧",
        "等一下", "等等", "等会", "等会儿", "暂停", "换", "换个", "换一个",
        "快点", "慢点", "更快", "更慢",
        "重来", "撤回", "撤销",
        // English control / barge-in commands
        "stop", "cancel", "wait", "pause", "abort", "faster", "slower",
        "dont", "holdon", "nevermind", "undo"
    };

    private static readonly string[] ShortControlPrefixesZh =
    [
        "停止", "停下", "停一", "停停", "停住", "停别", "停不要",
        "别动", "不要动", "别发", "别点", "不要发", "不要点",
        "取消", "算了吧", "暂停", "等一下", "等等",
        "更快", "更慢", "换个", "换一个"
    ];

    private static readonly HashSet<string> ShortControlFirstWordsEn = new(StringComparer.Ordinal)
    {
        "stop", "cancel", "abort", "pause", "wait", "dont"
    };

    private static readonly string[] LeadingInterjectionPrefixesZh =
    [
        "嗯", "啊", "诶", "先", "快"
    ];

    private static readonly HashSet<string> LeadingInterjectionWordsEn = new(StringComparer.Ordinal)
    {
        "oh", "hey", "no", "please"
    };

    private static readonly HashSet<string> DirectionalCommands = new(StringComparer.Ordinal)
    {
        "上", "下", "左", "右",
        "往上", "往下", "往左", "往右",
        "向上", "向下", "向左", "向右",
        "up", "down", "left", "right",
        "goup", "godown", "goleft", "goright"
    };

    private static readonly HashSet<string> FillerTokensEn = new(StringComparer.Ordinal)
    {
        "um", "umm", "uh", "uhh", "er", "erm", "ah", "oh",
        "hm", "hmm", "hmmm", "mm", "mhm",
        "yeah", "yep", "yup", "yes", "ok", "okay", "alright", "right", "sure",
        "so", "well", "like", "just", "and", "but", "then", "because"
    };

    private static readonly HashSet<string> FillerTokensZh = new(StringComparer.Ordinal)
    {
        "嗯", "嗯嗯", "啊", "啊啊", "哦", "哦哦", "呃", "额",
        "哎", "诶", "唉", "嘿", "哈", "哈哈",
        "讲", "好", "好的", "好吧", "行", "行吧",
        "对", "对对", "对的", "是", "是的", "是啊",
        "然后", "是的然后", "因为", "因为因为", "就是", "那个", "这个",
        "所以", "但是", "不过", "其实", "那", "呢", "吧", "嘛", "呀", "啦"
    };

    public double MinUtterancePeakRms { get; }
    public double ActiveTurnMinPeakRms { get; }

    public ActiveTurnBargeInGuard(
        double minUtterancePeakRms = SkydiveEnvConfig.DefaultVadMinUtterancePeakRms,
        double activeTurnMinPeakRms = SkydiveEnvConfig.DefaultVadActiveTurnMinPeakRms)
    {
        MinUtterancePeakRms = double.IsFinite(minUtterancePeakRms) ? Math.Max(0.0, minUtterancePeakRms) : 0.0;
        ActiveTurnMinPeakRms = double.IsFinite(activeTurnMinPeakRms) ? Math.Max(0.0, activeTurnMinPeakRms) : 0.0;
    }

    public ActiveTurnBargeInDecision Evaluate(
        string? transcript,
        SpeechUtteranceMetrics? utteranceMetrics = null,
        double? overrideActiveTurnMinPeakRms = null,
        double? overrideMinUtterancePeakRms = null)
    {
        double effectiveMinPeakRms = Math.Max(0.0, overrideMinUtterancePeakRms ?? MinUtterancePeakRms);
        double effectiveActiveMinPeakRms = Math.Max(0.0, overrideActiveTurnMinPeakRms ?? ActiveTurnMinPeakRms);

        List<string> segments = NormalizeSegments(transcript);
        if (segments.Count == 0)
            return ActiveTurnBargeInDecision.Ignore("empty_after_normalization");

        string compact = string.Concat(segments);
        string spaceJoined = string.Join(' ', segments);

        bool isExplicitControl = IsExplicitControlCommand(compact, spaceJoined, segments);
        bool isDirectional = DirectionalCommands.Contains(compact);

        // Even explicit control / directional commands must stay above the base near-field floor
        // when acoustic metrics are available so far-field ghost fragments cannot interrupt.
        if (utteranceMetrics is not null && effectiveMinPeakRms > 0.0 && utteranceMetrics.PeakRms < effectiveMinPeakRms)
            return ActiveTurnBargeInDecision.Ignore("far_field_ghost");

        if (isExplicitControl)
            return ActiveTurnBargeInDecision.Allow("explicit_control_command");

        if (isDirectional)
            return ActiveTurnBargeInDecision.Allow("directional_command");

        // Non-command utterances during an active turn must satisfy the stricter active-turn near-field RMS floor.
        if (utteranceMetrics is not null && effectiveActiveMinPeakRms > 0.0 && utteranceMetrics.PeakRms < effectiveActiveMinPeakRms)
            return ActiveTurnBargeInDecision.Ignore("low_energy_during_active_turn");

        if (IsFillerOnly(compact, segments))
            return ActiveTurnBargeInDecision.Ignore("filler_fragment");

        return ActiveTurnBargeInDecision.Allow("substantive_near_field");
    }

    public static ActiveTurnBargeInDecision Evaluate(
        string? transcript,
        SpeechUtteranceMetrics? utteranceMetrics,
        double activeTurnMinPeakRms,
        double minUtterancePeakRms) =>
        new ActiveTurnBargeInGuard(minUtterancePeakRms, activeTurnMinPeakRms)
            .Evaluate(transcript, utteranceMetrics);

    private static List<string> NormalizeSegments(string? raw)
    {
        var segments = new List<string>();
        if (string.IsNullOrWhiteSpace(raw))
            return segments;

        string lower = raw.ToLowerInvariant().Replace("'", string.Empty).Replace("’", string.Empty);
        var current = new StringBuilder();
        foreach (char ch in lower)
        {
            if (IsSeparatorChar(ch))
            {
                if (current.Length > 0)
                {
                    segments.Add(current.ToString());
                    current.Clear();
                }
            }
            else
            {
                current.Append(ch);
            }
        }
        if (current.Length > 0)
            segments.Add(current.ToString());

        return segments;
    }

    private static bool IsSeparatorChar(char ch)
    {
        if (char.IsWhiteSpace(ch))
            return true;

        var cat = CharUnicodeInfo.GetUnicodeCategory(ch);
        return cat is
            UnicodeCategory.ConnectorPunctuation or
            UnicodeCategory.DashPunctuation or
            UnicodeCategory.OpenPunctuation or
            UnicodeCategory.ClosePunctuation or
            UnicodeCategory.InitialQuotePunctuation or
            UnicodeCategory.FinalQuotePunctuation or
            UnicodeCategory.OtherPunctuation or
            UnicodeCategory.MathSymbol or
            UnicodeCategory.CurrencySymbol or
            UnicodeCategory.ModifierSymbol or
            UnicodeCategory.OtherSymbol;
    }

    private static bool IsExplicitControlCommand(string compact, string spaceJoined, List<string> segments)
    {
        if (MatchesControlCore(compact, spaceJoined, segments))
            return true;

        var curSegments = new List<string>(segments);
        string curCompact = compact;
        for (int pass = 0; pass < 2; pass++)
        {
            bool stripped = false;
            if (curSegments.Count > 1 && LeadingInterjectionWordsEn.Contains(curSegments[0]))
            {
                curSegments.RemoveAt(0);
                curCompact = string.Concat(curSegments);
                stripped = true;
            }
            else
            {
                foreach (string prefix in LeadingInterjectionPrefixesZh)
                {
                    if (curCompact.StartsWith(prefix, StringComparison.Ordinal) && curCompact.Length > prefix.Length)
                    {
                        curCompact = curCompact[prefix.Length..];
                        if (curSegments.Count > 0)
                        {
                            string first = curSegments[0];
                            if (first == prefix && curSegments.Count > 1)
                                curSegments.RemoveAt(0);
                            else if (first.StartsWith(prefix, StringComparison.Ordinal) && first.Length > prefix.Length)
                                curSegments[0] = first[prefix.Length..];
                        }
                        stripped = true;
                        break;
                    }
                }
            }

            if (!stripped)
                break;

            if (MatchesControlCore(curCompact, string.Join(' ', curSegments), curSegments))
                return true;
        }

        return false;
    }

    private static bool MatchesControlCore(string compact, string spaceJoined, List<string> segments)
    {
        if (ExactControlCommands.Contains(compact) || ExactControlCommands.Contains(spaceJoined))
            return true;

        if (compact.Length <= 10)
        {
            if (segments.Count > 0 && segments[0] == "停" && compact.Length <= 8)
                return true;
            foreach (string prefix in ShortControlPrefixesZh)
            {
                if (compact.StartsWith(prefix, StringComparison.Ordinal))
                    return true;
            }
        }

        if (segments.Count is > 0 and <= 3 && ShortControlFirstWordsEn.Contains(segments[0]))
            return true;

        return false;
    }

    private static bool IsFillerOnly(string compact, List<string> segments)
    {
        if (FillerTokensEn.Contains(compact) || FillerTokensZh.Contains(compact))
            return true;

        if (compact.Length > 16)
            return false;

        foreach (string seg in segments)
        {
            if (!IsSingleFillerSegment(seg))
                return false;
        }
        return true;
    }

    private static bool IsSingleFillerSegment(string segment)
    {
        if (FillerTokensEn.Contains(segment) || FillerTokensZh.Contains(segment))
            return true;

        if (segment.Length is < 2 or > 8)
            return false;

        bool[] dp = new bool[segment.Length + 1];
        dp[0] = true;
        for (int end = 1; end <= segment.Length; end++)
        {
            int maxLen = Math.Min(4, end);
            for (int len = 1; len <= maxLen; len++)
            {
                int start = end - len;
                if (dp[start] && FillerTokensZh.Contains(segment.Substring(start, len)))
                {
                    dp[end] = true;
                    break;
                }
            }
        }
        return dp[segment.Length];
    }
}
