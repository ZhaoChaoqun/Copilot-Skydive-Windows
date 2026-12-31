using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Skydive.Core;

/// <summary>
/// Two-buffer streaming partial transcript accumulator matching Azure Voice Live v1 semantics (PR #51):
/// <list type="bullet">
///   <item><c>conversation.item.input_audio_transcription.delta</c> appends committed text to <see cref="ConfirmedPrefix"/>
///     and clears the superseded <see cref="ProvisionalSuffix"/>.</item>
///   <item><c>conversation.item.input_audio_transcription.intermediate</c> replaces <see cref="ProvisionalSuffix"/> after
///     <see cref="ConfirmedPrefix"/>; an empty string (<c>""</c>) clears <see cref="ProvisionalSuffix"/> while retaining <see cref="ConfirmedPrefix"/>.</item>
///   <item><c>completed</c>, transcription failure, and turn/session resets clear both buffers.</item>
/// </list>
/// </summary>
public struct StreamingPartialTranscriptBuffer : IEquatable<StreamingPartialTranscriptBuffer>
{
    private string? _confirmedPrefix;
    private string? _provisionalSuffix;

    public string ConfirmedPrefix => _confirmedPrefix ?? string.Empty;
    public string ProvisionalSuffix => _provisionalSuffix ?? string.Empty;

    /// <summary>Combined live hypothesis (<c>ConfirmedPrefix + ProvisionalSuffix</c>).</summary>
    public string CombinedText => ConfirmedPrefix + ProvisionalSuffix;

    public bool IsEmpty => ConfirmedPrefix.Length == 0 && ProvisionalSuffix.Length == 0;

    /// <summary>
    /// Appends committed incremental <c>delta</c> text to <see cref="ConfirmedPrefix"/> and clears the
    /// superseded <see cref="ProvisionalSuffix"/> to prevent double-duplication.
    /// </summary>
    public string ApplyDelta(string delta)
    {
        _confirmedPrefix = ConfirmedPrefix + (delta ?? string.Empty);
        _provisionalSuffix = string.Empty;
        return CombinedText;
    }

    /// <summary>
    /// Replaces <see cref="ProvisionalSuffix"/> after <see cref="ConfirmedPrefix"/>.
    /// Passing <c>""</c> clears <see cref="ProvisionalSuffix"/> while preserving <see cref="ConfirmedPrefix"/>.
    /// </summary>
    public string ApplyIntermediate(string intermediate)
    {
        _provisionalSuffix = intermediate ?? string.Empty;
        return CombinedText;
    }

    /// <summary>Clears both <see cref="ConfirmedPrefix"/> and <see cref="ProvisionalSuffix"/>.</summary>
    public void Reset()
    {
        _confirmedPrefix = string.Empty;
        _provisionalSuffix = string.Empty;
    }

    public bool Equals(StreamingPartialTranscriptBuffer other) =>
        string.Equals(ConfirmedPrefix, other.ConfirmedPrefix, StringComparison.Ordinal) &&
        string.Equals(ProvisionalSuffix, other.ProvisionalSuffix, StringComparison.Ordinal);

    public override bool Equals(object? obj) =>
        obj is StreamingPartialTranscriptBuffer other && Equals(other);

    public override int GetHashCode() =>
        HashCode.Combine(ConfirmedPrefix, ProvisionalSuffix);

    public static bool operator ==(StreamingPartialTranscriptBuffer left, StreamingPartialTranscriptBuffer right) =>
        left.Equals(right);

    public static bool operator !=(StreamingPartialTranscriptBuffer left, StreamingPartialTranscriptBuffer right) =>
        !left.Equals(right);
}

/// <summary>
/// Thread-safe consumer-side coordinator for <see cref="StreamingPartialTranscriptBuffer"/> (aligned 1:1 with
/// macOS PR #51 <c>TerraVoiceDirectTransport</c> partial buffer state). Tracks <see cref="ActivePartialItemId"/>
/// and <see cref="IsVoiceSpeechActive"/> so an interleaved late <c>.completed</c> or <c>.error</c> from an older
/// utterance never wipes a newer utterance's in-progress partial transcript buffer.
/// </summary>
public sealed class VoicePartialTranscriptTracker
{
    private readonly object _gate = new();
    private StreamingPartialTranscriptBuffer _buffer;
    private string? _activePartialItemId;
    private bool _isVoiceSpeechActive;

    public StreamingPartialTranscriptBuffer CurrentBuffer
    {
        get
        {
            lock (_gate)
                return _buffer;
        }
    }

    public string? ActivePartialItemId
    {
        get
        {
            lock (_gate)
                return _activePartialItemId;
        }
    }

    public bool IsVoiceSpeechActive
    {
        get
        {
            lock (_gate)
                return _isVoiceSpeechActive;
        }
    }

    public void OnSpeechStarted()
    {
        lock (_gate)
        {
            _isVoiceSpeechActive = true;
            _buffer.Reset();
            _activePartialItemId = null;
        }
    }

    public void OnSpeechStopped()
    {
        lock (_gate)
            _isVoiceSpeechActive = false;
    }

    public string OnIntermediate(string text, string? itemId = null)
    {
        lock (_gate)
        {
            if (!string.IsNullOrWhiteSpace(itemId))
            {
                string trimmed = itemId.Trim();
                if (_activePartialItemId is not null &&
                    !string.Equals(_activePartialItemId, trimmed, StringComparison.Ordinal))
                {
                    _buffer.Reset();
                }
                _activePartialItemId = trimmed;
            }
            return _buffer.ApplyIntermediate(text);
        }
    }

    public string OnDelta(string text, string? itemId = null)
    {
        lock (_gate)
        {
            if (!string.IsNullOrWhiteSpace(itemId))
            {
                string trimmed = itemId.Trim();
                if (_activePartialItemId is not null &&
                    !string.Equals(_activePartialItemId, trimmed, StringComparison.Ordinal))
                {
                    _buffer.Reset();
                }
                _activePartialItemId = trimmed;
            }
            return _buffer.ApplyDelta(text);
        }
    }

    public bool OnCompleted(string? itemId = null)
    {
        lock (_gate)
        {
            if (!ShouldResetPartialBufferLocked(itemId))
                return false;
            _buffer.Reset();
            _activePartialItemId = null;
            return true;
        }
    }

    public bool OnError(string? itemId = null)
    {
        lock (_gate)
        {
            if (!ShouldResetPartialBufferLocked(itemId))
                return false;
            _buffer.Reset();
            _activePartialItemId = null;
            return true;
        }
    }

    public void Reset(bool clearSpeechActive = true)
    {
        lock (_gate)
        {
            _buffer.Reset();
            _activePartialItemId = null;
            if (clearSpeechActive)
                _isVoiceSpeechActive = false;
        }
    }

    private bool ShouldResetPartialBufferLocked(string? finishedItemId)
    {
        string? normalizedFinished = string.IsNullOrWhiteSpace(finishedItemId) ? null : finishedItemId.Trim();
        if (_activePartialItemId is { } activeId)
        {
            if (normalizedFinished is null)
                return !_isVoiceSpeechActive;
            return string.Equals(normalizedFinished, activeId, StringComparison.Ordinal);
        }
        return !_isVoiceSpeechActive;
    }
}

/// <summary>
/// Pure text-structural divergence classification under <see cref="PartialASRShadowEvaluator.StrictPromotionKey"/>
/// (logged as enum tag only, preserving zero-PII privacy boundaries, macOS PR #111).
/// </summary>
public enum PartialASRStrictDiffKind
{
    Identical,
    OuterWhitespace,
    TrailingPunctuation,
    InternalPunctuation,
    InternalWhitespace,
    CaseOnly,
    TailAppend,
    TailDelete,
    LexicalRewrite
}

public static class PartialASRStrictDiffKindExtensions
{
    public static string ToTelemetryTag(this PartialASRStrictDiffKind kind) => kind switch
    {
        PartialASRStrictDiffKind.Identical => "identical",
        PartialASRStrictDiffKind.OuterWhitespace => "outer_whitespace",
        PartialASRStrictDiffKind.TrailingPunctuation => "trailing_punctuation",
        PartialASRStrictDiffKind.InternalPunctuation => "internal_punctuation",
        PartialASRStrictDiffKind.InternalWhitespace => "internal_whitespace",
        PartialASRStrictDiffKind.CaseOnly => "case_only",
        PartialASRStrictDiffKind.TailAppend => "tail_append",
        PartialASRStrictDiffKind.TailDelete => "tail_delete",
        _ => "lexical_rewrite"
    };
}

/// <summary>
/// Monotonic timestamps and pre-commit partial ASR state captured for a single utterance
/// to evaluate zero-cost Shadow Mode partial speculation when the final transcript arrives (PR #48 + PR #111).
/// </summary>
public sealed record PartialASRShadowSnapshot(
    double? LastVoicedFrameAt = null,
    double? SmartTurnCommitAt = null,
    double? FirstStablePartialAt = null,
    string? PartialTranscript = null,
    bool StablePartialRevised = false,
    string? FirstStablePartial = null,
    string? StoppedLatestPartial = null,
    double? SpeechStartedAt = null,
    double? FirstPartialAt = null,
    int PartialRevisionCount = 0,
    double? FirstActionableClauseAt = null,
    string? ClausePrefixCandidate = null)
{
    public string? EffectiveFirstStablePartial =>
        FirstStablePartial ?? (FirstStablePartialAt.HasValue ? PartialTranscript : null);

    public string? EffectiveStoppedLatestPartial =>
        StoppedLatestPartial ?? PartialTranscript;

    public PartialASRShadowSnapshot WithCommitTimestamp(double commitAt) =>
        this with { SmartTurnCommitAt = commitAt };
}

/// <summary>
/// Phase 0A continuous mid-utterance partial clause timeline emitted as <c>"voice.partial_clause_timeline"</c>
/// (aligned 1:1 with macOS PR #137 / #172 / #190 <c>PartialClauseTimelineEvaluation</c>).
/// </summary>
public sealed record PartialClauseTimelineEvaluation(
    int PartialRevisionCount,
    double? FirstPartialAt,
    double? FirstActionableClauseAt,
    double? FirstActionablePrefixBeforeAcousticEosMs,
    double? FirstActionablePrefixBeforeCommitMs,
    double? FirstActionablePrefixBeforeEosMs,
    double? UtteranceDurationMs,
    string? ClausePrefixCandidate,
    int ClausePrefixChars,
    bool ClausePrefixMatchedFinal,
    bool HadStablePartial);

/// <summary>
/// Deterministic Shadow Mode evaluation metrics emitted as <c>"voice.partial_shadow_eval"</c>
/// when a <c>completed</c> final transcript arrives (PR #48 + PR #111 dual-candidate strict Shadow).
/// </summary>
public sealed record PartialASRShadowEvaluation(
    double? CommitToFinalMs,
    double? LastVoicedToFinalMs,
    bool HadStablePartial,
    bool StablePartialRevised,
    bool ExactMatch,
    bool PrefixMatch,
    double SpeculativeLeadMs,
    bool HadStoppedPartial = false,
    bool StableStrictMatch = false,
    bool StoppedStrictMatch = false,
    PartialASRStrictDiffKind? StableStrictDiffKind = null,
    PartialASRStrictDiffKind? StoppedStrictDiffKind = null,
    PartialASRStrictDiffKind? StrictDiffKind = null,
    int FirstStablePartialChars = 0,
    int StoppedLatestPartialChars = 0,
    int FinalChars = 0);

/// <summary>
/// Pure, deterministic text normalization and Shadow Mode evaluation helpers for Partial ASR speculation
/// (aligned 1:1 with macOS PR #48 <c>PartialASRShadowEvaluator</c>).
/// </summary>
public static class PartialASRShadowEvaluator
{
    /// <summary>Minimum unchanged duration (ms) during trailing silence required for a partial hypothesis to be considered stable.</summary>
    public const double StablePartialMinDurationMs = 160.0;

    /// <summary>
    /// Minimum normalized longest-common-prefix ratio (<c>commonPrefix / max(partial.Length, final.Length)</c>)
    /// treated as a prefix match when <c>final</c> does not literally start with <c>partial</c>.
    /// </summary>
    public const double PrefixMatchMinRatio = 0.80;

    private static bool IsTrailingSentencePunctuation(char ch) =>
        ch is '。' or '.' or ',' or '，' or '!' or '！' or '?' or '？';

    private static readonly char[] ClauseBoundaryTrimChars = [' ', '\t', '\r', '\n', ',', '，', '、', '.', '。', ';', '；', ':', '：'];
    private static readonly string[] ChineseClauseConnectors = ["然后", "并且", "顺便", "接着", "再帮我", "再把", "帮我", "再", "并", "给", "把"];
    private static readonly string[] EnglishClauseConnectors = [" and then ", " then ", " and "];

    /// <summary>
    /// Extracts an actionable leading clause prefix from a continuous mid-utterance partial
    /// based on explicit ZH/EN multi-clause connectors (macOS PR #137 / #172 <c>extractActionableClausePrefix</c>).
    /// Never extracts prefixes from negation/cancel/brake utterances.
    /// </summary>
    public static string? ExtractActionableClausePrefix(string? text)
    {
        string trimmed = (text ?? string.Empty).Trim();
        if (trimmed.Length == 0 ||
            IsCorrectionTail(trimmed) ||
            ActiveTurnBargeInGuard.StartsWithBrakeClause(trimmed, ActiveTurnBargeInGuard.NormalizeSegments(trimmed)))
        {
            return null;
        }

        for (int i = 0; i < ChineseClauseConnectors.Length; i++)
        {
            string connector = ChineseClauseConnectors[i];
            int idx = trimmed.IndexOf(connector, StringComparison.Ordinal);
            if (idx > 0)
            {
                string prefix = trimmed[..idx].Trim(ClauseBoundaryTrimChars);
                string after = trimmed[(idx + connector.Length)..].Trim(ClauseBoundaryTrimChars);
                if (prefix.Length >= 4 && (after.Length > 0 || connector.Length >= 2))
                    return prefix;
            }
        }

        string lower = trimmed.ToLowerInvariant();
        for (int i = 0; i < EnglishClauseConnectors.Length; i++)
        {
            string connector = EnglishClauseConnectors[i];
            int idx = lower.IndexOf(connector, StringComparison.Ordinal);
            if (idx > 0 && idx <= trimmed.Length)
            {
                string prefix = trimmed[..idx].Trim(ClauseBoundaryTrimChars);
                int wordCount = prefix.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length;
                if (wordCount >= 2)
                    return prefix;
            }
        }

        return null;
    }

    /// <summary>
    /// Evaluates Phase 0A continuous mid-utterance partial timeline metrics without requiring trailing silence,
    /// separating true acoustic EOS lead (<c>LastVoicedFrameAt</c>) from commit-boundary lead (<c>SmartTurnCommitAt</c>)
    /// (aligned 1:1 with macOS PR #137 / #172 / #190 <c>evaluateClauseTimeline</c>).
    /// </summary>
    public static PartialClauseTimelineEvaluation EvaluateClauseTimeline(
        PartialASRShadowSnapshot snapshot,
        string finalTranscript,
        double finalReceivedAt)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        double? acousticEosAt = snapshot.LastVoicedFrameAt;
        double? commitEosAt = snapshot.SmartTurnCommitAt;
        double durationEndAt = acousticEosAt ?? commitEosAt ?? finalReceivedAt;
        double? startAt = snapshot.SpeechStartedAt ?? snapshot.FirstPartialAt;
        double? utteranceDurationMs = startAt.HasValue
            ? Math.Max(0.0, (durationEndAt - startAt.Value) * 1000.0)
            : null;

        double? acousticLeadMs = snapshot.FirstActionableClauseAt.HasValue && acousticEosAt.HasValue
            ? Math.Max(0.0, (acousticEosAt.Value - snapshot.FirstActionableClauseAt.Value) * 1000.0)
            : null;
        double? commitLeadMs = snapshot.FirstActionableClauseAt.HasValue && commitEosAt.HasValue
            ? Math.Max(0.0, (commitEosAt.Value - snapshot.FirstActionableClauseAt.Value) * 1000.0)
            : null;
        double? summaryLeadMs = acousticLeadMs ?? commitLeadMs ?? (snapshot.FirstActionableClauseAt.HasValue
            ? Math.Max(0.0, (finalReceivedAt - snapshot.FirstActionableClauseAt.Value) * 1000.0)
            : null);

        string? candidateTrimmed = string.IsNullOrWhiteSpace(snapshot.ClausePrefixCandidate)
            ? null
            : snapshot.ClausePrefixCandidate.Trim();
        string normFinal = Normalize(finalTranscript);
        string normCandidate = candidateTrimmed is not null ? Normalize(candidateTrimmed) : string.Empty;
        bool matchedFinal = normCandidate.Length > 0 && normFinal.Length > 0 && normFinal.StartsWith(normCandidate, StringComparison.Ordinal);
        bool hadStablePartial = snapshot.FirstStablePartialAt.HasValue &&
                                !string.IsNullOrWhiteSpace(snapshot.EffectiveFirstStablePartial);

        return new PartialClauseTimelineEvaluation(
            PartialRevisionCount: Math.Max(0, snapshot.PartialRevisionCount),
            FirstPartialAt: snapshot.FirstPartialAt,
            FirstActionableClauseAt: snapshot.FirstActionableClauseAt,
            FirstActionablePrefixBeforeAcousticEosMs: acousticLeadMs,
            FirstActionablePrefixBeforeCommitMs: commitLeadMs,
            FirstActionablePrefixBeforeEosMs: summaryLeadMs,
            UtteranceDurationMs: utteranceDurationMs,
            ClausePrefixCandidate: candidateTrimmed,
            ClausePrefixChars: candidateTrimmed?.Length ?? 0,
            ClausePrefixMatchedFinal: matchedFinal,
            HadStablePartial: hadStablePartial);
    }

    /// <summary>
    /// Strict text canonicalizer for TTFT-4 speculative promotion gating (PR #53).
    /// ONLY trims leading/trailing whitespace and trailing sentence-end punctuation
    /// (<c>。</c>, <c>.</c>, <c>,</c>, <c>，</c>, <c>!</c>, <c>！</c>, <c>?</c>, <c>？</c>), preserving all
    /// internal punctuation, symbols, and letter case verbatim (so <c>"输入 A/B"</c> != <c>"输入 A.B"</c>,
    /// <c>"输入 1.5"</c> != <c>"输入 1/5"</c>, and <c>"type Hello"</c> != <c>"type HELLO!"</c>).
    /// </summary>
    public static string StrictPromotionKey(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return string.Empty;

        string s = text.Trim();
        int end = s.Length;
        while (end > 0 && (IsTrailingSentencePunctuation(s[end - 1]) || char.IsWhiteSpace(s[end - 1])))
            end--;
        return end == s.Length ? s : s[..end];
    }

    /// <summary>
    /// Returns <c>true</c> iff <paramref name="partial"/> and <paramref name="final"/> are strictly equivalent
    /// for speculative promotion (non-empty and identical after trimming surrounding whitespace and trailing
    /// sentence-end punctuation only).
    /// </summary>
    public static bool MatchesForSpeculativePromotion(string? partial, string? final)
    {
        string lhs = StrictPromotionKey(partial);
        string rhs = StrictPromotionKey(final);
        return lhs.Length > 0 && string.Equals(lhs, rhs, StringComparison.Ordinal);
    }

    /// <summary>
    /// Classifies the pure text-structural divergence between <paramref name="partial"/> and <paramref name="final"/>
    /// under <see cref="StrictPromotionKey"/> (macOS PR #111). Returns <c>null</c> whenever either strict key is empty,
    /// guaranteeing <see cref="MatchesForSpeculativePromotion"/> is <c>true</c> iff the kind is
    /// <see cref="PartialASRStrictDiffKind.Identical"/>, <see cref="PartialASRStrictDiffKind.OuterWhitespace"/>,
    /// or <see cref="PartialASRStrictDiffKind.TrailingPunctuation"/>.
    /// </summary>
    public static PartialASRStrictDiffKind? ClassifyStrictDiff(string? partial, string? final)
    {
        if (partial is null || final is null)
            return null;

        string pKey = StrictPromotionKey(partial);
        string fKey = StrictPromotionKey(final);
        if (pKey.Length == 0 || fKey.Length == 0)
            return null;

        if (string.Equals(partial, final, StringComparison.Ordinal))
            return PartialASRStrictDiffKind.Identical;
        if (string.Equals(partial.Trim(), final.Trim(), StringComparison.Ordinal))
            return PartialASRStrictDiffKind.OuterWhitespace;
        if (string.Equals(pKey, fKey, StringComparison.Ordinal))
            return PartialASRStrictDiffKind.TrailingPunctuation;

        string pLower = pKey.ToLowerInvariant();
        string fLower = fKey.ToLowerInvariant();
        if (string.Equals(pLower, fLower, StringComparison.Ordinal))
            return PartialASRStrictDiffKind.CaseOnly;
        if (string.Equals(StripWhitespace(pLower), StripWhitespace(fLower), StringComparison.Ordinal))
            return PartialASRStrictDiffKind.InternalWhitespace;
        if (string.Equals(StripSeparators(pLower), StripSeparators(fLower), StringComparison.Ordinal))
            return PartialASRStrictDiffKind.InternalPunctuation;
        if (fLower.StartsWith(pLower, StringComparison.Ordinal) && fLower.Length > pLower.Length)
            return PartialASRStrictDiffKind.TailAppend;
        if (pLower.StartsWith(fLower, StringComparison.Ordinal) && pLower.Length > fLower.Length)
            return PartialASRStrictDiffKind.TailDelete;
        return PartialASRStrictDiffKind.LexicalRewrite;
    }

    // This classification is only for cooldown accounting. Promotion still requires exact strict keys.
    internal static PartialASRStrictDiffKind ClassifySpeculativeMismatch(string partial, string final)
    {
        var kind = ClassifyStrictDiff(partial, final) ?? PartialASRStrictDiffKind.LexicalRewrite;
        if (kind is not (PartialASRStrictDiffKind.TailAppend or PartialASRStrictDiffKind.LexicalRewrite))
            return kind;

        string prefix = StrictPromotionKey(partial).ToLowerInvariant();
        string transcript = StrictPromotionKey(final).ToLowerInvariant();
        if (prefix.Length == 0)
            return PartialASRStrictDiffKind.LexicalRewrite;

        // ASR can insert spaces between CJK and Latin tokens. Keep the tail's original word boundaries.
        int offset = 0;
        foreach (char ch in prefix)
        {
            if (char.IsWhiteSpace(ch))
                continue;
            while (offset < transcript.Length && char.IsWhiteSpace(transcript[offset]))
                offset++;
            if (offset == transcript.Length || transcript[offset++] != ch)
                return kind;
        }
        if (offset == transcript.Length)
            return kind;

        return IsCorrectionTail(transcript[offset..])
            ? PartialASRStrictDiffKind.LexicalRewrite
            : PartialASRStrictDiffKind.TailAppend;
    }

    private static readonly Regex LeadingSpokenLeadInRegex = new(
        @"^(?:(?:(?:嗯|呃|啊|那个|um|uh)[，,、\s]+)*)(?:我们(?!的)|我(?!的|们)|帮我|请(?!问)|(?:hey|please|let's)(?=[\s,，、]))[，,、\s]*",
        RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant);

    /// <summary>
    /// 0 ms case-preserving leading speaker-subject / polite lead-in stripper aligned with macOS PR #184
    /// (e.g. <c>"我们打开 teams 。"</c> -> <c>"打开 teams 。"</c>; strictly rejects <c>"我的"</c>, <c>"我们的"</c>,
    /// <c>"请问"</c>, and standalone fillers). Used ONLY for Early-Planner continuation/mismatch classification —
    /// NEVER relaxes <see cref="StrictPromotionKey"/> or <see cref="MatchesForSpeculativePromotion"/>.
    /// </summary>
    public static string StripLeadingSpokenLeadIns(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return string.Empty;

        string current = text.Trim();
        while (current.Length > 0)
        {
            Match m = LeadingSpokenLeadInRegex.Match(current);
            if (!m.Success || m.Index != 0 || m.Length <= 0)
                break;
            string next = current[m.Length..].Trim();
            if (string.Equals(next, current, StringComparison.Ordinal))
                break;
            current = next;
        }
        return current;
    }

    /// <summary>
    /// Returns <see langword="true"/> when <paramref name="text"/> begins with <paramref name="prefix"/>
    /// (ordinal, case-preserving) on a valid token/character boundary — preventing partial ASCII/numeric
    /// word collisions such as <c>"Ann"</c> matching <c>"Anna"</c> or <c>"1"</c> matching <c>"1.5"</c>.
    /// </summary>
    public static bool HasBoundaryAlignedPrefix(string? text, string? prefix)
    {
        if (string.IsNullOrEmpty(text) || string.IsNullOrEmpty(prefix) || !text.StartsWith(prefix, StringComparison.Ordinal))
            return false;
        if (text.Length == prefix.Length)
            return true;

        char lastPrefix = prefix[^1];
        char nextChar = text[prefix.Length];
        if (char.IsAsciiLetter(lastPrefix) && (char.IsAsciiLetterOrDigit(nextChar) || nextChar is '\'' or '_'))
            return false;
        if (char.IsAsciiDigit(lastPrefix) && (char.IsAsciiLetterOrDigit(nextChar) || nextChar is '.' or '/'))
            return false;
        return true;
    }

    /// <summary>
    /// Early-Planner mismatch classifier (macOS PR #184 + Codex R1 P2 #3/#4):
    /// uniformly enforces ordinal case-preserving, boundary-aligned prefix matching and leading-conjunction-aware
    /// correction-tail rejection across BOTH unstripped and 0 ms spoken-lead-in-stripped bodies!
    /// Never relaxes <see cref="StrictPromotionKey"/> or <see cref="MatchesForSpeculativePromotion"/>.
    /// </summary>
    internal static PartialASRStrictDiffKind ClassifyEarlyPlannerMismatch(string partial, string final)
    {
        PartialASRStrictDiffKind strictKind = ClassifySpeculativeMismatch(partial, final);
        if (strictKind is not (PartialASRStrictDiffKind.TailAppend or PartialASRStrictDiffKind.LexicalRewrite))
            return strictKind;

        string pKey = StrictPromotionKey(partial);
        string fKey = StrictPromotionKey(final);
        if (pKey.Length == 0 || fKey.Length == 0)
            return PartialASRStrictDiffKind.LexicalRewrite;

        if (IsCasePreservingBoundaryAlignedAdditiveTail(fKey, pKey))
            return PartialASRStrictDiffKind.TailAppend;

        string strippedP = StrictPromotionKey(StripLeadingSpokenLeadIns(pKey));
        string strippedF = StrictPromotionKey(StripLeadingSpokenLeadIns(fKey));
        if ((strippedP != pKey || strippedF != fKey) &&
            strippedP.Length > 0 && strippedF.Length > 0 &&
            IsCasePreservingBoundaryAlignedAdditiveTail(strippedF, strippedP))
        {
            return PartialASRStrictDiffKind.TailAppend;
        }

        return PartialASRStrictDiffKind.LexicalRewrite;
    }

    private static bool IsCasePreservingBoundaryAlignedAdditiveTail(string finalText, string prefixText)
    {
        if (HasBoundaryAlignedPrefix(finalText, prefixText) && finalText.Length > prefixText.Length)
        {
            string rawTail = finalText[prefixText.Length..];
            if (!string.IsNullOrWhiteSpace(rawTail) && !IsCorrectionTail(rawTail))
                return true;
            return false;
        }

        if (TryMatchCasePreservingWhitespaceInsensitivePrefix(finalText, prefixText, out string? wsTail) &&
            !string.IsNullOrWhiteSpace(wsTail) &&
            !IsCorrectionTail(wsTail))
        {
            return true;
        }

        return false;
    }

    private static bool TryMatchCasePreservingWhitespaceInsensitivePrefix(string text, string prefix, out string? tail)
    {
        tail = null;
        int offset = 0;
        char lastPrefixChar = '\0';
        foreach (char ch in prefix)
        {
            if (char.IsWhiteSpace(ch))
                continue;
            while (offset < text.Length && char.IsWhiteSpace(text[offset]))
                offset++;
            if (offset == text.Length || text[offset] != ch)
                return false;
            lastPrefixChar = ch;
            offset++;
        }
        if (offset >= text.Length)
            return false;

        char nextChar = text[offset];
        if (char.IsAsciiLetter(lastPrefixChar) && (char.IsAsciiLetterOrDigit(nextChar) || nextChar is '\'' or '_'))
            return false;
        if (char.IsAsciiDigit(lastPrefixChar) && (char.IsAsciiLetterOrDigit(nextChar) || nextChar is '.' or '/'))
            return false;

        // Preserve leading whitespace so conjunction splitters (" and ", " then ", " but ") match at start of tail!
        string rawTail = text[offset..];
        if (string.IsNullOrWhiteSpace(rawTail))
            return false;
        tail = rawTail;
        return true;
    }

    private static readonly Regex QuotedSpeech = new(
        "\"[^\"]*\"|“[^”]*”|「[^」]*」|『[^』]*』|‘[^’]*’", RegexOptions.NonBacktracking);
    private static readonly string[] CorrectionClauses =
        [",", "，", "。", ".", ";", "；", "!", "！", "?", "？", "然后", "接着", " and ", " then ", " but "];
    private static readonly string[] CorrectionMarkersZh =
        ["算了", "别开", "别打开", "别启动", "不要开", "不要打开", "不要启动", "不用开", "不用打开", "不用了",
         "别发", "不要发", "别点", "不要点", "别删", "不要删", "不对", "改成", "改为"];
    private static readonly string[] CorrectionMarkersEn =
        [" never mind ", " nevermind ", " forget it ", " scratch that ", " cancel that ", " cancel it ", " abort it ",
         " abort that ", " dont open ", " do not open ", " dont launch ", " do not launch ", " dont start ",
         " do not start ", " dont send ", " do not send ", " stop opening ", " stop launching "];

    internal static bool IsCorrectionTail(string tail)
    {
        // A quoted example or a search object mentioning "don't open" is not a directive.
        // Pad with a leading space and lowercase ONLY the correction-check copy so uppercase English conjunctions
        // ("AND cancel that", "BUT forget it") split cleanly without relaxing prefix body casing (Codex R2 P2 #2)!
        string instructions = (" " + QuotedSpeech.Replace(tail, " ")).ToLowerInvariant();
        foreach (string clause in instructions.Split(CorrectionClauses, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var segments = ActiveTurnBargeInGuard.NormalizeSegments(clause);
            if (ActiveTurnBargeInGuard.IsStandaloneBrake(segments))
                return true;
            string compact = string.Concat(segments);
            string words = $" {string.Join(' ', segments)} ";
            if (CorrectionMarkersZh.Any(marker => compact.StartsWith(marker, StringComparison.Ordinal)) ||
                CorrectionMarkersEn.Any(marker => words.StartsWith(marker, StringComparison.Ordinal)))
                return true;
        }
        return false;
    }

    private static string StripWhitespace(string text)
    {
        var sb = new StringBuilder(text.Length);
        foreach (Rune r in text.EnumerateRunes())
        {
            if (!Rune.IsWhiteSpace(r))
                sb.Append(r);
        }
        return sb.ToString();
    }

    private static string StripSeparators(string text)
    {
        var sb = new StringBuilder(text.Length);
        foreach (Rune r in text.EnumerateRunes())
        {
            if (!IsSeparatorRune(r))
                sb.Append(r);
        }
        return sb.ToString();
    }

    /// <summary>
    /// Normalizes transcripts for bilingual (EN/ZH) partial-vs-final matching:
    /// lowercases, strips apostrophes and punctuation (while preserving math/code symbols <c>+</c>, <c>-</c>, <c>$</c>, <c>%</c>, <c>#</c>),
    /// collapses whitespace, and joins space-delimited scripts with a single ASCII space while joining CJK cleanly.
    /// </summary>
    public static string Normalize(string text)
    {
        if (string.IsNullOrEmpty(text))
            return string.Empty;

        string lowered = text.ToLowerInvariant()
            .Replace("'", string.Empty, StringComparison.Ordinal)
            .Replace("\u2019", string.Empty, StringComparison.Ordinal);

        var segments = new List<string>();
        var current = new StringBuilder();

        foreach (Rune rune in lowered.EnumerateRunes())
        {
            if (IsSeparatorRune(rune))
            {
                if (current.Length > 0)
                {
                    segments.Add(current.ToString());
                    current.Clear();
                }
            }
            else
            {
                current.Append(rune);
            }
        }

        if (current.Length > 0)
            segments.Add(current.ToString());

        if (segments.Count == 0)
            return string.Empty;

        var result = new StringBuilder(segments[0]);
        for (int i = 1; i < segments.Count; i++)
        {
            string prev = segments[i - 1];
            string next = segments[i];
            if (TryGetLastRune(prev, out Rune prevLast) &&
                TryGetFirstRune(next, out Rune nextFirst) &&
                !IsNoSpaceScriptRune(prevLast) &&
                !IsNoSpaceScriptRune(nextFirst))
            {
                result.Append(' ');
            }
            result.Append(next);
        }

        return result.ToString();
    }

    /// <summary>
    /// Evaluates match accuracy and monotonic stage latencies between a pre-commit/at-commit partial snapshot
    /// and the authoritative <c>completed</c> final transcript.
    /// </summary>
    public static PartialASRShadowEvaluation Evaluate(
        PartialASRShadowSnapshot snapshot,
        string finalTranscript,
        double finalReceivedAt)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        double? commitToFinalMs = snapshot.SmartTurnCommitAt is { } commitAt
            ? Math.Max(0.0, (finalReceivedAt - commitAt) * 1000.0)
            : null;
        double? lastVoicedToFinalMs = snapshot.LastVoicedFrameAt is { } voicedAt
            ? Math.Max(0.0, (finalReceivedAt - voicedAt) * 1000.0)
            : null;

        string normFinal = Normalize(finalTranscript ?? string.Empty);
        string normPartial = snapshot.PartialTranscript is not null ? Normalize(snapshot.PartialTranscript) : string.Empty;
        bool hasNonEmptyPartial = normPartial.Length > 0;
        bool hadStablePartial = hasNonEmptyPartial && snapshot.FirstStablePartialAt.HasValue;
        bool stablePartialRevised = hadStablePartial && snapshot.StablePartialRevised;

        bool exactMatch;
        bool prefixMatch;
        if (hasNonEmptyPartial && normFinal.Length > 0)
        {
            exactMatch = string.Equals(normPartial, normFinal, StringComparison.Ordinal);
            if (normFinal.StartsWith(normPartial, StringComparison.Ordinal))
            {
                prefixMatch = true;
            }
            else
            {
                var partialElements = EnumerateTextElements(normPartial);
                var finalElements = EnumerateTextElements(normFinal);
                int minLen = Math.Min(partialElements.Count, finalElements.Count);
                int commonPrefix = 0;
                while (commonPrefix < minLen &&
                       string.Equals(partialElements[commonPrefix], finalElements[commonPrefix], StringComparison.Ordinal))
                {
                    commonPrefix++;
                }
                int maxLen = Math.Max(partialElements.Count, finalElements.Count);
                double ratio = maxLen > 0 ? (double)commonPrefix / maxLen : 0.0;
                prefixMatch = ratio + 1e-9 >= PrefixMatchMinRatio;
            }
        }
        else
        {
            exactMatch = false;
            prefixMatch = false;
        }

        double speculativeLeadMs;
        if (hadStablePartial && snapshot.FirstStablePartialAt is { } stableAt)
        {
            speculativeLeadMs = Math.Max(0.0, (finalReceivedAt - stableAt) * 1000.0);
        }
        else if (hasNonEmptyPartial && snapshot.SmartTurnCommitAt is { } cAt)
        {
            speculativeLeadMs = Math.Max(0.0, (finalReceivedAt - cAt) * 1000.0);
        }
        else
        {
            speculativeLeadMs = 0.0;
        }

        string? effectiveStable = snapshot.EffectiveFirstStablePartial;
        string? effectiveStopped = snapshot.EffectiveStoppedLatestPartial;
        string stableTrimmed = (effectiveStable ?? string.Empty).Trim();
        string stoppedTrimmed = (effectiveStopped ?? string.Empty).Trim();
        string finalTrimmed = (finalTranscript ?? string.Empty).Trim();
        PartialASRStrictDiffKind? stableDiff = effectiveStable is not null ? ClassifyStrictDiff(effectiveStable, finalTranscript) : null;
        PartialASRStrictDiffKind? stoppedDiff = effectiveStopped is not null ? ClassifyStrictDiff(effectiveStopped, finalTranscript) : null;

        return new PartialASRShadowEvaluation(
            CommitToFinalMs: commitToFinalMs,
            LastVoicedToFinalMs: lastVoicedToFinalMs,
            HadStablePartial: hadStablePartial,
            StablePartialRevised: stablePartialRevised,
            ExactMatch: exactMatch,
            PrefixMatch: prefixMatch,
            SpeculativeLeadMs: speculativeLeadMs,
            HadStoppedPartial: stoppedTrimmed.Length > 0,
            StableStrictMatch: effectiveStable is not null && MatchesForSpeculativePromotion(effectiveStable, finalTranscript),
            StoppedStrictMatch: effectiveStopped is not null && MatchesForSpeculativePromotion(effectiveStopped, finalTranscript),
            StableStrictDiffKind: stableDiff,
            StoppedStrictDiffKind: stoppedDiff,
            StrictDiffKind: stoppedDiff ?? stableDiff,
            FirstStablePartialChars: stableTrimmed.Length,
            StoppedLatestPartialChars: stoppedTrimmed.Length,
            FinalChars: finalTrimmed.Length);
    }

    private static bool IsPreservedMathOrCodeSymbol(Rune rune) =>
        rune.Value is '+' or '-' or '$' or '%' or '#';

    private static bool IsSeparatorRune(Rune rune)
    {
        if (IsPreservedMathOrCodeSymbol(rune))
            return false;
        return Rune.IsWhiteSpace(rune) || Rune.IsPunctuation(rune);
    }

    private static bool TryGetFirstRune(string text, out Rune rune)
    {
        foreach (Rune r in text.EnumerateRunes())
        {
            rune = r;
            return true;
        }
        rune = default;
        return false;
    }

    private static bool TryGetLastRune(string text, out Rune rune)
    {
        bool found = false;
        Rune last = default;
        foreach (Rune r in text.EnumerateRunes())
        {
            last = r;
            found = true;
        }
        rune = last;
        return found;
    }

    private static List<string> EnumerateTextElements(string text)
    {
        var list = new List<string>(text.Length);
        var enumerator = StringInfo.GetTextElementEnumerator(text);
        while (enumerator.MoveNext())
            list.Add(enumerator.GetTextElement());
        return list;
    }

    private static bool IsNoSpaceScriptRune(Rune rune)
    {
        int v = rune.Value;
        return (v >= 0x3040 && v <= 0x30FF) ||   // Hiragana & Katakana
               (v >= 0x3400 && v <= 0x4DBF) ||   // CJK Unified Ideographs Extension A
               (v >= 0x4E00 && v <= 0x9FFF) ||   // CJK Unified Ideographs
               (v >= 0xF900 && v <= 0xFAFF) ||   // CJK Compatibility Ideographs
               (v >= 0xFF66 && v <= 0xFF9F) ||   // Halfwidth Katakana
               (v >= 0x20000 && v <= 0x2FA1F);   // CJK Extensions B..F & Compatibility Supplement
    }
}
