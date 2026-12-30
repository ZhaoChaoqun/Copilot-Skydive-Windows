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
/// interrupting an in-flight turn, while preserving crisp intentional barge-in, directional commands,
/// and unified explicit cancel/stop detection (aligned 1:1 with macOS PR #39 + PR #47 `ActiveTurnBargeInGuard`).
/// </summary>
public sealed class ActiveTurnBargeInGuard
{
    private static readonly HashSet<string> ExactControlCommands = new(StringComparer.Ordinal)
    {
        // Chinese control / barge-in commands
        "停", "停停", "停停停", "停下", "停一下", "停住", "停止", "别动", "不要动",
        "别发", "别发了", "别点", "别点了", "不要", "不要了", "不要发", "不要发了", "不要点", "不要点了",
        "取消", "算了", "算了吧", "不用了",
        "等一下", "等等", "等会", "等会儿", "暂停", "换", "换个", "换一个",
        "快点", "慢点", "更快", "更慢",
        "重来", "撤回", "撤销",
        // English control / barge-in commands
        "stop", "cancel", "wait", "pause", "abort", "faster", "slower",
        "dont", "holdon", "nevermind", "undo"
    };

    private static readonly HashSet<string> ExactCancelCommands = new(StringComparer.Ordinal)
    {
        // Chinese explicit stop / cancel / abort utterances (excludes speed/direction commands)
        "停", "停停", "停停停", "停下", "停一下", "停住", "停止", "别动", "不要动",
        "别发", "别发了", "别点", "别点了", "不要", "不要了", "不要发", "不要发了",
        "不要点", "不要点了", "不要做", "不要执行", "取消", "取消吧", "算了", "算了吧",
        "暂停", "撤回", "撤销", "不用", "不用了", "别删", "不要删", "别提交", "不要提交", "别按", "不要按",
        // English explicit stop / cancel / abort utterances
        "stop", "cancel", "abort", "nevermind", "dont", "donot", "pause", "undo", "forgetit"
    };

    private static readonly string[] ShortCancelPrefixesZh =
    [
        "停止", "停下", "停一", "停停", "停住", "停别", "停不要",
        "别动", "不要动", "别发", "别点", "不要发", "不要点", "不要继续",
        "别删", "不要删", "别提交", "不要提交", "别按", "不要按", "别发送", "不要发送",
        "取消", "算了", "暂停", "不用了"
    ];

    private static readonly HashSet<string> StandaloneBrakeExtras = new(StringComparer.Ordinal)
    {
        "不对", "错了", "不是", "别", "等一下", "等等", "等会", "等会儿", "不要继续",
        "别发送", "不要发送", "别发送了", "不要发送了", "别发出去", "不要发出去", "别点那个", "不要点那个",
        "别删了", "不要删了", "别提交了", "不要提交了",
        "别开", "别打开", "不要开", "不要打开", "别启动", "不要启动", "不用开", "不用打开",
        "停别发", "停别发了", "停不要发", "停不要发了", "停一下吧",
        "no", "nope", "wrong", "wait", "holdon", "stopnow", "stopit", "stopplease", "cancelthat",
        "cancelit", "abortit", "abortthat", "scratchthat"
    };

    private static readonly HashSet<string> StandaloneNegatedTrailingEn = new(StringComparer.Ordinal)
    {
        "it", "that", "this", "yet", "please"
    };

    private static readonly HashSet<string> ShortCancelFirstWordsEn = new(StringComparer.Ordinal)
    {
        "stop", "cancel", "abort", "pause"
    };

    private static readonly HashSet<string> CancelNegatedActionVerbsEn = new(StringComparer.Ordinal)
    {
        "send", "click", "do", "run", "type", "press", "submit", "post",
        "delete", "touch", "move", "open", "execute", "continue"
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
        "stop", "cancel", "abort", "pause", "wait"
    };

    private static readonly string[] LeadingInterjectionPrefixesZh =
    [
        "嗯", "啊", "诶", "先", "快"
    ];

    private static readonly string[] LeadingBrakePrefixesZh = [.. LeadingInterjectionPrefixesZh, "麻烦你", "麻烦", "请"];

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
        "hm", "hmm", "hmmm", "mm", "mhm", "uhhuh",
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

    /// <summary>
    /// Returns <c>true</c> when <paramref name="transcript"/> is an explicit stop/cancel/abort utterance so any pending
    /// un-acted voice fragments are discarded rather than executed after the user cancelled.
    /// Does NOT match pacing/speed (<c>"慢一点"</c>, <c>"快点"</c>, <c>"faster"</c>, <c>"slower"</c>, <c>"不要太快"</c>,
    /// <c>"don't go so fast"</c>) or directional commands (<c>"上"</c>, <c>"下"</c>, <c>"up"</c>, <c>"down"</c>).
    /// </summary>
    public static bool IsExplicitCancelOrStopUtterance(string? transcript)
    {
        List<string> segments = NormalizeSegments(transcript);
        if (segments.Count == 0)
            return false;

        return MatchesAfterStrippingInterjections(segments, MatchesCancelCore);
    }

    /// <summary>
    /// Local cancellation consumes the utterance strictly when it is a standalone brake;
    /// compound stop+redirect utterances (e.g. <c>"别发，改给玉林"</c>, <c>"不对，打开 Chrome"</c>,
    /// <c>"cancel my meeting"</c>, <c>"停止播放音乐"</c>) are left intact for the model (PR #120).
    /// </summary>
    public static bool IsStandaloneBrake(List<string> segments)
    {
        if (segments is null || segments.Count == 0)
            return false;

        return MatchesAfterStrippingInterjections(segments, static (compact, _, words) =>
        {
            if (ExactCancelCommands.Contains(compact) || StandaloneBrakeExtras.Contains(compact))
                return true;

            int verbIndex;
            if (words.Count > 0 && words[0] == "dont")
                verbIndex = 1;
            else if (words.Count > 1 && words[0] == "do" && words[1] == "not")
                verbIndex = 2;
            else
                return false;

            if (verbIndex >= words.Count || !CancelNegatedActionVerbsEn.Contains(words[verbIndex]))
                return false;

            return words.Count == verbIndex + 1 ||
                   (words.Count == verbIndex + 2 && StandaloneNegatedTrailingEn.Contains(words[verbIndex + 1]));
        }, LeadingBrakePrefixesZh);
    }

    public static bool IsStandaloneBrake(string? transcript) =>
        IsStandaloneBrake(NormalizeSegments(transcript));

    internal static bool StartsWithBrakeClause(string text, List<string> segments)
    {
        int separator = text.AsSpan().IndexOfAny(",，。.;；:：!?！？、—-");
        if (separator > 0 && IsStandaloneBrake(text[..separator]))
            return true;

        // Object-taking verbs ("cancel my meeting", "停止播放音乐") need an explicit boundary.
        return MatchesAfterStrippingInterjections(segments, static (compact, _, words) =>
            ShortCancelPrefixesZh.Any(prefix => prefix is not ("取消" or "停止" or "暂停") &&
                compact.StartsWith(prefix, StringComparison.Ordinal)) ||
            compact.StartsWith("别开", StringComparison.Ordinal) || compact.StartsWith("不要开", StringComparison.Ordinal) ||
            compact.StartsWith("别打开", StringComparison.Ordinal) || compact.StartsWith("不要打开", StringComparison.Ordinal) ||
            words is ["dont", var verb, ..] && CancelNegatedActionVerbsEn.Contains(verb) ||
            words is ["do", "not", var action, ..] && CancelNegatedActionVerbsEn.Contains(action) ||
            words is ["cancel" or "abort", "that" or "it", ..] or ["never", "mind", ..] or
                     ["stop", "it" or "now" or "and", ..] or ["forget", "it", ..] or ["scratch", "that", ..],
            LeadingBrakePrefixesZh);
    }

    /// <summary>Server-side VAD can omit acoustic metrics; when present, peak RMS must be finite and >= base floor.</summary>
    public bool AllowsBasePeak(double? peakRms)
    {
        if (peakRms is not { } rms)
            return true;
        return double.IsFinite(rms) && rms >= MinUtterancePeakRms;
    }

    /// <summary>
    /// Shared single-pass evaluation used by both <see cref="Evaluate(string?, SpeechUtteranceMetrics?, double?, double?)"/>
    /// and <see cref="VoiceRouter"/> (PR #120).
    /// </summary>
    public ActiveTurnBargeInDecision Evaluate(List<string> segments, double? peakRms, bool isBrake = false)
    {
        if (segments.Count == 0)
            return ActiveTurnBargeInDecision.Ignore("empty_after_normalization");

        if (!AllowsBasePeak(peakRms))
            return ActiveTurnBargeInDecision.Ignore("far_field_ghost");

        string compact = string.Concat(segments);
        string spaceJoined = string.Join(' ', segments);
        if (isBrake || IsExplicitControlCommand(compact, spaceJoined, segments))
            return ActiveTurnBargeInDecision.Allow("explicit_control_command");

        if (DirectionalCommands.Contains(compact))
            return ActiveTurnBargeInDecision.Allow("directional_command");

        if (peakRms is { } rms && ActiveTurnMinPeakRms > 0.0 && rms < ActiveTurnMinPeakRms)
            return ActiveTurnBargeInDecision.Ignore("low_energy_during_active_turn");

        if (IsFillerOnly(compact, segments))
            return ActiveTurnBargeInDecision.Ignore("filler_fragment");

        return ActiveTurnBargeInDecision.Allow("substantive_near_field");
    }

    public ActiveTurnBargeInDecision Evaluate(
        string? transcript,
        SpeechUtteranceMetrics? utteranceMetrics = null,
        double? overrideActiveTurnMinPeakRms = null,
        double? overrideMinUtterancePeakRms = null)
    {
        if (overrideActiveTurnMinPeakRms.HasValue || overrideMinUtterancePeakRms.HasValue)
        {
            return new ActiveTurnBargeInGuard(
                overrideMinUtterancePeakRms ?? MinUtterancePeakRms,
                overrideActiveTurnMinPeakRms ?? ActiveTurnMinPeakRms)
                .Evaluate(NormalizeSegments(transcript), utteranceMetrics?.PeakRms);
        }

        return Evaluate(NormalizeSegments(transcript), utteranceMetrics?.PeakRms);
    }

    public static ActiveTurnBargeInDecision Evaluate(
        string? transcript,
        SpeechUtteranceMetrics? utteranceMetrics,
        double activeTurnMinPeakRms,
        double minUtterancePeakRms) =>
        new ActiveTurnBargeInGuard(minUtterancePeakRms, activeTurnMinPeakRms)
            .Evaluate(transcript, utteranceMetrics);

    public static List<string> NormalizeSegments(string? raw)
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

    private static bool MatchesAfterStrippingInterjections(
        List<string> segments,
        Func<string, string, List<string>, bool> matcher,
        string[]? prefixesZh = null)
    {
        var curSegments = new List<string>(segments);
        string curCompact = string.Concat(curSegments);
        if (matcher(curCompact, string.Join(' ', curSegments), curSegments))
            return true;

        // Strip up to two leading single filler/interjection prefixes (e.g. "先停一下", "oh, please stop")
        // while never stripping an utterance down to empty.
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
                foreach (string prefix in prefixesZh ?? LeadingInterjectionPrefixesZh)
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

            if (matcher(curCompact, string.Join(' ', curSegments), curSegments))
                return true;
        }

        return false;
    }

    private static bool IsExplicitControlCommand(string compact, string spaceJoined, List<string> segments)
    {
        _ = (compact, spaceJoined);
        return MatchesAfterStrippingInterjections(segments, static (c, s, segs) =>
            MatchesControlCore(c, s, segs) || MatchesCancelCore(c, s, segs));
    }

    private static bool MatchesCancelCore(string compact, string spaceJoined, List<string> segments)
    {
        if (ExactCancelCommands.Contains(compact) || ExactCancelCommands.Contains(spaceJoined))
            return true;

        if (compact.Length <= 10)
        {
            if (segments.Count > 0 && segments[0] == "停" && compact.Length <= 8)
                return true;
            foreach (string prefix in ShortCancelPrefixesZh)
            {
                if (compact.StartsWith(prefix, StringComparison.Ordinal))
                    return true;
            }
        }

        if (segments.Count is > 0 and <= 4)
        {
            string first = segments[0];
            if (ShortCancelFirstWordsEn.Contains(first))
                return true;
            if (first == "dont" && segments.Count >= 2 && CancelNegatedActionVerbsEn.Contains(segments[1]))
                return true;
            if (segments.Count >= 2)
            {
                if ((segments[0] == "never" && segments[1] == "mind") ||
                    (segments[0] == "forget" && segments[1] == "it"))
                {
                    return true;
                }
                if (segments[0] == "do" && segments[1] == "not" && segments.Count >= 3 &&
                    CancelNegatedActionVerbsEn.Contains(segments[2]))
                {
                    return true;
                }
            }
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

public sealed record UnactedVoiceFragment(string Text, DateTimeOffset CapturedAtUtc, string? UtteranceId = null);

/// <summary>
/// Captures bounded un-acted voice fragments from in-flight turns silently interrupted before
/// executing any external action or VFS patch (e.g. rapid consecutive spoken utterances during TTFT),
/// coalescing up to 4 fragments across 15s gaps with an absolute 30s per-fragment limit,
/// while keeping co-stored <see cref="UnactedVoiceFragment.UtteranceId"/> lineage strictly in lockstep
/// across pruning, expiry, popping, and coalescing (aligned 1:1 with macOS PR #47 + PR #96).
/// </summary>
public sealed class UnactedVoiceFragmentBuffer
{
    public const int DefaultMaxFragments = 4;
    public const double DefaultMaxWindowSeconds = 15.0;

    private readonly List<UnactedVoiceFragment> _entries = [];
    private DateTimeOffset? _lastActivityAtUtc;
    internal event Action<string, int, double>? Evicted;

    public int MaxFragments { get; }
    public double MaxWindowSeconds { get; }

    public UnactedVoiceFragmentBuffer(
        int maxFragments = DefaultMaxFragments,
        double maxWindowSeconds = DefaultMaxWindowSeconds)
    {
        MaxFragments = Math.Max(1, maxFragments);
        if (!double.IsFinite(maxWindowSeconds))
            throw new ArgumentOutOfRangeException(nameof(maxWindowSeconds));
        MaxWindowSeconds = Math.Max(0.0, maxWindowSeconds);
    }

    public bool IsEmpty => _entries.Count == 0;
    public int Count => _entries.Count;
    public IReadOnlyList<UnactedVoiceFragment> Entries => _entries;

    public void PruneExpired(DateTimeOffset nowUtc)
    {
        if (_lastActivityAtUtc is not { } last)
            return;
        double ageMs = (nowUtc - _entries.Min(e => e.CapturedAtUtc)).TotalMilliseconds;
        if (nowUtc < last || (nowUtc - last).TotalSeconds > MaxWindowSeconds)
        {
            int count = ClearAndCount();
            Evicted?.Invoke("ttl_expired", count, Math.Max(0, ageMs));
            return;
        }

        int expired = _entries.RemoveAll(e => (nowUtc - e.CapturedAtUtc).TotalSeconds > 2 * MaxWindowSeconds);
        if (IsEmpty)
            _lastActivityAtUtc = null;
        if (expired > 0)
            Evicted?.Invoke("max_retention_expired", expired, ageMs);
    }

    internal void NoteSpeechActivity(DateTimeOffset nowUtc)
    {
        PruneExpired(nowUtc);
        if (!IsEmpty)
            _lastActivityAtUtc = nowUtc;
    }

    public void Record(
        string rawText,
        DateTimeOffset capturedAtUtc,
        DateTimeOffset nowUtc,
        string? utteranceId = null,
        bool allowCompoundRedirect = false) =>
        Record(rawText, capturedAtUtc, nowUtc, utteranceId, allowCompoundRedirect, speechOrder: null);

    internal void Record(string rawText, DateTimeOffset capturedAtUtc, DateTimeOffset nowUtc,
        string? utteranceId, bool allowCompoundRedirect, IReadOnlyCollection<string>? speechOrder)
    {
        PruneExpired(nowUtc);
        string trimmed = (rawText ?? string.Empty).Trim();
        if (trimmed.Length == 0)
            return;
        if (allowCompoundRedirect)
        {
            if (ActiveTurnBargeInGuard.IsStandaloneBrake(trimmed))
                return;
        }
        else if (ActiveTurnBargeInGuard.IsExplicitCancelOrStopUtterance(trimmed))
        {
            return;
        }
        double age = (nowUtc - capturedAtUtc).TotalSeconds;
        if (age < 0 || age > (IsEmpty ? MaxWindowSeconds : 2 * MaxWindowSeconds))
        {
            Evicted?.Invoke(IsEmpty ? "ttl_expired" : "max_retention_expired", 1, Math.Max(0, age * 1000));
            return;
        }

        string? cleanUid = string.IsNullOrWhiteSpace(utteranceId) ? null : utteranceId.Trim();
        _entries.Add(new UnactedVoiceFragment(trimmed, capturedAtUtc, cleanUid));
        if (speechOrder is not null && _entries.Count > 1)
        {
            var order = speechOrder.ToArray();
            _entries.Sort((a, b) => Array.IndexOf(order, a.UtteranceId).CompareTo(Array.IndexOf(order, b.UtteranceId)));
        }
        _lastActivityAtUtc = nowUtc;
        if (_entries.Count > MaxFragments)
        {
            double oldestMs = (nowUtc - _entries[0].CapturedAtUtc).TotalMilliseconds;
            _entries.RemoveAt(0);
            Evicted?.Invoke("capacity_limit", 1, oldestMs);
        }
    }

    public (string Prompt, int CoalescedCount, int DiscardedCount) ComposePrompt(
        string rawLatestVoice,
        DateTimeOffset nowUtc)
    {
        var full = ComposePromptWithLineage(rawLatestVoice, latestUtteranceId: null, nowUtc);
        return (full.Prompt, full.CoalescedCount, full.DiscardedCount);
    }

    public (string Prompt, int CoalescedCount, int DiscardedCount, IReadOnlyList<string> UtteranceIds) ComposePromptWithLineage(
        string rawLatestVoice,
        string? latestUtteranceId,
        DateTimeOffset nowUtc,
        bool allowCompoundRedirect = false)
    {
        PruneExpired(nowUtc);
        string latest = (rawLatestVoice ?? string.Empty).Trim();
        string? cleanLatestUid = string.IsNullOrWhiteSpace(latestUtteranceId) ? null : latestUtteranceId.Trim();

        bool isCancel = allowCompoundRedirect
            ? ActiveTurnBargeInGuard.IsStandaloneBrake(latest)
            : ActiveTurnBargeInGuard.IsExplicitCancelOrStopUtterance(latest);
        if (isCancel)
        {
            int discarded = ClearAndCount();
            return (latest, 0, discarded, cleanLatestUid is not null ? [cleanLatestUid] : []);
        }

        return FormatPrompt(_entries.Count, latest, cleanLatestUid);
    }

    internal (string Prompt, int CoalescedCount, int DiscardedCount, IReadOnlyList<string> UtteranceIds) ComposeRetainedPrompt()
    {
        var latest = _entries[^1];
        return FormatPrompt(_entries.Count - 1, latest.Text, latest.UtteranceId);
    }

    private (string Prompt, int CoalescedCount, int DiscardedCount, IReadOnlyList<string> UtteranceIds) FormatPrompt(
        int earlierCount, string latest, string? cleanLatestUid)
    {
        var ids = new List<string>(earlierCount + 1);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in _entries.Take(earlierCount))
        {
            if (!string.IsNullOrEmpty(entry.UtteranceId) && seen.Add(entry.UtteranceId))
                ids.Add(entry.UtteranceId);
        }
        if (!string.IsNullOrEmpty(cleanLatestUid) && seen.Add(cleanLatestUid))
            ids.Add(cleanLatestUid);

        if (earlierCount == 0)
            return (latest, 0, 0, ids);

        string earlier = string.Join(" | ", _entries.Take(earlierCount).Select(static e => e.Text));
        string prompt = $"[Earlier unexecuted voice]: {earlier}\n[Latest voice]: {latest}";
        return (prompt, earlierCount, 0, ids);
    }

    public UnactedVoiceFragment? PopLatestFragment(DateTimeOffset nowUtc)
    {
        PruneExpired(nowUtc);
        if (_entries.Count == 0)
            return null;
        UnactedVoiceFragment latest = _entries[^1];
        _entries.RemoveAt(_entries.Count - 1);
        if (IsEmpty)
            _lastActivityAtUtc = null;
        return latest;
    }

    public string? PopLatest(DateTimeOffset nowUtc) => PopLatestFragment(nowUtc)?.Text;

    internal int RetainNewerFragments(IReadOnlyCollection<string> newer)
    {
        int removed = _entries.RemoveAll(entry => entry.UtteranceId is null || !newer.Contains(entry.UtteranceId));
        if (IsEmpty)
            _lastActivityAtUtc = null;
        return removed;
    }

    internal int RemoveUtteranceIds(IReadOnlySet<string> consumedIds)
    {
        if (consumedIds.Count == 0 || _entries.Count == 0)
            return 0;
        int removed = _entries.RemoveAll(entry => entry.UtteranceId is not null && consumedIds.Contains(entry.UtteranceId));
        if (IsEmpty)
            _lastActivityAtUtc = null;
        return removed;
    }

    public void Clear()
    {
        _entries.Clear();
        _lastActivityAtUtc = null;
    }

    public int ClearAndCount()
    {
        int count = _entries.Count;
        Clear();
        return count;
    }
}
