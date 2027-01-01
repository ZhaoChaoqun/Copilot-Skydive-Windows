using System.Text;

namespace Skydive.Core;

/// <summary>
/// Single unified ASR transcript pipeline flattening live partials (<c>delta</c>/<c>intermediate</c>)
/// and authoritative Finals (<c>completed</c>) into one continuous stream (aligned 1:1 with macOS PR #190
/// <c>TranscriptFeed</c>).
/// </summary>
public sealed class TranscriptFeed
{
    public const double DefaultTtlSeconds = 12.0;
    public const int DefaultMaxSegments = 4;

    public sealed record Segment(string? UtteranceId, string Text, double CommittedAtMonotonic, long SegmentKey = 0);

    public readonly record struct ConsumedSnapshot(
        string Text,
        IReadOnlyList<string> UtteranceIds,
        bool SpeechConfirmed,
        IReadOnlyList<SingleTrackPlan.GoalSegment> Segments);

    private readonly List<Segment> _committedSegments = [];
    private long _nextSegmentKey;
    private long _livePartialSegmentKey;

    public double TtlSeconds { get; }
    public int MaxSegments { get; }
    public IReadOnlyList<Segment> CommittedSegments => _committedSegments;
    public string LivePartialText { get; private set; } = string.Empty;
    public string? ActiveUtteranceId { get; private set; }
    public bool SpeechConfirmed { get; private set; }
    public double? LastActivityAtMonotonic { get; private set; }
    public ulong Revision { get; private set; }
    public ulong LastEvaluatedRevision { get; private set; }

    public TranscriptFeed(double ttlSeconds = DefaultTtlSeconds, int maxSegments = DefaultMaxSegments)
    {
        TtlSeconds = double.IsFinite(ttlSeconds) && ttlSeconds > 0.0 ? ttlSeconds : DefaultTtlSeconds;
        MaxSegments = Math.Max(1, maxSegments);
    }

    public bool IsEmpty => _committedSegments.Count == 0 && LivePartialText.Length == 0;

    /// <summary>Unified authoritative text visible to the 5-class semantic router and single-track planner.</summary>
    public string Text
    {
        get
        {
            if (_committedSegments.Count == 0)
                return LivePartialText;
            var parts = new List<string>(_committedSegments.Count + (LivePartialText.Length > 0 ? 1 : 0));
            for (int i = 0; i < _committedSegments.Count; i++)
                parts.Add(_committedSegments[i].Text);
            if (LivePartialText.Length > 0)
                parts.Add(LivePartialText);
            return PersistentVoiceClient.JoinContinuationSegments(parts);
        }
    }

    /// <summary>Ordered unique non-empty utterance IDs contributing to the current pending feed.</summary>
    public IReadOnlyList<string> UtteranceIds
    {
        get
        {
            var ids = new List<string>(_committedSegments.Count + 1);
            for (int i = 0; i < _committedSegments.Count; i++)
            {
                string? uid = _committedSegments[i].UtteranceId;
                if (!string.IsNullOrEmpty(uid) && !ids.Contains(uid, StringComparer.Ordinal))
                    ids.Add(uid);
            }
            if (!string.IsNullOrEmpty(ActiveUtteranceId) && !ids.Contains(ActiveUtteranceId, StringComparer.Ordinal))
                ids.Add(ActiveUtteranceId);
            return ids;
        }
    }

    /// <summary>Current ordered segments (<see cref="CommittedSegments"/> + live unconfirmed partial) for lossless transfer into <see cref="SingleTrackPlan"/>.</summary>
    public IReadOnlyList<SingleTrackPlan.GoalSegment> GoalSegments
    {
        get
        {
            var result = new List<SingleTrackPlan.GoalSegment>(_committedSegments.Count + (LivePartialText.Length > 0 ? 1 : 0));
            for (int i = 0; i < _committedSegments.Count; i++)
            {
                Segment seg = _committedSegments[i];
                result.Add(new SingleTrackPlan.GoalSegment(seg.UtteranceId, seg.Text, speechConfirmed: true));
            }
            if (LivePartialText.Length > 0)
            {
                if (!string.IsNullOrEmpty(ActiveUtteranceId))
                {
                    int existingIdx = result.FindIndex(s => string.Equals(s.UtteranceId, ActiveUtteranceId, StringComparison.Ordinal));
                    var liveSeg = new SingleTrackPlan.GoalSegment(ActiveUtteranceId, LivePartialText, speechConfirmed: false);
                    if (existingIdx >= 0)
                        result[existingIdx] = liveSeg;
                    else
                        result.Add(liveSeg);
                }
                else
                {
                    result.Add(new SingleTrackPlan.GoalSegment(null, LivePartialText, speechConfirmed: false));
                }
            }
            return result;
        }
    }

    /// <summary>Evicts stale <c>.wait</c> segments whose monotonic inactivity exceeds <see cref="TtlSeconds"/>.</summary>
    public void PruneExpired(double now)
    {
        if (LastActivityAtMonotonic is not { } lastAt)
            return;

        double age = now - lastAt;
        if (!double.IsFinite(age) || age < 0.0 || age > TtlSeconds)
        {
            bool hadContent = _committedSegments.Count > 0;
            _committedSegments.Clear();
            if (LivePartialText.Length == 0)
            {
                SpeechConfirmed = false;
                ActiveUtteranceId = null;
                LastActivityAtMonotonic = null;
            }
            if (hadContent)
                Revision = unchecked(Revision + 1);
        }
    }

    /// <summary>
    /// Feeds a live ASR partial into the unified feed, keeping <see cref="SpeechConfirmed"/> <c>false</c>.
    /// When <paramref name="singleUtteranceOnly"/> is <c>true</c> (Confirm Gate), clears any prior distinct UID's
    /// segments so separate utterances can NEVER stitch together into a synthetic approval phrase.
    /// </summary>
    public bool IngestPartial(string? rawText, string? utteranceId, double now, bool singleUtteranceOnly = false)
    {
        string trimmed = (rawText ?? string.Empty).Trim();
        if (trimmed.Length == 0 || !double.IsFinite(now))
            return false;

        PruneExpired(now);
        string? normalizedUid = string.IsNullOrEmpty(utteranceId) ? null : utteranceId;
        string previousText = Text;
        bool previousConfirmed = SpeechConfirmed;
        string? previousUid = ActiveUtteranceId;

        if (singleUtteranceOnly)
            _committedSegments.Clear();

        if (normalizedUid is not null)
            ActiveUtteranceId = normalizedUid;
        else if (singleUtteranceOnly)
            ActiveUtteranceId = null;

        LivePartialText = trimmed;
        _livePartialSegmentKey = ++_nextSegmentKey;
        SpeechConfirmed = false;
        LastActivityAtMonotonic = now;

        bool changed = !string.Equals(Text, previousText, StringComparison.Ordinal) ||
                       SpeechConfirmed != previousConfirmed ||
                       !string.Equals(ActiveUtteranceId, previousUid, StringComparison.Ordinal);
        if (changed)
            Revision = unchecked(Revision + 1);
        return changed;
    }

    /// <summary>
    /// Commits an authoritative ASR Final into the same feed pipeline and flips <see cref="SpeechConfirmed"/>
    /// to <c>true</c> unless a distinct younger utterance is actively streaming partials.
    /// </summary>
    public bool IngestFinal(
        string? rawText,
        string? utteranceId,
        double now,
        string? activeNewerUtteranceId = null,
        bool singleUtteranceOnly = false)
    {
        if (!double.IsFinite(now))
            return false;

        string trimmed = (rawText ?? string.Empty).Trim();
        string? normalizedUid = string.IsNullOrEmpty(utteranceId) ? null : utteranceId;
        string? normalizedNewer = string.IsNullOrEmpty(activeNewerUtteranceId) ? null : activeNewerUtteranceId;

        if (trimmed.Length == 0)
        {
            if (singleUtteranceOnly)
            {
                Clear();
                return false;
            }
            if (normalizedUid is null || string.Equals(normalizedUid, ActiveUtteranceId, StringComparison.Ordinal))
            {
                bool hadLive = LivePartialText.Length > 0;
                string? prevUid = ActiveUtteranceId;
                bool prevConfirmed = SpeechConfirmed;
                LivePartialText = string.Empty;
                _livePartialSegmentKey = 0;
                if (_committedSegments.Count == 0)
                {
                    ActiveUtteranceId = null;
                    SpeechConfirmed = false;
                    LastActivityAtMonotonic = null;
                }
                else
                {
                    ActiveUtteranceId = _committedSegments[^1].UtteranceId;
                    SpeechConfirmed = true;
                }
                if (hadLive || !string.Equals(ActiveUtteranceId, prevUid, StringComparison.Ordinal) || SpeechConfirmed != prevConfirmed)
                    Revision = unchecked(Revision + 1);
            }
            return false;
        }

        PruneExpired(now);

        if (singleUtteranceOnly)
        {
            _committedSegments.Clear();
            _committedSegments.Add(new Segment(normalizedUid, trimmed, now, ++_nextSegmentKey));
            LivePartialText = string.Empty;
            _livePartialSegmentKey = 0;
            ActiveUtteranceId = normalizedUid;
            SpeechConfirmed = true;
            LastActivityAtMonotonic = now;
            Revision = unchecked(Revision + 1);
            return true;
        }

        int existingIndex = normalizedUid is not null
            ? _committedSegments.FindIndex(s => string.Equals(s.UtteranceId, normalizedUid, StringComparison.Ordinal))
            : -1;
        if (existingIndex >= 0)
        {
            _committedSegments[existingIndex] = new Segment(normalizedUid, trimmed, now, ++_nextSegmentKey);
        }
        else
        {
            _committedSegments.Add(new Segment(normalizedUid, trimmed, now, ++_nextSegmentKey));
            if (_committedSegments.Count > MaxSegments)
                _committedSegments.RemoveRange(0, _committedSegments.Count - MaxSegments);
        }

        bool youngerStillSpeaking = normalizedNewer is not null &&
                                    !string.Equals(normalizedNewer, normalizedUid, StringComparison.Ordinal);
        if (youngerStillSpeaking)
        {
            // Keep LivePartialText ONLY if it genuinely belongs to normalizedNewer; NEVER attach
            // the just-finalized older utterance's stale partial text to a newly started younger UID!
            if (!string.Equals(ActiveUtteranceId, normalizedNewer, StringComparison.Ordinal))
            {
                LivePartialText = string.Empty;
                _livePartialSegmentKey = 0;
            }
            ActiveUtteranceId = normalizedNewer;
            SpeechConfirmed = false;
        }
        else
        {
            LivePartialText = string.Empty;
            _livePartialSegmentKey = 0;
            ActiveUtteranceId = normalizedUid;
            SpeechConfirmed = true;
        }
        LastActivityAtMonotonic = now;
        Revision = unchecked(Revision + 1);
        return true;
    }

    public void MarkEvaluated(ulong evaluatedRevision)
    {
        if (evaluatedRevision > LastEvaluatedRevision)
            LastEvaluatedRevision = evaluatedRevision;
    }

    public ConsumedSnapshot PeekAllSnapshot() =>
        new(Text, UtteranceIds, SpeechConfirmed, GoalSegments);

    /// <summary>
    /// Transactionally consumes ONLY the exact segments adopted from <paramref name="expectedRevision"/>,
    /// preserving any same-UID Final upgrade, revised partial, or younger utterance that arrived concurrently
    /// while the host was adopting the turn!
    /// </summary>
    public void ConsumeAdoptedSnapshot(
        ulong expectedRevision,
        IReadOnlySet<long> snapshotSegmentKeys,
        IReadOnlyList<SingleTrackPlan.GoalSegment> adoptedSegments)
    {
        if (Revision == expectedRevision)
        {
            Clear();
            return;
        }
        if (snapshotSegmentKeys is null || snapshotSegmentKeys.Count == 0 || adoptedSegments is null || adoptedSegments.Count == 0)
            return;

        string beforeText = Text;
        int beforeCount = _committedSegments.Count;
        string? beforeUid = ActiveUtteranceId;
        bool beforeConfirmed = SpeechConfirmed;

        for (int i = _committedSegments.Count - 1; i >= 0; i--)
        {
            var cur = _committedSegments[i];
            if (!snapshotSegmentKeys.Contains(cur.SegmentKey))
                continue;
            bool exactAdopted = false;
            for (int j = 0; j < adoptedSegments.Count; j++)
            {
                SingleTrackPlan.GoalSegment a = adoptedSegments[j];
                if (a.SpeechConfirmed &&
                    string.Equals(a.UtteranceId, cur.UtteranceId, StringComparison.Ordinal) &&
                    string.Equals(a.Text, cur.Text, StringComparison.Ordinal))
                {
                    exactAdopted = true;
                    break;
                }
            }
            if (exactAdopted)
                _committedSegments.RemoveAt(i);
        }

        if (LivePartialText.Length > 0 && _livePartialSegmentKey != 0 && snapshotSegmentKeys.Contains(_livePartialSegmentKey))
        {
            bool exactPartialAdopted = false;
            for (int j = 0; j < adoptedSegments.Count; j++)
            {
                SingleTrackPlan.GoalSegment a = adoptedSegments[j];
                if (!a.SpeechConfirmed &&
                    string.Equals(a.UtteranceId, ActiveUtteranceId, StringComparison.Ordinal) &&
                    string.Equals(a.Text, LivePartialText, StringComparison.Ordinal))
                {
                    exactPartialAdopted = true;
                    break;
                }
            }
            if (exactPartialAdopted)
            {
                LivePartialText = string.Empty;
                _livePartialSegmentKey = 0;
                ActiveUtteranceId = _committedSegments.Count > 0 ? _committedSegments[^1].UtteranceId : null;
            }
        }

        if (_committedSegments.Count == 0 && LivePartialText.Length == 0)
        {
            SpeechConfirmed = false;
            ActiveUtteranceId = null;
            LastActivityAtMonotonic = null;
        }
        else if (LivePartialText.Length == 0)
        {
            bool activeIsDistinctPendingNewer = !string.IsNullOrEmpty(ActiveUtteranceId) &&
                                                !_committedSegments.Any(s => string.Equals(s.UtteranceId, ActiveUtteranceId, StringComparison.Ordinal));
            SpeechConfirmed = !activeIsDistinctPendingNewer;
        }
        else
        {
            SpeechConfirmed = false;
        }

        if (!string.Equals(Text, beforeText, StringComparison.Ordinal) ||
            _committedSegments.Count != beforeCount ||
            !string.Equals(ActiveUtteranceId, beforeUid, StringComparison.Ordinal) ||
            SpeechConfirmed != beforeConfirmed)
        {
            Revision = unchecked(Revision + 1);
        }
    }

    public ConsumedSnapshot ConsumeAll()
    {
        var snapshot = new ConsumedSnapshot(Text, UtteranceIds, SpeechConfirmed, GoalSegments);
        Clear();
        return snapshot;
    }

    /// <summary>
    /// Removes ONLY entries belonging to <paramref name="matchingUids"/>, preserving any younger or
    /// anonymous utterances that arrived while an async router call for <c>Stop</c> was in flight.
    /// An empty <paramref name="matchingUids"/> set is a safe no-op.
    /// </summary>
    public void ConsumeMatching(IReadOnlySet<string> matchingUids)
    {
        if (matchingUids is null || matchingUids.Count == 0)
            return;

        string beforeText = Text;
        int beforeCount = _committedSegments.Count;
        string? beforeUid = ActiveUtteranceId;
        bool beforeConfirmed = SpeechConfirmed;

        for (int i = _committedSegments.Count - 1; i >= 0; i--)
        {
            string? uid = _committedSegments[i].UtteranceId;
            if (!string.IsNullOrEmpty(uid) && matchingUids.Contains(uid))
                _committedSegments.RemoveAt(i);
        }

        if (!string.IsNullOrEmpty(ActiveUtteranceId) && matchingUids.Contains(ActiveUtteranceId))
        {
            LivePartialText = string.Empty;
            _livePartialSegmentKey = 0;
            ActiveUtteranceId = _committedSegments.Count > 0 ? _committedSegments[^1].UtteranceId : null;
        }

        if (_committedSegments.Count == 0 && LivePartialText.Length == 0)
        {
            SpeechConfirmed = false;
            ActiveUtteranceId = null;
            LastActivityAtMonotonic = null;
        }
        else if (LivePartialText.Length == 0)
        {
            bool activeIsDistinctPendingNewer = !string.IsNullOrEmpty(ActiveUtteranceId) &&
                                                !_committedSegments.Any(s => string.Equals(s.UtteranceId, ActiveUtteranceId, StringComparison.Ordinal));
            SpeechConfirmed = !activeIsDistinctPendingNewer;
        }
        else
        {
            SpeechConfirmed = false;
        }

        if (!string.Equals(Text, beforeText, StringComparison.Ordinal) ||
            _committedSegments.Count != beforeCount ||
            !string.Equals(ActiveUtteranceId, beforeUid, StringComparison.Ordinal) ||
            SpeechConfirmed != beforeConfirmed)
        {
            Revision = unchecked(Revision + 1);
        }
    }

    /// <summary>Clears an unconfirmed partial belonging to <paramref name="utteranceId"/> and bumps <see cref="Revision"/>.</summary>
    public void ClearPartial(string? utteranceId)
    {
        string? normalizedUid = string.IsNullOrEmpty(utteranceId) ? null : utteranceId;
        if (normalizedUid is not null && !string.Equals(ActiveUtteranceId, normalizedUid, StringComparison.Ordinal))
            return;

        bool hadLive = LivePartialText.Length > 0;
        string? prevUid = ActiveUtteranceId;
        bool prevConfirmed = SpeechConfirmed;
        LivePartialText = string.Empty;
        _livePartialSegmentKey = 0;
        if (_committedSegments.Count == 0)
        {
            ActiveUtteranceId = null;
            SpeechConfirmed = false;
            LastActivityAtMonotonic = null;
        }
        else
        {
            ActiveUtteranceId = _committedSegments[^1].UtteranceId;
            SpeechConfirmed = true;
        }

        if (hadLive || !string.Equals(ActiveUtteranceId, prevUid, StringComparison.Ordinal) || SpeechConfirmed != prevConfirmed)
            Revision = unchecked(Revision + 1);
    }

    /// <summary>Captures stable internal keys of all committed and live segments (including anonymous segments).</summary>
    public HashSet<long> SnapshotSegmentKeys()
    {
        var keys = new HashSet<long>();
        for (int i = 0; i < _committedSegments.Count; i++)
        {
            if (_committedSegments[i].SegmentKey > 0)
                keys.Add(_committedSegments[i].SegmentKey);
        }
        if (LivePartialText.Length > 0 && _livePartialSegmentKey > 0)
            keys.Add(_livePartialSegmentKey);
        return keys;
    }

    /// <summary>
    /// Post-<c>speechStopped</c> partial revision (e.g. <c>Alice -&gt; speechStopped -&gt; Bob</c>) for an utterance
    /// already present in this feed: updates text, bumps <see cref="Revision"/> so any in-flight pre-stop <c>.run</c>
    /// for stale text is deterministically rejected, and marks evaluated without triggering premature dispatch.
    /// </summary>
    public bool UpdatePostStopPartialRevision(string? rawText, string? utteranceId, double now, bool singleUtteranceOnly = false)
    {
        if (string.IsNullOrEmpty(utteranceId))
            return false;
        bool present = string.Equals(ActiveUtteranceId, utteranceId, StringComparison.Ordinal) ||
                       _committedSegments.Any(s => string.Equals(s.UtteranceId, utteranceId, StringComparison.Ordinal));
        if (!present)
            return false;
        if (IngestPartial(rawText, utteranceId, now, singleUtteranceOnly))
        {
            MarkEvaluated(Revision);
            return true;
        }
        return false;
    }

    /// <summary>
    /// Removes ONLY entries matching <paramref name="matchingKeys"/> or <paramref name="matchingUids"/>,
    /// safely isolating anonymous segments by their internal <c>SegmentKey</c> so a stale anonymous <c>Stop</c>
    /// never wipes younger anonymous or named utterances!
    /// </summary>
    public void ConsumeMatchingKeys(IReadOnlySet<long>? matchingKeys, IReadOnlySet<string>? matchingUids = null)
    {
        bool hasKeys = matchingKeys is { Count: > 0 };
        bool hasUids = matchingUids is { Count: > 0 };
        if (!hasKeys && !hasUids)
            return;

        string beforeText = Text;
        int beforeCount = _committedSegments.Count;
        string? beforeUid = ActiveUtteranceId;
        bool beforeConfirmed = SpeechConfirmed;

        for (int i = _committedSegments.Count - 1; i >= 0; i--)
        {
            Segment seg = _committedSegments[i];
            bool hit = (hasKeys && seg.SegmentKey > 0 && matchingKeys!.Contains(seg.SegmentKey)) ||
                       (hasUids && !string.IsNullOrEmpty(seg.UtteranceId) && matchingUids!.Contains(seg.UtteranceId));
            if (hit)
                _committedSegments.RemoveAt(i);
        }

        bool liveHit = (hasKeys && _livePartialSegmentKey > 0 && matchingKeys!.Contains(_livePartialSegmentKey)) ||
                       (hasUids && !string.IsNullOrEmpty(ActiveUtteranceId) && matchingUids!.Contains(ActiveUtteranceId));
        if (liveHit)
        {
            LivePartialText = string.Empty;
            _livePartialSegmentKey = 0;
            ActiveUtteranceId = _committedSegments.Count > 0 ? _committedSegments[^1].UtteranceId : null;
        }

        if (_committedSegments.Count == 0 && LivePartialText.Length == 0)
        {
            SpeechConfirmed = false;
            ActiveUtteranceId = null;
            LastActivityAtMonotonic = null;
        }
        else if (LivePartialText.Length == 0)
        {
            bool activeIsDistinctPendingNewer = !string.IsNullOrEmpty(ActiveUtteranceId) &&
                                                !_committedSegments.Any(s => string.Equals(s.UtteranceId, ActiveUtteranceId, StringComparison.Ordinal));
            SpeechConfirmed = !activeIsDistinctPendingNewer;
        }
        else
        {
            SpeechConfirmed = false;
        }

        if (!string.Equals(Text, beforeText, StringComparison.Ordinal) ||
            _committedSegments.Count != beforeCount ||
            !string.Equals(ActiveUtteranceId, beforeUid, StringComparison.Ordinal) ||
            SpeechConfirmed != beforeConfirmed)
        {
            Revision = unchecked(Revision + 1);
        }
    }

    public void Clear()
    {
        bool hadState = _committedSegments.Count > 0 || LivePartialText.Length > 0 || ActiveUtteranceId is not null || SpeechConfirmed;
        _committedSegments.Clear();
        LivePartialText = string.Empty;
        _livePartialSegmentKey = 0;
        ActiveUtteranceId = null;
        SpeechConfirmed = false;
        LastActivityAtMonotonic = null;
        if (hadState)
            Revision = unchecked(Revision + 1);
    }
}

/// <summary>
/// Single-track execution plan owning ordered UID-segmented <c>ActiveGoal</c> storage, lossless
/// outer-whitespace literal comparison (<c>ABC != abc</c>, <c>1.5 != 1,5</c>), and single-flight
/// <see cref="IsDirty"/> drain semantics (aligned 1:1 with macOS PR #190 <c>SingleTrackPlan</c>).
/// </summary>
public sealed class SingleTrackPlan
{
    public sealed record GoalSegment
    {
        public string? UtteranceId { get; }
        public string Text { get; }
        public bool SpeechConfirmed { get; }
        public IReadOnlyList<string>? CoveredUtteranceIds { get; }
        public bool IsCompositeNamed => UtteranceId is null && CoveredUtteranceIds is { Count: > 0 };

        public GoalSegment(
            string? utteranceId,
            string text,
            bool speechConfirmed,
            IReadOnlyList<string>? coveredUtteranceIds = null)
        {
            UtteranceId = string.IsNullOrEmpty(utteranceId) ? null : utteranceId;
            Text = (text ?? string.Empty).Trim();
            SpeechConfirmed = speechConfirmed;
            CoveredUtteranceIds = UtteranceId is null && coveredUtteranceIds is { Count: > 0 }
                ? Deduplicate(coveredUtteranceIds)
                : null;
        }
    }

    public sealed record CompletedTurnAnchor(
        IReadOnlySet<string> UtteranceIds,
        string NormalizedGoal,
        bool ExecutedExternalOrVisual,
        bool HadHardRefusal,
        double CompletedAtMonotonic);

    private readonly List<GoalSegment> _segments = [];
    private readonly List<string> _trackedAnonymousUtteranceIds = [];
    private readonly List<string> _lastDispatchedUtteranceIds = [];
    private readonly HashSet<string> _pendingUnconfirmedUtteranceIds = new(StringComparer.Ordinal);
    private bool _hasAnonymousUnconfirmedUtterance;
    private bool _hasFrozenDispatchedSnapshot;
    private bool _initialSpeechConfirmed = true;

    public bool IsActive { get; private set; }
    public ulong TurnEpoch { get; private set; }
    public IReadOnlyList<GoalSegment> Segments => _segments;
    public string LastDispatchedGoal { get; private set; } = string.Empty;
    public CompletedTurnAnchor? LastCompletedAnchor { get; private set; }

    /// <summary>Complete rendered <c>ActiveGoal</c> joined across all contributing UID segments in order.</summary>
    public string ActiveGoal
    {
        get
        {
            if (_segments.Count == 0)
                return string.Empty;
            var texts = new string[_segments.Count];
            for (int i = 0; i < _segments.Count; i++)
                texts[i] = _segments[i].Text;
            return PersistentVoiceClient.JoinContinuationSegments(texts);
        }
    }

    /// <summary>
    /// <c>true</c> ONLY when every contributing segment has been confirmed by an authoritative Final,
    /// no pending textless utterance ID remains unconfirmed, and dropping the sole unconfirmed segment
    /// on an unconfirmed turn NEVER vacuously flips this to <c>true</c> (macOS PR #196).
    /// </summary>
    public bool SpeechConfirmed
    {
        get
        {
            if (_hasAnonymousUnconfirmedUtterance || _pendingUnconfirmedUtteranceIds.Count > 0)
                return false;
            if (_segments.Count == 0)
                return _initialSpeechConfirmed;
            for (int i = 0; i < _segments.Count; i++)
            {
                if (!_segments[i].SpeechConfirmed)
                    return false;
            }
            return true;
        }
    }

    /// <summary>Lossless literal dirty invariant: <c>A -&gt; B -&gt; A</c> cleanly resets <see cref="IsDirty"/> to <c>false</c>.</summary>
    public bool IsDirty
    {
        get
        {
            if (!IsActive)
                return false;
            string rendered = NormalizeForDedup(ActiveGoal);
            string dispatched = NormalizeForDedup(LastDispatchedGoal);
            return rendered.Length > 0 && !string.Equals(rendered, dispatched, StringComparison.Ordinal);
        }
    }

    /// <summary>Ordered unique non-empty utterance IDs contributing to this plan.</summary>
    public IReadOnlyList<string> UtteranceIds
    {
        get
        {
            var ids = new List<string>(_segments.Count + _trackedAnonymousUtteranceIds.Count);
            for (int i = 0; i < _segments.Count; i++)
            {
                string? uid = _segments[i].UtteranceId;
                if (!string.IsNullOrEmpty(uid) && !ContainsOrdinal(ids, uid))
                    ids.Add(uid);
            }
            for (int i = 0; i < _trackedAnonymousUtteranceIds.Count; i++)
            {
                string uid = _trackedAnonymousUtteranceIds[i];
                if (!string.IsNullOrEmpty(uid) && !ContainsOrdinal(ids, uid))
                    ids.Add(uid);
            }
            return ids;
        }
    }

    public void Begin(
        string goal,
        ulong turnEpoch,
        bool speechConfirmed,
        IReadOnlyList<string> utteranceIds,
        IReadOnlyList<GoalSegment>? incomingSegments = null,
        long? voiceGeneration = null)
    {
        string trimmed = (goal ?? string.Empty).Trim();
        List<string> cleanUids = Deduplicate(utteranceIds);
        var validIncoming = new List<GoalSegment>();
        if (incomingSegments is not null)
        {
            for (int i = 0; i < incomingSegments.Count; i++)
            {
                if (incomingSegments[i].Text.Length > 0)
                    validIncoming.Add(incomingSegments[i]);
            }
        }

        _segments.Clear();
        _trackedAnonymousUtteranceIds.Clear();
        _pendingUnconfirmedUtteranceIds.Clear();
        _hasAnonymousUnconfirmedUtterance = false;

        if (validIncoming.Count > 0)
        {
            var texts = new string[validIncoming.Count];
            for (int i = 0; i < validIncoming.Count; i++)
                texts[i] = validIncoming[i].Text;
            string renderedIncoming = PersistentVoiceClient.JoinContinuationSegments(texts);
            if (string.Equals(NormalizeForDedup(renderedIncoming), NormalizeForDedup(trimmed), StringComparison.Ordinal))
            {
                _segments.AddRange(validIncoming);
                for (int i = 0; i < cleanUids.Count; i++)
                {
                    string uid = cleanUids[i];
                    if (!validIncoming.Any(s => string.Equals(s.UtteranceId, uid, StringComparison.Ordinal)))
                        _trackedAnonymousUtteranceIds.Add(uid);
                }
            }
            else if (trimmed.Length > 0)
            {
                _segments.Add(new GoalSegment(
                    cleanUids.Count == 1 ? cleanUids[0] : null,
                    trimmed,
                    speechConfirmed,
                    coveredUtteranceIds: cleanUids.Count > 1 ? cleanUids : null));
                _trackedAnonymousUtteranceIds.AddRange(cleanUids);
            }
        }
        else if (trimmed.Length > 0)
        {
            string? primaryUid = cleanUids.Count == 1 ? cleanUids[0] : null;
            _segments.Add(new GoalSegment(
                primaryUid,
                trimmed,
                speechConfirmed,
                coveredUtteranceIds: cleanUids.Count > 1 ? cleanUids : null));
            _trackedAnonymousUtteranceIds.AddRange(cleanUids);
        }

        string rendered = ActiveGoal;
        IsActive = rendered.Length > 0;
        TurnEpoch = turnEpoch;
        FollowUpClosed = false;
        LatestVoiceGeneration = voiceGeneration is > 0 ? voiceGeneration : null;
        LastDispatchedGoal = rendered;
        bool allSegmentsConfirmed = true;
        for (int i = 0; i < _segments.Count; i++)
        {
            if (!_segments[i].SpeechConfirmed)
            {
                allSegmentsConfirmed = false;
                break;
            }
        }
        _initialSpeechConfirmed = _segments.Count == 0 ? speechConfirmed : allSegmentsConfirmed;
        if (IsActive && !speechConfirmed)
            TrackUnconfirmedUtterances(cleanUids, validIncoming);
        _lastDispatchedUtteranceIds.Clear();
        _lastDispatchedUtteranceIds.AddRange(UtteranceIds);
        _hasFrozenDispatchedSnapshot = IsActive;
        Revision++;
    }

    /// <summary>
    /// Updates an in-flight active plan on a compatible <c>Run</c> verdict WITHOUT cancelling the active SSE stream,
    /// preserving ordered UID segments, per-UID pending confirmation tracking, and lossless literal dirty semantics.
    /// </summary>
    public bool ApplyInFlightRun(
        string incomingText,
        bool speechConfirmed,
        IReadOnlyList<string> incomingUids,
        IReadOnlyList<GoalSegment>? incomingSegments = null,
        long? voiceGeneration = null)
    {
        string trimmed = (incomingText ?? string.Empty).Trim();
        if (!IsActive || trimmed.Length == 0)
            return false;
        if (voiceGeneration is > 0)
            LatestVoiceGeneration = voiceGeneration;

        List<string> cleanIncomingUids = Deduplicate(incomingUids);
        var validIncomingSegments = new List<GoalSegment>();
        if (incomingSegments is not null)
        {
            for (int i = 0; i < incomingSegments.Count; i++)
            {
                if (incomingSegments[i].Text.Length > 0)
                    validIncomingSegments.Add(incomingSegments[i]);
            }
        }

        if (validIncomingSegments.Count > 0)
        {
            // If explicit per-UID segments cover ALL UIDs of an existing composite named segment
            // (e.g. Begin(..., ["A","B"]) -> per-UID [A:"打开", B:"Slack"]), replace that composite
            // segment IN PLACE with its matching named segments so original chronological order
            // relative to any trailing true-anonymous segments is strictly preserved!
            var incomingNamedUids = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < validIncomingSegments.Count; i++)
            {
                if (validIncomingSegments[i].UtteranceId is { } namedUid)
                    incomingNamedUids.Add(namedUid);
            }
            var insertedInPlace = new HashSet<int>();
            if (incomingNamedUids.Count > 0)
            {
                for (int i = 0; i < _segments.Count; i++)
                {
                    if (_segments[i].CoveredUtteranceIds is { Count: > 0 } covered &&
                        covered.All(u => incomingNamedUids.Contains(u)))
                    {
                        var replacementByUid = new Dictionary<string, GoalSegment>(StringComparer.Ordinal);
                        var replacementOrder = new List<string>(covered.Count);
                        for (int j = 0; j < validIncomingSegments.Count; j++)
                        {
                            if (!insertedInPlace.Contains(j) &&
                                validIncomingSegments[j].UtteranceId is { } uid &&
                                ContainsOrdinal(covered, uid))
                            {
                                if (!replacementByUid.ContainsKey(uid))
                                    replacementOrder.Add(uid);
                                replacementByUid[uid] = validIncomingSegments[j];
                                insertedInPlace.Add(j);
                            }
                        }
                        var replacement = new List<GoalSegment>(replacementOrder.Count);
                        for (int k = 0; k < replacementOrder.Count; k++)
                            replacement.Add(replacementByUid[replacementOrder[k]]);

                        // Atomically remove the composite segment AND any stale standalone segments sharing
                        // a covered UID (maintaining the strict unique-UID invariant and exact relative order).
                        int insertIdx = i;
                        _segments.RemoveAt(i);
                        for (int k = _segments.Count - 1; k >= 0; k--)
                        {
                            if (_segments[k].UtteranceId is { } existingUid && ContainsOrdinal(covered, existingUid))
                            {
                                _segments.RemoveAt(k);
                                if (k < insertIdx)
                                    insertIdx--;
                            }
                        }
                        _segments.InsertRange(insertIdx, replacement);
                        i = insertIdx + Math.Max(0, replacement.Count - 1);
                    }
                }
            }

            for (int i = 0; i < validIncomingSegments.Count; i++)
            {
                if (!insertedInPlace.Contains(i))
                    UpsertSegment(validIncomingSegments[i]);
            }
        }
        else if (cleanIncomingUids.Count == 1)
        {
            UpsertSegment(new GoalSegment(cleanIncomingUids[0], trimmed, speechConfirmed));
        }
        else if (cleanIncomingUids.Count == 0)
        {
            UpsertAnonymousSegment(trimmed, speechConfirmed);
        }
        else
        {
            IReadOnlyList<string> existingUids = UtteranceIds;
            // Distinguish true anonymous segments (UtteranceId == null && !IsCompositeNamed) from composite
            // multi-UID segments created by Begin(..., ["A","B"]) without explicit per-UID segments.
            bool hasTrueAnonymousSegment = _segments.Any(static s => s.UtteranceId is null && !s.IsCompositeNamed);
            bool coversAllExisting = !hasTrueAnonymousSegment &&
                                     existingUids.Count > 0 &&
                                     existingUids.All(u => ContainsOrdinal(cleanIncomingUids, u));
            if (coversAllExisting)
            {
                // Multi-UID full revision covering all existing UIDs: replace the rendered goal cleanly
                // (even when the ASR revision changed the leading prefix) while retaining all UIDs.
                _segments.Clear();
                _segments.Add(new GoalSegment(
                    null,
                    trimmed,
                    speechConfirmed,
                    coveredUtteranceIds: cleanIncomingUids));
                for (int i = 0; i < cleanIncomingUids.Count; i++)
                {
                    if (!ContainsOrdinal(_trackedAnonymousUtteranceIds, cleanIncomingUids[i]))
                        _trackedAnonymousUtteranceIds.Add(cleanIncomingUids[i]);
                }
            }
            else
            {
                UpsertSegment(new GoalSegment(cleanIncomingUids[^1], trimmed, speechConfirmed));
            }
        }

        // Per-UID confirmation reconciliation: confirming UID C MUST NEVER clear a still-pending textless UID B!
        if (validIncomingSegments.Count > 0)
        {
            for (int i = 0; i < validIncomingSegments.Count; i++)
            {
                GoalSegment seg = validIncomingSegments[i];
                if (seg.UtteranceId is not null)
                {
                    if (seg.SpeechConfirmed)
                        _pendingUnconfirmedUtteranceIds.Remove(seg.UtteranceId);
                    else
                        _pendingUnconfirmedUtteranceIds.Add(seg.UtteranceId);
                }
                else if (seg.SpeechConfirmed)
                {
                    _hasAnonymousUnconfirmedUtterance = false;
                }
            }
        }
        else if (speechConfirmed)
        {
            if (cleanIncomingUids.Count > 0)
            {
                for (int i = 0; i < cleanIncomingUids.Count; i++)
                    _pendingUnconfirmedUtteranceIds.Remove(cleanIncomingUids[i]);
            }
            else
            {
                _hasAnonymousUnconfirmedUtterance = false;
            }
        }

        if (!speechConfirmed)
            TrackUnconfirmedUtterances(cleanIncomingUids, validIncomingSegments);

        IReadOnlyList<string> finalUids = UtteranceIds;
        for (int i = 0; i < cleanIncomingUids.Count; i++)
        {
            if (!ContainsOrdinal(finalUids, cleanIncomingUids[i]) &&
                !ContainsOrdinal(_trackedAnonymousUtteranceIds, cleanIncomingUids[i]))
            {
                _trackedAnonymousUtteranceIds.Add(cleanIncomingUids[i]);
            }
        }

        Revision++;
        return IsDirty;
    }

    public readonly record struct DirtyGoalSnapshot(
        string Goal,
        long PlanRevision,
        IReadOnlyList<string> UtteranceIds,
        bool SpeechConfirmed = true,
        long? VoiceGeneration = null);

    public long Revision { get; private set; }
    public bool FollowUpClosed { get; private set; }
    public long? LatestVoiceGeneration { get; private set; }

    public bool IsUnconfirmedForEpoch(ulong epoch) =>
        IsActive && TurnEpoch == epoch && !SpeechConfirmed;

    public void CloseFollowUp(ulong expectedTurnEpoch)
    {
        if (IsActive && TurnEpoch == expectedTurnEpoch)
            FollowUpClosed = true;
    }

    public bool IsFollowUpClosedForEpoch(ulong turnEpoch) =>
        IsActive && TurnEpoch == turnEpoch && FollowUpClosed;

    /// <summary>
    /// Non-destructively peeks a pending dirty goal update without advancing <see cref="LastDispatchedGoal"/>,
    /// freezing <see cref="SpeechConfirmed"/> and <see cref="LatestVoiceGeneration"/> alongside <see cref="Revision"/>
    /// so concurrent revisions or mute/unmute cycles can never bleed confirmation or voice generation across snapshots.
    /// </summary>
    public DirtyGoalSnapshot? PeekDirtyForDrain(ulong? expectedTurnEpoch = null)
    {
        if (!IsActive || !IsDirty)
            return null;
        if (expectedTurnEpoch.HasValue && TurnEpoch != expectedTurnEpoch.Value)
            return null;
        string rendered = ActiveGoal;
        if (rendered.Length == 0)
            return null;
        return new DirtyGoalSnapshot(rendered, Revision, UtteranceIds, SpeechConfirmed, LatestVoiceGeneration);
    }

    /// <summary>
    /// Commits a previously peeked dirty goal update ONLY once its fresh screenshot + continuation actually
    /// succeeded; if a newer in-flight <c>Run</c> mutated the plan in the meantime, <see cref="IsDirty"/>
    /// remains <c>true</c> for a follow-up drain!
    /// </summary>
    public bool AcknowledgeDirtyDispatched(long expectedPlanRevision, string dispatchedGoal, IReadOnlyList<string>? dispatchedUids = null)
    {
        if (!IsActive || Revision != expectedPlanRevision || string.IsNullOrEmpty(dispatchedGoal))
            return false;
        LastDispatchedGoal = dispatchedGoal;
        _lastDispatchedUtteranceIds.Clear();
        if (dispatchedUids is not null)
        {
            for (int i = 0; i < dispatchedUids.Count; i++)
            {
                if (!string.IsNullOrEmpty(dispatchedUids[i]))
                    _lastDispatchedUtteranceIds.Add(dispatchedUids[i]);
            }
        }
        else
        {
            _lastDispatchedUtteranceIds.AddRange(UtteranceIds);
        }
        _hasFrozenDispatchedSnapshot = true;
        return true;
    }

    /// <summary>Explicitly retires a pending textless utterance ID (e.g. when its empty Final arrives).</summary>
    public void RetirePendingUtteranceId(string? utteranceId)
    {
        if (!string.IsNullOrEmpty(utteranceId))
            _pendingUnconfirmedUtteranceIds.Remove(utteranceId);
    }

    /// <summary>
    /// Removes an unconfirmed partial segment belonging exclusively to <paramref name="utteranceId"/>
    /// when that utterance's authoritative Final is ignored (e.g. <c>voice.barge_in_ignored</c>),
    /// preserving all other utterances and confirmed segments intact (macOS PR #196).
    /// </summary>
    public bool RemoveUnconfirmedSegment(string? utteranceId)
    {
        if (string.IsNullOrEmpty(utteranceId))
            return false;
        // Strictly protect confirmed segments (never strip tracked UIDs belonging to an already-confirmed utterance!).
        for (int i = 0; i < _segments.Count; i++)
        {
            if (string.Equals(_segments[i].UtteranceId, utteranceId, StringComparison.Ordinal) && _segments[i].SpeechConfirmed)
                return false;
        }
        int removed = _segments.RemoveAll(s =>
            string.Equals(s.UtteranceId, utteranceId, StringComparison.Ordinal) && !s.SpeechConfirmed);
        bool removedTracked = _trackedAnonymousUtteranceIds.RemoveAll(u => string.Equals(u, utteranceId, StringComparison.Ordinal)) > 0;
        bool removedPending = _pendingUnconfirmedUtteranceIds.Remove(utteranceId);
        if (removed > 0 || removedTracked || removedPending)
        {
            Revision++;
            return true;
        }
        return false;
    }

    public string? ConsumeDirtyForDrain()
    {
        if (PeekDirtyForDrain() is not { } snap)
            return null;
        _ = AcknowledgeDirtyDispatched(snap.PlanRevision, snap.Goal, snap.UtteranceIds);
        return snap.Goal;
    }

    public void Complete(bool executedExternalOrVisual, bool hadHardRefusal, double now, ulong? expectedTurnEpoch = null)
    {
        if (expectedTurnEpoch.HasValue && (!IsActive || TurnEpoch != expectedTurnEpoch.Value))
            return;

        string goalSource = LastDispatchedGoal.Length > 0 ? LastDispatchedGoal : ActiveGoal;
        string norm = NormalizeForDedup(goalSource);
        var uidSet = new HashSet<string>(StringComparer.Ordinal);
        // Strictly honor the frozen dispatched snapshot (even when legitimately empty for anonymous turns)
        // so un-dispatched dirty follow-up UIDs are NEVER absorbed into LastCompletedAnchor!
        IReadOnlyList<string> ids = _hasFrozenDispatchedSnapshot ? _lastDispatchedUtteranceIds : UtteranceIds;
        for (int i = 0; i < ids.Count; i++)
        {
            if (!string.IsNullOrEmpty(ids[i]))
                uidSet.Add(ids[i]);
        }

        if (uidSet.Count > 0 && norm.Length > 0 && double.IsFinite(now))
        {
            LastCompletedAnchor = new CompletedTurnAnchor(
                uidSet,
                norm,
                executedExternalOrVisual,
                hadHardRefusal,
                now);
        }

        ClearActiveOnly();
    }

    public void ClearGoal(bool clearCompletedAnchor = false)
    {
        ClearActiveOnly();
        if (clearCompletedAnchor)
            LastCompletedAnchor = null;
    }

    /// <summary>
    /// Returns <c>true</c> when an arriving Final belongs to the exact utterance that JUST completed
    /// with the exact same literal goal and external/visual execution (or hit a hard refusal) and must not
    /// redundantly re-dispatch. Case/punctuation revisions (<c>ABC -&gt; abc</c>, <c>1.5 -&gt; 1,5</c>) and
    /// zero-action non-refusal turns (<c>ExecutedExternalOrVisual == false</c>) are NEVER suppressed.
    /// </summary>
    public bool ShouldSuppressCompletedFinal(
        string text,
        IReadOnlyList<string> incomingUids,
        double now,
        double maxAgeSeconds = 10.0)
    {
        if (LastCompletedAnchor is not { } anchor)
            return false;

        double age = now - anchor.CompletedAtMonotonic;
        if (!double.IsFinite(age) || age < 0.0 || age > maxAgeSeconds)
            return false;

        bool overlaps = false;
        if (incomingUids is not null)
        {
            for (int i = 0; i < incomingUids.Count; i++)
            {
                string uid = incomingUids[i];
                if (!string.IsNullOrEmpty(uid) && anchor.UtteranceIds.Contains(uid))
                {
                    overlaps = true;
                    break;
                }
            }
        }
        if (!overlaps)
            return false;

        string norm = NormalizeForDedup(text);
        if (anchor.HadHardRefusal)
            return true;

        return norm.Length > 0 &&
               string.Equals(norm, anchor.NormalizedGoal, StringComparison.Ordinal) &&
               anchor.ExecutedExternalOrVisual;
    }

    /// <summary>Lossless outer-whitespace normalization preserving exact case and internal punctuation.</summary>
    public static string NormalizeForDedup(string? text) =>
        (text ?? string.Empty).Trim();

    /// <summary>
    /// Returns <c>true</c> when two unconfirmed partials differ ONLY by single ASCII spaces directly
    /// adjacent to CJK scalars (e.g. <c>"打开 Teams"</c> vs <c>"打开Teams"</c>), while strictly preserving
    /// letter case, punctuation, non-CJK whitespace, and multi-space runs (macOS PR #196).
    /// </summary>
    public static bool IsTrivialCjkWhitespaceEquivalent(string? lhs, string? rhs) =>
        string.Equals(NormalizeCjkBoundaryWhitespace(lhs), NormalizeCjkBoundaryWhitespace(rhs), StringComparison.Ordinal);

    public static string NormalizeCjkBoundaryWhitespace(string? text)
    {
        string trimmed = (text ?? string.Empty).Trim();
        if (trimmed.Length == 0)
            return string.Empty;

        var runes = new List<Rune>(trimmed.Length);
        foreach (Rune r in trimmed.EnumerateRunes())
            runes.Add(r);

        var sb = new StringBuilder(trimmed.Length);
        for (int i = 0; i < runes.Count; i++)
        {
            Rune r = runes[i];
            if (r.Value == ' ')
            {
                bool prevIsSpace = i > 0 && runes[i - 1].Value == ' ';
                bool nextIsSpace = i + 1 < runes.Count && runes[i + 1].Value == ' ';
                if (!prevIsSpace && !nextIsSpace)
                {
                    bool prevIsCjk = i > 0 && IsCjkScalar(runes[i - 1].Value);
                    bool nextIsCjk = i + 1 < runes.Count && IsCjkScalar(runes[i + 1].Value);
                    if (prevIsCjk || nextIsCjk)
                        continue;
                }
            }
            sb.Append(r.ToString());
        }
        return sb.ToString();
    }

    private static bool IsCjkScalar(int value) => value switch
    {
        >= 0x3000 and <= 0x303F => true, // CJK Symbols & Punctuation
        >= 0x3040 and <= 0x30FF => true, // Hiragana & Katakana
        >= 0x3400 and <= 0x4DBF => true, // CJK Unified Ideographs Extension A
        >= 0x4E00 and <= 0x9FFF => true, // CJK Unified Ideographs
        >= 0xAC00 and <= 0xD7AF => true, // Hangul Syllables
        >= 0xF900 and <= 0xFAFF => true, // CJK Compatibility Ideographs
        >= 0xFF00 and <= 0xFFEF => true, // Halfwidth and Fullwidth Forms
        _ => false
    };

    private void UpsertSegment(GoalSegment incoming)
    {
        if (incoming.Text.Length == 0)
            return;

        if (incoming.UtteranceId is { } uid)
        {
            int existingIdx = _segments.FindIndex(s => string.Equals(s.UtteranceId, uid, StringComparison.Ordinal));
            if (existingIdx >= 0)
            {
                // Restrict CJK-Latin whitespace-only suppression strictly to unconfirmed partial -> partial
                // updates; authoritative Finals (SpeechConfirmed == true) ALWAYS preserve literal text.
                if (!incoming.SpeechConfirmed &&
                    !_segments[existingIdx].SpeechConfirmed &&
                    IsTrivialCjkWhitespaceEquivalent(_segments[existingIdx].Text, incoming.Text))
                {
                    return;
                }
                _segments[existingIdx] = incoming;
                return;
            }

            string renderedCurrent = NormalizeForDedup(ActiveGoal);
            string normIncoming = NormalizeForDedup(incoming.Text);
            if (_segments.Count == 1 &&
                _segments[0].IsCompositeNamed &&
                ContainsOrdinal(_trackedAnonymousUtteranceIds, uid) &&
                renderedCurrent.Length > 0)
            {
                if (!incoming.SpeechConfirmed &&
                    !_segments[0].SpeechConfirmed &&
                    IsTrivialCjkWhitespaceEquivalent(renderedCurrent, normIncoming))
                {
                    _segments[0] = new GoalSegment(uid, _segments[0].Text, speechConfirmed: false);
                    return;
                }
                if (string.Equals(normIncoming, renderedCurrent, StringComparison.Ordinal) ||
                    normIncoming.StartsWith(renderedCurrent, StringComparison.Ordinal))
                {
                    _segments[0] = incoming;
                    return;
                }
            }

            _segments.Add(incoming);
        }
        else
        {
            UpsertAnonymousSegment(incoming.Text, incoming.SpeechConfirmed);
        }
    }

    private void UpsertAnonymousSegment(string trimmed, bool confirmed)
    {
        string normIncoming = NormalizeForDedup(trimmed);
        string normCurrent = NormalizeForDedup(ActiveGoal);
        if (_segments.Count == 1 &&
            _segments[0].UtteranceId is null &&
            !_segments[0].IsCompositeNamed &&
            normCurrent.Length > 0 &&
            (string.Equals(normIncoming, normCurrent, StringComparison.Ordinal) ||
             normIncoming.StartsWith(normCurrent, StringComparison.Ordinal)))
        {
            _segments[0] = new GoalSegment(null, trimmed, confirmed);
            return;
        }
        if (_segments.Count > 0 &&
            _segments[^1].UtteranceId is null &&
            !_segments[^1].IsCompositeNamed &&
            !_segments[^1].SpeechConfirmed)
        {
            _segments[^1] = new GoalSegment(null, trimmed, confirmed);
            return;
        }
        _segments.Add(new GoalSegment(null, trimmed, confirmed));
    }

    private void TrackUnconfirmedUtterances(List<string> cleanUids, List<GoalSegment> incomingSegments)
    {
        bool addedUid = false;
        for (int i = 0; i < cleanUids.Count; i++)
        {
            string uid = cleanUids[i];
            bool explicitlyConfirmedInSegments = incomingSegments.Any(s =>
                string.Equals(s.UtteranceId, uid, StringComparison.Ordinal) && s.SpeechConfirmed);
            if (!explicitlyConfirmedInSegments)
            {
                _pendingUnconfirmedUtteranceIds.Add(uid);
                addedUid = true;
            }
        }
        if (!addedUid && cleanUids.Count == 0 && !incomingSegments.Any(static s => !s.SpeechConfirmed))
            _hasAnonymousUnconfirmedUtterance = true;
    }

    private void ClearActiveOnly()
    {
        IsActive = false;
        TurnEpoch = 0;
        FollowUpClosed = false;
        LatestVoiceGeneration = null;
        _segments.Clear();
        LastDispatchedGoal = string.Empty;
        _trackedAnonymousUtteranceIds.Clear();
        _lastDispatchedUtteranceIds.Clear();
        _pendingUnconfirmedUtteranceIds.Clear();
        _hasAnonymousUnconfirmedUtterance = false;
        _hasFrozenDispatchedSnapshot = false;
        _initialSpeechConfirmed = true;
        Revision++;
    }

    private static List<string> Deduplicate(IReadOnlyList<string>? ids)
    {
        var result = new List<string>();
        if (ids is null)
            return result;
        for (int i = 0; i < ids.Count; i++)
        {
            string id = ids[i];
            if (!string.IsNullOrEmpty(id) && !ContainsOrdinal(result, id))
                result.Add(id);
        }
        return result;
    }

    private static bool ContainsOrdinal(IReadOnlyList<string> list, string target)
    {
        for (int i = 0; i < list.Count; i++)
        {
            if (string.Equals(list[i], target, StringComparison.Ordinal))
                return true;
        }
        return false;
    }
}
