using System.Net.WebSockets;
using System.Text;

namespace Skydive.Core;

public sealed partial class PersistentVoiceClient
{
    private enum ContinuationChainPhase
    {
        TentativeGuarded,
        SpeakingNextSegment,
        PromotingAfterNoiseClear,
        Finalized
    }

    private enum SegmentResolutionKind
    {
        Pending,
        Ready,
        TimedOut,
        Failed
    }

    private readonly record struct TentativeChainMetadata(
        double? CommittedAt,
        double? SpeechEndAt,
        PartialASRShadowSnapshot? PreCommitSnapshot,
        string? UtteranceId,
        SpeechUtteranceMetrics? Metrics);

    private readonly record struct ContinuationSegment(
        SegmentResolutionKind Kind,
        Guid SlotToken,
        string UtteranceId,
        string? ItemId = null,
        string? Transcript = null,
        SpeechUtteranceMetrics? Metrics = null,
        ulong ConnectionGeneration = 0,
        double ElapsedMs = 0.0,
        string? ErrorCode = null,
        string? ErrorMessage = null,
        bool TranscriptRepaired = false,
        TentativeChainMetadata? TentativeMetadata = null)
    {
        public bool IsPending => Kind == SegmentResolutionKind.Pending;
        public bool IsReady => Kind == SegmentResolutionKind.Ready;

        public static ContinuationSegment Pending(
            Guid slotToken,
            string utteranceId,
            SpeechUtteranceMetrics? metrics,
            TentativeChainMetadata? tentativeMetadata = null) =>
            new(SegmentResolutionKind.Pending, slotToken, utteranceId, Metrics: metrics, TentativeMetadata: tentativeMetadata);

        public static ContinuationSegment Ready(string itemId, string utteranceId, string transcript, SpeechUtteranceMetrics? metrics, bool repaired) =>
            new(SegmentResolutionKind.Ready, Guid.Empty, utteranceId, ItemId: itemId, Transcript: transcript,
                Metrics: metrics, TranscriptRepaired: repaired);

        public static ContinuationSegment TimedOut(string utteranceId, string? itemId, ulong connectionGeneration, double elapsedMs) =>
            new(SegmentResolutionKind.TimedOut, Guid.Empty, utteranceId, ItemId: itemId, ConnectionGeneration: connectionGeneration, ElapsedMs: elapsedMs);

        public static ContinuationSegment Failed(string? code, string message, string? itemId) =>
            new(SegmentResolutionKind.Failed, Guid.Empty, string.Empty, ItemId: itemId, ErrorCode: code, ErrorMessage: message);
    }

    private sealed class ContinuationUtteranceChain(
        Guid id,
        string? telemetryUtteranceId,
        ulong connectionGeneration,
        ContinuationChainPhase phase,
        DirectCapture? ownerCapture = null)
    {
        public Guid Id { get; } = id;
        public string? TelemetryUtteranceId { get; } = telemetryUtteranceId;
        public DirectCapture? OwnerCapture { get; } = ownerCapture;
        public ulong ConnectionGeneration { get; set; } = connectionGeneration;
        public ContinuationChainPhase Phase { get; set; } = phase;
        public List<ContinuationSegment> Segments { get; } = [];
        public string? StoppedUtteranceId { get; set; }
        public bool PromotionPrepared { get; set; }
        /// <summary>
        /// Set to <see langword="true"/> STRICTLY AFTER <c>SpeechStoppedWithContext</c> / <c>SpeechStopped</c>
        /// have finished invoking outside <c>_stateLock</c>, guaranteeing a merged Final can NEVER race ahead
        /// of <c>SpeechStoppedWithContext</c> across concurrent receive/send threads (Playbook A Risk #3).
        /// </summary>
        public bool SpeechStoppedDispatched { get; set; }
        public bool TerminalEmitted { get; set; }

        private TentativeChainMetadata? LatestTentativeMetadata
        {
            get
            {
                for (int i = Segments.Count - 1; i >= 0; i--)
                {
                    if (Segments[i].TentativeMetadata is { } meta)
                        return meta;
                }
                return null;
            }
        }

        public double? LatestTentativeCommittedAt => LatestTentativeMetadata?.CommittedAt;
        public double? LatestSpeechEndAt => LatestTentativeMetadata?.SpeechEndAt;
        public PartialASRShadowSnapshot? LatestTentativePreCommitSnapshot => LatestTentativeMetadata?.PreCommitSnapshot;
        public string? LatestTentativeUtteranceId => LatestTentativeMetadata?.UtteranceId;
        public SpeechUtteranceMetrics? LatestTentativeMetrics => LatestTentativeMetadata?.Metrics;

        public int FindPendingSlotIndex(Guid slotToken)
        {
            for (int i = 0; i < Segments.Count; i++)
            {
                if (Segments[i].IsPending && Segments[i].SlotToken == slotToken)
                    return i;
            }
            return -1;
        }

        public bool RemovePendingSlotToken(Guid slotToken)
        {
            int idx = FindPendingSlotIndex(slotToken);
            if (idx < 0)
                return false;
            Segments.RemoveAt(idx);
            return true;
        }

        public bool IsActiveCapture =>
            Phase is ContinuationChainPhase.TentativeGuarded or ContinuationChainPhase.SpeakingNextSegment;

        public bool AllSegmentsResolved
        {
            get
            {
                for (int i = 0; i < Segments.Count; i++)
                {
                    if (Segments[i].IsPending)
                        return false;
                }
                return true;
            }
        }

        public bool AllSegmentsReady
        {
            get
            {
                if (Segments.Count == 0)
                    return false;
                for (int i = 0; i < Segments.Count; i++)
                {
                    if (!Segments[i].IsReady)
                        return false;
                }
                return true;
            }
        }

        public bool ContainsSlotToken(Guid slotToken)
        {
            for (int i = 0; i < Segments.Count; i++)
            {
                if (Segments[i].IsPending && Segments[i].SlotToken == slotToken)
                    return true;
            }
            return false;
        }

        public bool TryResolveSlot(Guid slotToken, ContinuationSegment resolution)
        {
            for (int i = 0; i < Segments.Count; i++)
            {
                if (Segments[i].IsPending && Segments[i].SlotToken == slotToken)
                {
                    Segments[i] = resolution with { TentativeMetadata = Segments[i].TentativeMetadata };
                    return true;
                }
            }
            return false;
        }

        public List<Guid> PendingSlotTokens()
        {
            var tokens = new List<Guid>();
            for (int i = 0; i < Segments.Count; i++)
            {
                if (Segments[i].IsPending)
                    tokens.Add(Segments[i].SlotToken);
            }
            return tokens;
        }
    }

    private readonly record struct ChainPromotionDispatch(
        Guid ChainId,
        ulong ExpectedGeneration,
        string? TelemetryUtteranceId,
        string? StoppedUtteranceId,
        string StoppedPartial,
        double? EndpointLatencyMs,
        SpeechUtteranceMetrics? Metrics,
        SmartTurnProbeResult? SmartTurnProbe,
        Dictionary<string, object?>? TelemetryFields);

    private readonly record struct ChainTerminalEmission(
        string? TelemetryUtteranceId,
        string? StoppedUtteranceId,
        bool IsTimeout,
        bool IsError,
        bool IsCompleted,
        string? ItemId,
        string? Transcript,
        SpeechUtteranceMetrics? Metrics,
        ulong TimeoutGeneration,
        double TimeoutElapsedMs,
        string? ErrorCode,
        string? ErrorMessage,
        bool EmitSpeechStoppedFirst,
        string? SpeechStoppedUtteranceId,
        SpeechUtteranceMetrics? SpeechStoppedMetrics);

    // Unified continuation chain ledger + ordered CommitSequence taint isolation state (all guarded under _stateLock).
    private readonly List<ContinuationUtteranceChain> _continuationChains = [];
    private readonly HashSet<string> _suppressedItemIds = new(StringComparer.Ordinal);
    private readonly Queue<string> _suppressedItemIdOrder = new();
    private ulong _nextCommitSequence;
    private (ulong Generation, ulong Sequence)? _oldestUnacknowledgedSuppressedCommit;
    // PR #125 Round-1 P1 #1: Ordered per-generation queue of quarantined unbound commit sequences so
    // multiple non-contiguous mutes (e.g. A, B-muted, C, D-muted) merge-consume FIFO ACKs and commit errors
    // in exact commitSequence order without ever swallowing C or binding D onto C!
    private readonly List<(ulong Generation, ulong Sequence)> _suppressedUnboundCommitQueue = [];
    private ulong _audioBufferClearEpoch;
    // PR #125 R2 P1 #8: Counts claimed chain terminal outcomes currently executing callbacks outside `_stateLock`
    // so DrainPendingUtterancesAsync on clean stream EOF NEVER sets `_stopped = 1` mid-delivery!
    private int _inFlightTerminalDispatchCount;

    internal bool HasActiveContinuationStateForTesting
    {
        get { lock (_stateLock) return _continuationChains.Count > 0; }
    }

    internal int PendingCommitSlotCountForTesting
    {
        get { lock (_stateLock) return _pendingCommitSlots.Count; }
    }

    internal bool IsVadTentativeCommitActiveForTesting => _hybridVad?.IsTentativeCommitActive ?? false;

    private bool IsHybridPredictorLiveMode =>
        _hybridVad is { Predictor: not null } && _turnDetectionMode == AzureTurnDetectionMode.ClientEnergyVad;

    /// <summary>
    /// Joins consecutive speech segments from a tentative-commit continuation chain, inserting a single ASCII
    /// space between space-delimited scripts (Latin/digits) while joining CJK / Kana / leading punctuation
    /// without spurious spaces (aligned 1:1 with macOS PR #125).
    /// </summary>
    public static string JoinContinuationSegments(IReadOnlyList<string> segments)
    {
        if (segments is null || segments.Count == 0)
            return string.Empty;

        var sb = new StringBuilder();
        Rune? prevLastRune = null;
        for (int i = 0; i < segments.Count; i++)
        {
            string trimmed = (segments[i] ?? string.Empty).Trim();
            if (trimmed.Length == 0)
                continue;

            Rune? firstRune = null;
            Rune? lastRune = null;
            foreach (Rune r in trimmed.EnumerateRunes())
            {
                firstRune ??= r;
                lastRune = r;
            }

            if (prevLastRune is { } prev && firstRune is { } next &&
                !IsNoSpaceJoinRune(prev) &&
                !IsNoSpaceJoinRune(next) &&
                !IsLeadingNoSpacePunctuation(next))
            {
                sb.Append(' ');
            }

            sb.Append(trimmed);
            prevLastRune = lastRune;
        }
        return sb.ToString();
    }

    /// <summary>
    /// Combines per-segment acoustic metrics across a multi-segment continuation utterance
    /// (<c>PeakRms = max</c>, <c>SpeechDurationMs = sum</c>, <c>FrameCount = sum</c>, weighted <c>MeanRms</c>).
    /// </summary>
    public static SpeechUtteranceMetrics? MergeUtteranceMetrics(IReadOnlyList<SpeechUtteranceMetrics> list)
    {
        if (list is null || list.Count == 0)
            return null;
        if (list.Count == 1)
            return list[0];

        double peakRms = list[0].PeakRms;
        double totalDurationMs = list[0].SpeechDurationMs;
        int totalFrames = Math.Max(0, list[0].FrameCount);
        double weightedRmsSum = list[0].MeanRms * totalFrames;

        for (int i = 1; i < list.Count; i++)
        {
            var item = list[i];
            peakRms = Math.Max(peakRms, item.PeakRms);
            totalDurationMs += item.SpeechDurationMs;
            int frames = Math.Max(0, item.FrameCount);
            totalFrames += frames;
            weightedRmsSum += item.MeanRms * frames;
        }

        double meanRms = totalFrames > 0 ? weightedRmsSum / totalFrames : 0.0;
        return new SpeechUtteranceMetrics(peakRms, meanRms, totalDurationMs, totalFrames);
    }

    private static bool IsNoSpaceJoinRune(Rune rune)
    {
        int v = rune.Value;
        return (v >= 0x3000 && v <= 0x303F) ||   // CJK Symbols & Punctuation
               (v >= 0x3040 && v <= 0x30FF) ||   // Hiragana & Katakana
               (v >= 0x3400 && v <= 0x4DBF) ||   // CJK Extension A
               (v >= 0x4E00 && v <= 0x9FFF) ||   // CJK Unified Ideographs
               (v >= 0xF900 && v <= 0xFAFF) ||   // CJK Compatibility Ideographs
               (v >= 0xFF01 && v <= 0xFF60) ||   // Fullwidth Forms & CJK Punctuation
               (v >= 0xFF66 && v <= 0xFF9F) ||   // Halfwidth Katakana
               (v >= 0x20000 && v <= 0x2FA1F);   // CJK Extensions B..F
    }

    private static bool IsLeadingNoSpacePunctuation(Rune rune) =>
        rune.Value is '.' or ',' or '!' or '?' or ';' or ':' or ')' or ']' or '}';

    private static string ResolvePromotionReason(HybridVadDecision decision) =>
        decision.SmartTurnProbe?.Decision switch
        {
            "commit" => "smart_turn_flip",
            "max_silence_commit" => "max_silence",
            "fallback_commit" => "fallback_silence",
            _ => "max_turn"
        };

    private int FindActiveContinuationChainIndexLocked()
    {
        for (int i = 0; i < _continuationChains.Count; i++)
        {
            if (_continuationChains[i].IsActiveCapture)
                return i;
        }
        return -1;
    }

    private int FindChainIndexByIdLocked(Guid chainId, ulong expectedGeneration)
    {
        for (int i = 0; i < _continuationChains.Count; i++)
        {
            if (_continuationChains[i].Id == chainId && _continuationChains[i].ConnectionGeneration == expectedGeneration)
                return i;
        }
        return -1;
    }

    private int FindChainIndexBySlotTokenLocked(Guid slotToken, ulong? expectedGeneration = null)
    {
        for (int i = 0; i < _continuationChains.Count; i++)
        {
            var chain = _continuationChains[i];
            if (expectedGeneration is { } gen && chain.ConnectionGeneration != gen)
                continue;
            if (chain.ContainsSlotToken(slotToken))
                return i;
        }
        return -1;
    }

    private ulong? OldestSuppressedSequenceForCurrentGenerationLocked() =>
        _oldestUnacknowledgedSuppressedCommit is { } s && s.Generation == _connectionGeneration
            ? s.Sequence
            : null;

    private void RecordSuppressedItemIdLocked(string? itemId)
    {
        if (string.IsNullOrWhiteSpace(itemId))
            return;
        string trimmed = itemId.Trim();
        if (_suppressedItemIds.Add(trimmed))
        {
            _suppressedItemIdOrder.Enqueue(trimmed);
            while (_suppressedItemIdOrder.Count > MaxTrackedCommittedItemIds)
                _suppressedItemIds.Remove(_suppressedItemIdOrder.Dequeue());
        }
    }

    /// <summary>
    /// Removes a cancelled/muted slot from the live <see cref="_pendingCommitSlots"/> FIFO immediately so an
    /// un-echoed muted commit can NEVER poison unbound correlation for a subsequent live utterance.
    /// Bound server <c>itemId</c>s move to <see cref="_suppressedItemIds"/>; unbound slots record their
    /// <c>(ConnectionGeneration, CommitSequence)</c> watermark and increment <see cref="_pendingSuppressedUnboundAckCount"/>
    /// so delayed server ACKs are consumed onto <see cref="_suppressedItemIds"/> instead of binding a younger slot
    /// (Playbook A Risk #1 + PR #125 R2/R3).
    /// </summary>
    private void QuarantinePendingCommitSlotLocked(Guid token, ref List<CancellationTokenSource>? toCancel)
    {
        var slot = RemovePendingCommitSlotByTokenLocked(token, ref toCancel);
        if (slot is null)
            return;

        if (!string.IsNullOrWhiteSpace(slot.BoundItemId))
        {
            RemoveCommittedItemIdLocked(slot.BoundItemId);
            RecordFinishedItemIdLocked(slot.BoundItemId);
            RecordSuppressedItemIdLocked(slot.BoundItemId);
        }
        else
        {
            ulong gen = slot.Commit.ConnectionGeneration;
            ulong seq = slot.CommitSequence;
            if (_oldestUnacknowledgedSuppressedCommit is { } existing && existing.Generation == gen)
            {
                if (seq < existing.Sequence)
                    _oldestUnacknowledgedSuppressedCommit = (gen, seq);
            }
            else
            {
                _oldestUnacknowledgedSuppressedCommit = (gen, seq);
            }

            // Insert into ordered per-generation queue (ascending by CommitSequence) for exact FIFO ACK/error consumption!
            int insertIdx = _suppressedUnboundCommitQueue.Count;
            for (int i = 0; i < _suppressedUnboundCommitQueue.Count; i++)
            {
                var entry = _suppressedUnboundCommitQueue[i];
                if (entry.Generation == gen && entry.Sequence > seq)
                {
                    insertIdx = i;
                    break;
                }
            }
            _suppressedUnboundCommitQueue.Insert(insertIdx, (gen, seq));
            while (_suppressedUnboundCommitQueue.Count > MaxTrackedCommittedItemIds)
                _suppressedUnboundCommitQueue.RemoveAt(0);
        }
    }

    /// <summary>
    /// Checks whether the next incoming unbound server ACK or commit error on <see cref="_connectionGeneration"/>
    /// belongs to an earlier quarantined/muted unbound commit rather than the oldest live unbound slot
    /// (exact ordered merge between <see cref="_suppressedUnboundCommitQueue"/> and <see cref="_pendingCommitSlots"/>,
    /// closing PR #125 Round-1 P1 #1 for arbitrary interleaved non-contiguous mutes!).
    /// </summary>
    private bool TryConsumeLeadingSuppressedUnboundCommitLocked()
    {
        int suppressedIdx = -1;
        ulong suppressedSeq = ulong.MaxValue;
        for (int i = 0; i < _suppressedUnboundCommitQueue.Count; i++)
        {
            if (_suppressedUnboundCommitQueue[i].Generation == _connectionGeneration)
            {
                suppressedIdx = i;
                suppressedSeq = _suppressedUnboundCommitQueue[i].Sequence;
                break;
            }
        }
        if (suppressedIdx < 0)
            return false;

        for (int i = 0; i < _pendingCommitSlots.Count; i++)
        {
            var slot = _pendingCommitSlots[i];
            if (slot.BoundItemId is null &&
                slot.Commit.ConnectionGeneration == _connectionGeneration &&
                slot.CommitSequence < suppressedSeq)
            {
                return false; // An older live unbound slot precedes this suppressed commit!
            }
        }

        _suppressedUnboundCommitQueue.RemoveAt(suppressedIdx);
        return true;
    }

    /// <summary>
    /// Cancels ALL active in-progress capture chains (<see cref="ContinuationChainPhase.TentativeGuarded"/> /
    /// <see cref="ContinuationChainPhase.SpeakingNextSegment"/>) while preserving already-promoted
    /// <see cref="ContinuationChainPhase.Finalized"/> and <see cref="ContinuationChainPhase.PromotingAfterNoiseClear"/>
    /// chains so in-flight promoted utterances still complete cleanly (PR #125 P1 #5 + R2 #5).
    /// </summary>
    private HashSet<string> CancelAllActiveContinuationChainsLocked(
        SpeechDiscardReason reason,
        ref List<CancellationTokenSource>? toCancel,
        ref List<(string Uid, SpeechDiscardReason Reason)>? discards)
    {
        var cancelledUids = new HashSet<string>(StringComparer.Ordinal);
        for (int i = _continuationChains.Count - 1; i >= 0; i--)
        {
            var chain = _continuationChains[i];
            if (!chain.IsActiveCapture)
                continue;

            _continuationChains.RemoveAt(i);
            foreach (Guid pendingToken in chain.PendingSlotTokens())
                QuarantinePendingCommitSlotLocked(pendingToken, ref toCancel);

            if (!chain.TerminalEmitted)
            {
                chain.TerminalEmitted = true;
                QueueDiscardLocked(ref discards, chain.TelemetryUtteranceId, reason);
            }
            if (!string.IsNullOrWhiteSpace(chain.TelemetryUtteranceId))
                cancelledUids.Add(chain.TelemetryUtteranceId);
        }
        return cancelledUids;
    }

    private (Guid ChainId, Dictionary<string, object?> TelemetryFields) RecordTentativeSegmentInActiveChainLocked(
        Guid slotToken,
        string utteranceId,
        string? telemetryUtteranceId,
        SpeechUtteranceMetrics? metrics,
        PartialASRShadowSnapshot? preCommitSnapshot,
        double committedAt,
        HybridVadDecision decision)
    {
        double silenceMs = decision.SmartTurnProbe?.TrailingSilenceMs ?? decision.EndpointLatencyMs ?? 0;
        double speechEndAt = committedAt - silenceMs / 1000;
        var segmentMeta = new TentativeChainMetadata(committedAt, speechEndAt, preCommitSnapshot, utteranceId, metrics);
        var newSegment = ContinuationSegment.Pending(slotToken, utteranceId, metrics, segmentMeta);
        int segmentIndex;
        Guid chainId;
        // PR #125 Round-1 P1 #6: Require positive root UID match when appending to an active chain so two
        // distinct utterances can NEVER merge across concurrent calls!
        int activeIdx = FindActiveContinuationChainIndexLocked();
        bool matchesActiveRootUid = activeIdx >= 0 &&
            (string.IsNullOrEmpty(telemetryUtteranceId) ||
             string.IsNullOrEmpty(_continuationChains[activeIdx].TelemetryUtteranceId) ||
             string.Equals(_continuationChains[activeIdx].TelemetryUtteranceId, telemetryUtteranceId, StringComparison.Ordinal));
        if (matchesActiveRootUid)
        {
            var chain = _continuationChains[activeIdx];
            chain.Phase = ContinuationChainPhase.TentativeGuarded;
            chain.Segments.Add(newSegment);
            segmentIndex = chain.Segments.Count;
            chainId = chain.Id;
        }
        else
        {
            chainId = Guid.NewGuid();
            var chain = new ContinuationUtteranceChain(
                chainId,
                telemetryUtteranceId,
                _connectionGeneration,
                ContinuationChainPhase.TentativeGuarded,
                _activeDirectCapture);
            chain.Segments.Add(newSegment);
            _continuationChains.Add(chain);
            while (_continuationChains.Count > MaxTrackedCommittedItemIds)
                _continuationChains.RemoveAt(0);
            segmentIndex = 1;
        }

        var fields = new Dictionary<string, object?>
        {
            ["utterance_id"] = telemetryUtteranceId ?? utteranceId,
            ["commit_utterance_id"] = utteranceId,
            ["trailing_silence_ms"] = Math.Round(silenceMs, 1),
            ["tentative_commit_ms"] = _hybridVad?.Configuration.ClampedSmartTurnTentativeCommitMs ?? 0,
            ["max_silence_ms"] = _hybridVad?.Configuration.ClampedSmartTurnMaxSilenceMs ?? 0,
            ["segment_index"] = segmentIndex
        };
        if (decision.SmartTurnProbe?.Probability is { } prob)
            fields["smart_turn_prob"] = Math.Round(prob, 4);
        if (metrics is { } m)
            fields["peak_rms"] = Math.Round(m.PeakRms, 4);

        return (chainId, fields);
    }

    private Dictionary<string, object?>? MarkActiveChainContinuedLocked(double? pauseMs)
    {
        int activeIdx = FindActiveContinuationChainIndexLocked();
        if (activeIdx < 0)
            return null;

        var chain = _continuationChains[activeIdx];
        chain.Phase = ContinuationChainPhase.SpeakingNextSegment;
        bool latestReady = chain.Segments.Count > 0 && chain.Segments[^1].IsReady;
        var fields = new Dictionary<string, object?>
        {
            ["utterance_id"] = chain.TelemetryUtteranceId ?? chain.LatestTentativeUtteranceId ?? string.Empty,
            ["segment_index"] = chain.Segments.Count,
            ["final_already_ready"] = latestReady
        };
        if (!string.IsNullOrEmpty(chain.LatestTentativeUtteranceId))
            fields["commit_utterance_id"] = chain.LatestTentativeUtteranceId;
        if (pauseMs is { } pause)
            fields["pause_ms"] = Math.Round(pause, 1);
        return fields;
    }

    private string ComposeStoppedPartialLocked(ContinuationUtteranceChain chain, string? trailingPartial)
    {
        if (chain.AllSegmentsResolved)
            return string.Empty; // All Finals already in hand -> skip speculative LLM and dispatch authoritative Final!

        string trimmedTrailing = (trailingPartial ?? string.Empty).Trim();
        if (chain.Segments.Count <= 1)
            return trimmedTrailing;

        var prefixTexts = new List<string>(chain.Segments.Count);
        for (int i = 0; i < chain.Segments.Count - 1; i++)
        {
            var seg = chain.Segments[i];
            if (!seg.IsReady)
                return string.Empty; // Never speculate on truncated tail while an earlier segment's Final is missing!
            if (!string.IsNullOrWhiteSpace(seg.Transcript))
                prefixTexts.Add(seg.Transcript);
        }

        if (trimmedTrailing.Length == 0)
            return string.Empty;

        prefixTexts.Add(trimmedTrailing);
        return JoinContinuationSegments(prefixTexts);
    }

    private ChainPromotionDispatch? PrepareChainPromotionLocked(
        int chainIdx,
        double? endpointLatencyMs,
        SpeechUtteranceMetrics? fallbackMetrics,
        SmartTurnProbeResult? smartTurnProbe,
        string promotionReason,
        double now,
        double? preservedLatencyMs = null)
    {
        var chain = _continuationChains[chainIdx];
        if (chain.PromotionPrepared || chain.SpeechStoppedDispatched || chain.TerminalEmitted)
            return null;
        chain.PromotionPrepared = true;
        string? resolvedStopUid = chain.LatestTentativeUtteranceId ??
            (chain.Segments.Count > 0 ? chain.Segments[^1].UtteranceId : null);
        chain.StoppedUtteranceId = resolvedStopUid;
        chain.Phase = ContinuationChainPhase.Finalized;

        var segMetrics = new List<SpeechUtteranceMetrics>(chain.Segments.Count);
        foreach (var seg in chain.Segments)
        {
            if (seg.Metrics is { } m)
                segMetrics.Add(m);
        }
        SpeechUtteranceMetrics? mergedMetrics = MergeUtteranceMetrics(segMetrics) ?? chain.LatestTentativeMetrics ?? fallbackMetrics;
        double savedWaitMs = chain.LatestTentativeCommittedAt is { } committedAt
            ? Math.Max(0.0, (now - committedAt) * 1000.0)
            : 0.0;

        string stoppedPartial = ComposeStoppedPartialLocked(
            chain,
            chain.LatestTentativePreCommitSnapshot?.EffectiveStoppedLatestPartial);

        string canonicalStopId = chain.TelemetryUtteranceId ?? resolvedStopUid ?? string.Empty;
        if (!string.IsNullOrEmpty(canonicalStopId))
        {
            _lastSpeechStoppedItemId = canonicalStopId;
            StoreStoppedPartialLocked(canonicalStopId, stoppedPartial);
        }
        if (mergedMetrics is not null)
            _lastSpeechStoppedMetrics = mergedMetrics;

        var promoFields = new Dictionary<string, object?>
        {
            ["utterance_id"] = canonicalStopId,
            ["promotion_reason"] = promotionReason,
            ["segment_count"] = chain.Segments.Count,
            ["final_already_ready"] = chain.AllSegmentsReady,
            ["saved_wait_ms"] = Math.Round(savedWaitMs, 1)
        };
        if (!string.IsNullOrEmpty(resolvedStopUid))
            promoFields["commit_utterance_id"] = resolvedStopUid;
        if (promotionReason is "continuation_noise_cleared" or "continuation_short_tail_dropped")
        {
            // Discarding a cough or <100ms tail must not move speech end past the last accepted segment.
            if (endpointLatencyMs is { } noiseWait)
                promoFields["continuation_noise_wait_ms"] = Math.Round(noiseWait, 1);
            double elapsed = chain.LatestSpeechEndAt is { } end ? (now - end) * 1000 : 0;
            endpointLatencyMs = Math.Max(preservedLatencyMs ?? 0, Math.Max(elapsed, endpointLatencyMs ?? 0));
        }
        if (endpointLatencyMs is { } ep)
            promoFields["endpoint_latency_ms"] = Math.Round(ep, 1);
        double? trailingMs = smartTurnProbe?.TrailingSilenceMs ?? endpointLatencyMs;
        if (trailingMs is { } tr)
            promoFields["trailing_silence_ms"] = Math.Round(tr, 1);
        if (smartTurnProbe?.Probability is { } prob)
            promoFields["smart_turn_prob"] = Math.Round(prob, 4);

        return new ChainPromotionDispatch(
            chain.Id,
            chain.ConnectionGeneration,
            chain.TelemetryUtteranceId,
            canonicalStopId,
            stoppedPartial,
            endpointLatencyMs,
            mergedMetrics,
            smartTurnProbe,
            promoFields);
    }

    /// <summary>
    /// Dispatches <c>SpeechStoppedWithContext</c> / <c>SpeechStopped</c> STRICTLY OUTSIDE <c>_stateLock</c>,
    /// then marks <c>SpeechStoppedDispatched = true</c> and atomically claims &amp; emits any already-resolved
    /// merged terminal outcome — making Final-before-SpeechStopped impossible across all thread interleavings!
    /// </summary>
    private void CompleteChainPromotionDispatch(ChainPromotionDispatch dispatch)
    {
        if (dispatch.TelemetryFields is not null)
            _telemetry.RecordEvent("smart_turn.tentative_promoted", 0, dispatch.TelemetryFields);

        try
        {
            if (Volatile.Read(ref _stopped) == 0 && Volatile.Read(ref _disposed) == 0)
            {
                if (dispatch.Metrics is not null)
                {
                    LogUtteranceMetrics(dispatch.Metrics, dispatch.EndpointLatencyMs, dispatch.SmartTurnProbe, dispatch.StoppedUtteranceId);
                    UtteranceMetricsCommitted?.Invoke(dispatch.Metrics);
                }
                SpeechStoppedWithContext?.Invoke(
                    dispatch.StoppedUtteranceId,
                    dispatch.StoppedPartial,
                    dispatch.EndpointLatencyMs,
                    dispatch.Metrics,
                    dispatch.SmartTurnProbe);
                SpeechStopped?.Invoke(dispatch.EndpointLatencyMs, dispatch.Metrics, dispatch.SmartTurnProbe);
            }
        }
        finally
        {
            // R2 P2 #6: Even if a SpeechStopped subscriber throws, always finalize SpeechStoppedDispatched and
            // converge any already-resolved chain so PromotionPrepared=true can never strand a chain permanently!
            ChainTerminalEmission? terminalToEmit = null;
            List<(string Uid, SpeechDiscardReason Reason)>? discards = null;
            bool shouldIsolateDormancy = false;

            lock (_stateLock)
            {
                int idx = FindChainIndexByIdLocked(dispatch.ChainId, dispatch.ExpectedGeneration);
                if (idx >= 0)
                {
                    var chain = _continuationChains[idx];
                    chain.SpeechStoppedDispatched = true;
                    if (chain.AllSegmentsResolved && !chain.TerminalEmitted)
                    {
                        _continuationChains.RemoveAt(idx);
                        terminalToEmit = BuildTerminalEmissionLocked(chain, emitSpeechStoppedFirst: false, ref discards);
                    }
                }
                shouldIsolateDormancy = ShouldIsolateTaintedGenerationIntoDormancyLocked();
            }

            EmitDiscards(discards);
            if (terminalToEmit is { } terminal)
                EmitChainTerminalOutcome(terminal);
            if (shouldIsolateDormancy)
                TriggerTaintedGenerationDormancyIsolation();
        }
    }

    /// <summary>
    /// Single segment-resolution path enforcing Invariant 1 (each <paramref name="slotToken"/> belongs to at most
    /// one chain) and Invariant 2 (each chain emits at most one terminal outcome). Returns <see langword="true"/>
    /// when <paramref name="slotToken"/> belonged to a continuation chain.
    /// </summary>
    private bool TryResolveContinuationSegmentLocked(
        Guid slotToken,
        ContinuationSegment resolution,
        ref List<(string Uid, SpeechDiscardReason Reason)>? discards,
        out ChainTerminalEmission? terminalToEmit,
        bool trackTerminalDispatch = true)
    {
        terminalToEmit = null;
        int idx = FindChainIndexBySlotTokenLocked(slotToken);
        if (idx < 0)
            return false;

        var chain = _continuationChains[idx];
        if (!chain.TryResolveSlot(slotToken, resolution))
            return false;

        // Immediate fail-closed abort when the sole committed prefix segment fails/times out while capture is still
        // active (TentativeGuarded or SpeakingNextSegment), clearing any residual audio already uploaded after A1!
        if (chain.IsActiveCapture && chain.Segments.Count == 1)
        {
            if (resolution.Kind is SegmentResolutionKind.Failed or SegmentResolutionKind.TimedOut)
            {
                _continuationChains.RemoveAt(idx);
                AbortActiveCaptureOnPrefixLossLocked(chain, chain.ConnectionGeneration);
                // R3 P1 #2: If any residual audio was already uploaded after the failed prefix, schedule an
                // ordered residual clear on _directSendTail so no stale audio survives into the next utterance!
                ScheduleOrderedDirectResidualClearLocked(chain.ConnectionGeneration, "aborted_prefix_clear");
                terminalToEmit = BuildTerminalEmissionLocked(
                    chain,
                    emitSpeechStoppedFirst: resolution.Kind == SegmentResolutionKind.TimedOut,
                    ref discards,
                    trackTerminalDispatch);
                return true;
            }
            return true;
        }

        // Only emit terminal outcome once SpeechStopped has ALREADY been dispatched outside _stateLock!
        if (chain.SpeechStoppedDispatched && chain.AllSegmentsResolved && !chain.TerminalEmitted)
        {
            _continuationChains.RemoveAt(idx);
            terminalToEmit = BuildTerminalEmissionLocked(chain, emitSpeechStoppedFirst: false, ref discards, trackTerminalDispatch);
        }
        return true;
    }

    private ChainTerminalEmission? BuildTerminalEmissionLocked(
        ContinuationUtteranceChain chain,
        bool emitSpeechStoppedFirst,
        ref List<(string Uid, SpeechDiscardReason Reason)>? discards,
        bool trackTerminalDispatch = true)
    {
        if (chain.TerminalEmitted)
            return null;
        chain.TerminalEmitted = true;

        var readyTexts = new List<string>(chain.Segments.Count);
        var readyMetrics = new List<SpeechUtteranceMetrics>(chain.Segments.Count);
        bool sawAnyReady = false;
        string finalItemId = string.Empty;
        string finalUtteranceId = chain.TelemetryUtteranceId
            ?? chain.StoppedUtteranceId
            ?? chain.LatestTentativeUtteranceId
            ?? string.Empty;
        ContinuationSegment? firstTimeout = null;
        ContinuationSegment? firstFailure = null;

        for (int i = 0; i < chain.Segments.Count; i++)
        {
            var seg = chain.Segments[i];
            switch (seg.Kind)
            {
                case SegmentResolutionKind.Pending:
                    return null;
                case SegmentResolutionKind.Ready:
                    sawAnyReady = true;
                    if (!string.IsNullOrWhiteSpace(seg.Transcript))
                        readyTexts.Add(seg.Transcript);
                    if (seg.Metrics is { } m)
                        readyMetrics.Add(m);
                    if (!string.IsNullOrEmpty(seg.ItemId))
                        finalItemId = seg.ItemId;
                    if (finalUtteranceId.Length == 0 && !string.IsNullOrEmpty(seg.UtteranceId))
                        finalUtteranceId = seg.UtteranceId;
                    break;
                case SegmentResolutionKind.TimedOut:
                    firstTimeout ??= seg;
                    break;
                case SegmentResolutionKind.Failed:
                    firstFailure ??= seg;
                    break;
            }
        }

        ChainTerminalEmission? result = null;
        if (firstTimeout is { } t)
        {
            string timeoutUid = chain.TelemetryUtteranceId ?? t.UtteranceId;
            result = new ChainTerminalEmission(
                TelemetryUtteranceId: chain.TelemetryUtteranceId,
                StoppedUtteranceId: timeoutUid,
                IsTimeout: true,
                IsError: false,
                IsCompleted: false,
                ItemId: t.ItemId,
                Transcript: null,
                Metrics: null,
                TimeoutGeneration: t.ConnectionGeneration,
                TimeoutElapsedMs: t.ElapsedMs,
                ErrorCode: null,
                ErrorMessage: null,
                EmitSpeechStoppedFirst: emitSpeechStoppedFirst,
                SpeechStoppedUtteranceId: timeoutUid,
                SpeechStoppedMetrics: chain.LatestTentativeMetrics);
        }
        else if (firstFailure is { } f)
        {
            QueueDiscardLocked(ref discards, chain.TelemetryUtteranceId ?? finalUtteranceId, SpeechDiscardReason.ServerError);
            result = new ChainTerminalEmission(
                TelemetryUtteranceId: chain.TelemetryUtteranceId,
                StoppedUtteranceId: finalUtteranceId,
                IsTimeout: false,
                IsError: true,
                IsCompleted: false,
                ItemId: f.ItemId,
                Transcript: null,
                Metrics: null,
                TimeoutGeneration: 0,
                TimeoutElapsedMs: 0.0,
                ErrorCode: f.ErrorCode,
                ErrorMessage: f.ErrorMessage ?? "Transcription failed",
                EmitSpeechStoppedFirst: false,
                SpeechStoppedUtteranceId: null,
                SpeechStoppedMetrics: null);
        }
        else if (readyTexts.Count > 0 || sawAnyReady)
        {
            string mergedText = readyTexts.Count > 0 ? JoinContinuationSegments(readyTexts) : string.Empty;
            SpeechUtteranceMetrics? mergedMetrics = MergeUtteranceMetrics(readyMetrics) ?? chain.LatestTentativeMetrics;
            if (mergedMetrics is not null && chain.Segments.Any(s => s.TranscriptRepaired))
                mergedMetrics = mergedMetrics with { TranscriptRepaired = true };
            if (!string.IsNullOrEmpty(finalItemId) && !string.IsNullOrEmpty(finalUtteranceId))
                StoreUtteranceAliasLocked(finalItemId, finalUtteranceId);
            MarkUtteranceCompletedLocked(finalUtteranceId);
            result = new ChainTerminalEmission(
                TelemetryUtteranceId: chain.TelemetryUtteranceId,
                StoppedUtteranceId: finalUtteranceId,
                IsTimeout: false,
                IsError: false,
                IsCompleted: true,
                ItemId: finalItemId,
                Transcript: mergedText,
                Metrics: mergedMetrics,
                TimeoutGeneration: 0,
                TimeoutElapsedMs: 0.0,
                ErrorCode: null,
                ErrorMessage: null,
                EmitSpeechStoppedFirst: false,
                SpeechStoppedUtteranceId: null,
                SpeechStoppedMetrics: null);
        }

        if (result is not null && trackTerminalDispatch)
            _inFlightTerminalDispatchCount++;
        return result;
    }

    private void EmitChainTerminalOutcome(ChainTerminalEmission emission)
    {
        try
        {
            if (Volatile.Read(ref _stopped) != 0 || Volatile.Read(ref _disposed) != 0)
                return;

            if (emission.EmitSpeechStoppedFirst)
            {
                SpeechStoppedWithContext?.Invoke(
                    emission.SpeechStoppedUtteranceId,
                    string.Empty,
                    null,
                    emission.SpeechStoppedMetrics,
                    null);
                SpeechStopped?.Invoke(null, emission.SpeechStoppedMetrics, null);
            }

            if (emission.IsTimeout)
            {
                AsrCommitTimedOut?.Invoke(
                    emission.StoppedUtteranceId ?? string.Empty,
                    emission.ItemId,
                    emission.TimeoutGeneration,
                    emission.TimeoutElapsedMs);
                return;
            }

            if (emission.IsError)
            {
                TranscriptionErrorReceived?.Invoke(
                    emission.ErrorCode ?? "transcription_failed",
                    emission.ErrorMessage ?? "Transcription failed",
                    emission.ItemId ?? emission.TelemetryUtteranceId);
                return;
            }

            if (emission.IsCompleted)
            {
                string itemId = emission.ItemId ?? string.Empty;
                string transcript = emission.Transcript ?? string.Empty;
                string canonicalUid = !string.IsNullOrWhiteSpace(emission.StoppedUtteranceId)
                    ? emission.StoppedUtteranceId!
                    : (!string.IsNullOrWhiteSpace(itemId) ? itemId : _telemetry.AllocateUtteranceId());

                CompletedTranscriptReceived?.Invoke(itemId, transcript, emission.Metrics);
                if (transcript.Length > 0)
                {
                    TranscriptReceived?.Invoke(new VoiceTranscriptEvent(
                        canonicalUid,
                        transcript,
                        IsFinal: true,
                        UtteranceMetrics: emission.Metrics,
                        ItemId: itemId,
                        Kind: VoiceTranscriptEventKind.Completed));
                }
            }
        }
        finally
        {
            lock (_stateLock)
                _inFlightTerminalDispatchCount = Math.Max(0, _inFlightTerminalDispatchCount - 1);
        }
    }

    /// <summary>
    /// Strict ownership rollback when a commit transmission throws after suspension: requires positive match on
    /// BOTH <paramref name="commitGen"/> and <paramref name="slotToken"/> so stale send errors NEVER reset a
    /// younger utterance's VAD, UID, or pending slots (PR #125 P1 #2).
    /// </summary>
    private void HandleCommitSendFailureLocked(
        Guid slotToken,
        ulong commitGen,
        PendingCommitSlot? removedSlot,
        ref List<CancellationTokenSource>? toCancel,
        ref List<(string Uid, SpeechDiscardReason Reason)>? discards)
    {
        int idx = FindChainIndexBySlotTokenLocked(slotToken, expectedGeneration: commitGen);
        if (idx >= 0)
        {
            var chain = _continuationChains[idx];
            _continuationChains.RemoveAt(idx);
            foreach (Guid otherToken in chain.PendingSlotTokens())
            {
                if (otherToken != slotToken)
                    QuarantinePendingCommitSlotLocked(otherToken, ref toCancel);
            }
            if (chain.IsActiveCapture)
                AbortActiveCaptureOnPrefixLossLocked(chain, commitGen);
            if (!chain.TerminalEmitted)
            {
                chain.TerminalEmitted = true;
                QueueDiscardLocked(ref discards, chain.TelemetryUtteranceId, SpeechDiscardReason.CommitFailed);
            }
            return;
        }

        if (removedSlot is not null)
            QueueDiscardLocked(ref discards, removedSlot.Context.UtteranceId, SpeechDiscardReason.CommitFailed);
    }

    private bool ShouldIsolateTaintedGenerationIntoDormancyLocked() =>
        _outboundSenderOverride is null &&
        Volatile.Read(ref _stopped) == 0 &&
        Volatile.Read(ref _disposed) == 0 &&
        ConnectionState == VoiceConnectionState.Ready &&
        OldestSuppressedSequenceForCurrentGenerationLocked() is not null &&
        _pendingCommitSlots.Count == 0 &&
        _continuationChains.Count == 0 &&
        !IsLocalVadSpeakingLocked() &&
        !_serverVadSpeechActive &&
        _directSendTail.IsCompleted;

    private void TriggerTaintedGenerationDormancyIsolation()
    {
        IVoiceSocketAdapter? socketToClose = null;
        CancellationTokenSource? ctsToClose = null;
        List<CancellationTokenSource>? toCancel = null;
        lock (_stateLock)
        {
            if (!ShouldIsolateTaintedGenerationIntoDormancyLocked())
                return;
            socketToClose = _socket;
            ctsToClose = _socketCts;
            _socket = null;
            _socketCts = null;
            _activeConnectionGeneration = null;
            _socketGeneration++;
            _oldestUnacknowledgedSuppressedCommit = null;
            _suppressedUnboundCommitQueue.Clear();
            CancelDirectDormancyTimerLocked();
            CancelStallReconnectLocked(ref toCancel);
        }
        CancelAllCts(toCancel);
        if (ctsToClose is not null)
        {
            try { ctsToClose.Cancel(); ctsToClose.Dispose(); } catch { }
        }
        if (socketToClose is not null)
        {
            _ = Task.Run(async () =>
            {
                try { await socketToClose.DisposeAsync().ConfigureAwait(false); } catch { }
            });
            SetConnectionState(VoiceConnectionState.Hibernating);
        }
    }

    private void RecordDroppedEmptyCommitTelemetry(int bufferedBytes, string commitReason, string? utteranceId)
    {
        var fields = new Dictionary<string, object?>
        {
            ["buffered_bytes"] = bufferedBytes,
            ["min_commit_bytes"] = MinimumCommitBytes,
            ["commit_reason"] = commitReason
        };
        if (!string.IsNullOrWhiteSpace(utteranceId))
            fields["utterance_id"] = utteranceId.Trim();
        _telemetry.RecordEvent("voice.asr_pending_commit_dropped_empty", 0, fields);
    }

    private void AbortActiveCaptureOnPrefixLossLocked(ContinuationUtteranceChain chain, ulong expectedGen)
    {
        if (chain.OwnerCapture is { } owner)
            owner.Phrase.PrefixAborted = true;

        if (_connectionGeneration == expectedGen &&
            _activeDirectCapture is { } activeCapture &&
            (string.Equals(activeCapture.Uid, chain.TelemetryUtteranceId, StringComparison.Ordinal) ||
             (chain.OwnerCapture is not null && ReferenceEquals(activeCapture.Phrase, chain.OwnerCapture.Phrase))))
        {
            // #148: Suppress remaining spoken tail until real VAD silence & cancel already-queued phrase frames.
            activeCapture.Phrase.PrefixAborted = true;
            _hybridVad?.ResetAfterTransportLoss();
            _activeShadow.Reset();
            _activeDirectCapture = null;
        }
    }

    private void PromoteFinalizedChainIfAlive(
        Guid chainId,
        ulong expectedGen,
        double? endpointLatencyMs,
        SpeechUtteranceMetrics? fallbackMetrics,
        SmartTurnProbeResult? smartTurnProbe,
        string promotionReason,
        double promotionNow)
    {
        ChainPromotionDispatch? promo = null;
        lock (_stateLock)
        {
            if (_connectionGeneration != expectedGen)
                return;
            int idx = FindChainIndexByIdLocked(chainId, expectedGen);
            if (idx >= 0 && _continuationChains[idx].Segments.Count > 0)
            {
                promo = PrepareChainPromotionLocked(
                    idx,
                    endpointLatencyMs,
                    fallbackMetrics,
                    smartTurnProbe,
                    promotionReason,
                    promotionNow);
            }
        }
        if (promo is { } p)
            CompleteChainPromotionDispatch(p);
    }

    private async Task PromoteChainAndClearResidualAsync(
        Guid chainId,
        ulong expectedGen,
        double? endpointLatencyMs,
        double? preservedLatencyMs,
        string promotionReason,
        string clearReason,
        CancellationToken ct)
    {
        // Promote valid committed prefix A1 FIRST while still holding the serialized _directSendTail slot so an
        // already-Ready A1 is never discarded if clearing subsequent noise/short-tail audio drops the socket,
        // while keeping _directSendTail closed until the residual clear completes or fences the dirty buffer.
        ChainPromotionDispatch? promo = null;
        lock (_stateLock)
        {
            int idx = FindChainIndexByIdLocked(chainId, expectedGen);
            if (idx >= 0 && _continuationChains[idx].Segments.Count > 0)
            {
                promo = PrepareChainPromotionLocked(
                    idx,
                    endpointLatencyMs,
                    fallbackMetrics: null,
                    smartTurnProbe: null,
                    promotionReason: promotionReason,
                    now: _nowProvider(),
                    preservedLatencyMs: preservedLatencyMs);
            }
        }
        try
        {
            if (promo is { } p)
                CompleteChainPromotionDispatch(p);
        }
        finally
        {
            // P2 #7: Subscriber exceptions during promotion dispatch MUST NOT skip residual clear/dirty isolation!
            await SendDirectResidualClearAsync(expectedGen, clearReason, ct).ConfigureAwait(false);
        }
    }

    private void ScheduleOrderedDirectResidualClearLocked(ulong expectedGeneration, string reason)
    {
        if (_activeOutbox is not null ||
            Volatile.Read(ref _stopped) != 0 ||
            _connectionGeneration != expectedGeneration)
        {
            return;
        }

        // R4 P1 #1: Always enqueue behind _directSendTail without early byte-count short-circuit so an
        // in-flight continuation append whose bytes credit after SendRawJsonDirectAsync returns is still cleared!
        var clearSlot = ReserveDirectSendSlotLocked();
        _ = Task.Run(async () =>
        {
            try
            {
                await clearSlot.Previous.ConfigureAwait(false);
                await SendDirectResidualClearAsync(expectedGeneration, reason, CancellationToken.None).ConfigureAwait(false);
            }
            finally
            {
                clearSlot.Gate.TrySetResult();
            }
        });
    }

    private async Task SendTentativeCommitDirectAsync(
        Guid chainId,
        Guid slotToken,
        string utteranceId,
        ulong expectedGen,
        string? telemetryUtteranceId,
        SpeechUtteranceMetrics? metrics,
        PartialASRShadowSnapshot? preCommitSnapshot,
        string? preferredItemId,
        string commitReason,
        CancellationToken ct)
    {
        double commitAt = _nowProvider();
        PartialASRShadowSnapshot snapshot = (preCommitSnapshot ?? new PartialASRShadowSnapshot()).WithCommitTimestamp(commitAt);
        ulong commitGen;
        List<CancellationTokenSource>? evictedCts = null;
        List<(string Uid, SpeechDiscardReason Reason)>? shortDiscards = null;
        int? droppedShortBytes = null;
        bool retainedPrefixGuardAfterShortDrop = false;
        bool dirtyRejected = false;
        string? dropTelemetryUid = null;
        bool registered = false;

        lock (_stateLock)
        {
            commitGen = _connectionGeneration;
            int chainIdx = FindChainIndexByIdLocked(chainId, expectedGen);
            if (chainIdx < 0 || commitGen != expectedGen)
                return;

            var chain = _continuationChains[chainIdx];
            int segIdx = chain.FindPendingSlotIndex(slotToken);
            if (segIdx < 0)
                return;

            // P1 #1: Only segments strictly BEFORE slotToken (segIdx > 0) constitute a valid committed prefix;
            // if segIdx == 0 (first segment A1) is dropped, any later preallocated A2 MUST be aborted with the chain!
            bool hasEarlierPrefix = segIdx > 0;
            if (IsDirectBufferDirtyLocked(commitGen))
            {
                dirtyRejected = true;
                if (hasEarlierPrefix)
                {
                    // R3 P1 #2/#3: Per-segment TentativeMetadata auto-restores prefix metadata; leave chain.Phase
                    // intact so neither SpeakingNextSegment (A3 resumed) nor Finalized (Flush) is ever downgraded!
                    chain.RemovePendingSlotToken(slotToken);
                }
                else
                {
                    _continuationChains.RemoveAt(chainIdx);
                    foreach (Guid otherToken in chain.PendingSlotTokens())
                    {
                        if (otherToken != slotToken)
                            QuarantinePendingCommitSlotLocked(otherToken, ref evictedCts);
                    }
                    AbortActiveCaptureOnPrefixLossLocked(chain, commitGen);
                    if (!chain.TerminalEmitted)
                    {
                        chain.TerminalEmitted = true;
                        QueueDiscardLocked(ref shortDiscards, chain.TelemetryUtteranceId ?? telemetryUtteranceId ?? utteranceId, SpeechDiscardReason.CommitFailed);
                    }
                }
            }
            else if (_directOutboundAudioBytes < MinimumCommitBytes)
            {
                droppedShortBytes = _directOutboundAudioBytes;
                dropTelemetryUid = chain.TelemetryUtteranceId ?? telemetryUtteranceId ?? utteranceId;
                if (hasEarlierPrefix)
                {
                    // R3 P1 #2/#3: Per-segment TentativeMetadata auto-restores prefix metadata; leave chain.Phase untouched!
                    chain.RemovePendingSlotToken(slotToken);
                    retainedPrefixGuardAfterShortDrop = true;
                }
                else
                {
                    _continuationChains.RemoveAt(chainIdx);
                    foreach (Guid otherToken in chain.PendingSlotTokens())
                    {
                        if (otherToken != slotToken)
                            QuarantinePendingCommitSlotLocked(otherToken, ref evictedCts);
                    }
                    AbortActiveCaptureOnPrefixLossLocked(chain, commitGen);
                    if (!chain.TerminalEmitted)
                    {
                        chain.TerminalEmitted = true;
                        QueueDiscardLocked(ref shortDiscards, dropTelemetryUid, SpeechDiscardReason.ShortBurst);
                    }
                }
            }
            else
            {
                if (!string.IsNullOrWhiteSpace(preferredItemId))
                    StoreUtteranceAliasLocked(preferredItemId, utteranceId);
                RegisterPendingCommitSlotLocked(
                    slotToken,
                    new CommittedTurnContext(utteranceId, metrics, snapshot),
                    preboundItemId: null,
                    commitAt,
                    commitReason: commitReason,
                    ref evictedCts);
                chain.ConnectionGeneration = commitGen;
                registered = true;
            }
        }
        CancelAllCts(evictedCts);
        EmitDiscards(shortDiscards);

        if (dirtyRejected)
            return;

        if (droppedShortBytes is { } shortBytes)
        {
            RecordDroppedEmptyCommitTelemetry(shortBytes, commitReason, dropTelemetryUid);
            if (shortBytes > 0)
            {
                // P1 #3: If clearing a dropped 2nd tentative segment fails (override or live socket), converge the
                // already-committed prefix A1 BEFORE marking dirty / closing the live socket so A1 is never stranded or lost!
                Func<Task>? promotePrefixOnClearFailure = retainedPrefixGuardAfterShortDrop
                    ? () =>
                    {
                        ChainPromotionDispatch? fallbackPromo = null;
                        lock (_stateLock)
                        {
                            int idx = FindChainIndexByIdLocked(chainId, commitGen);
                            if (idx >= 0)
                            {
                                var c = _continuationChains[idx];
                                // R2 P1 #4: Prune any unsent preallocated trailing segments (e.g. A3 queued behind this
                                // held _directSendTail slot) BEFORE promoting committed prefix A1 so Ready A1 converges
                                // immediately and A3's PrefixAborted cleanup cannot delete A1!
                                c.Segments.RemoveAll(seg => seg.IsPending && !_pendingCommitSlots.Any(s => s.Token == seg.SlotToken));
                                AbortActiveCaptureOnPrefixLossLocked(c, commitGen);
                                if (c.Segments.Count > 0)
                                {
                                    fallbackPromo = PrepareChainPromotionLocked(
                                        idx,
                                        endpointLatencyMs: null,
                                        fallbackMetrics: null,
                                        smartTurnProbe: null,
                                        promotionReason: "continuation_short_tail_dropped",
                                        now: _nowProvider());
                                }
                            }
                        }
                        if (fallbackPromo is { } fp)
                            CompleteChainPromotionDispatch(fp);
                        return Task.CompletedTask;
                    }
                    : null;
                await SendDirectResidualClearAsync(commitGen, "short_tentative_commit", ct, promotePrefixOnClearFailure).ConfigureAwait(false);
            }
            return;
        }
        if (!registered)
            return;

        bool sent;
        try
        {
            double sendTimeoutSec = _commitFinalTimeoutSeconds > 0.0 ? _commitFinalTimeoutSeconds : 10.0;
            using var commitSendCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            commitSendCts.CancelAfter(TimeSpan.FromSeconds(sendTimeoutSec));
            sent = await SendRawJsonDirectAsync("""{"type":"input_audio_buffer.commit"}""", commitSendCts.Token, commitGen).ConfigureAwait(false);
        }
        catch
        {
            List<CancellationTokenSource>? failCancels = null;
            List<(string Uid, SpeechDiscardReason Reason)>? failDiscards = null;
            lock (_stateLock)
            {
                var failed = RemovePendingCommitSlotByTokenLocked(slotToken, ref failCancels, expectedGeneration: commitGen);
                HandleCommitSendFailureLocked(slotToken, commitGen, failed, ref failCancels, ref failDiscards);
                MarkDirectBufferDirtyIfUnflushedLocked(commitGen);
            }
            CancelAllCts(failCancels);
            EmitDiscards(failDiscards);
            return;
        }

        if (!sent)
        {
            List<CancellationTokenSource>? unsentCancels = null;
            List<(string Uid, SpeechDiscardReason Reason)>? unsentDiscards = null;
            lock (_stateLock)
            {
                var unsent = RemovePendingCommitSlotByTokenLocked(slotToken, ref unsentCancels, expectedGeneration: commitGen);
                HandleCommitSendFailureLocked(slotToken, commitGen, unsent, ref unsentCancels, ref unsentDiscards);
                MarkDirectBufferDirtyIfUnflushedLocked(commitGen);
            }
            CancelAllCts(unsentCancels);
            EmitDiscards(unsentDiscards);
            return;
        }

        // Reset server-buffer byte counter and arm per-segment deadline strictly AFTER transmission succeeds!
        lock (_stateLock)
        {
            if (_connectionGeneration == commitGen)
                ResetDirectBufferBytesLocked();
            StartPendingCommitSlotDeadlineLocked(slotToken);
        }
    }

    private async Task SendFinalSegmentCommitIntoChainAsync(
        Guid chainId,
        Guid slotToken,
        string utteranceId,
        ulong expectedGen,
        SpeechUtteranceMetrics? metrics,
        PartialASRShadowSnapshot? preCommitSnapshot,
        double? endpointLatencyMs,
        SmartTurnProbeResult? smartTurnProbe,
        string? preferredItemId,
        string? telemetryUtteranceId,
        string commitReason,
        CancellationToken ct)
    {
        double commitAt = _nowProvider();
        PartialASRShadowSnapshot snapshot = (preCommitSnapshot ?? new PartialASRShadowSnapshot()).WithCommitTimestamp(commitAt);
        ulong commitGen;
        List<CancellationTokenSource>? evictedCts = null;
        List<(string Uid, SpeechDiscardReason Reason)>? shortDiscards = null;
        ChainPromotionDispatch? shortTailPromotion = null;
        int? droppedShortBytes = null;
        bool dirtyRejected = false;
        string? dropTelemetryUid = null;
        bool registered = false;

        lock (_stateLock)
        {
            commitGen = _connectionGeneration;
            int idx = FindChainIndexByIdLocked(chainId, expectedGen);
            if (idx < 0 || commitGen != expectedGen)
                return;

            var chain = _continuationChains[idx];
            int segIdx = chain.FindPendingSlotIndex(slotToken);
            if (segIdx < 0)
                return;

            bool hasEarlierPrefix = segIdx > 0;
            if (IsDirectBufferDirtyLocked(commitGen))
            {
                dirtyRejected = true;
                if (hasEarlierPrefix)
                {
                    chain.RemovePendingSlotToken(slotToken);
                    shortTailPromotion = PrepareChainPromotionLocked(
                        idx,
                        endpointLatencyMs,
                        fallbackMetrics: null,
                        smartTurnProbe: smartTurnProbe,
                        promotionReason: "continuation_dirty_buffer_dropped",
                        now: commitAt);
                }
                else
                {
                    _continuationChains.RemoveAt(idx);
                    AbortActiveCaptureOnPrefixLossLocked(chain, commitGen);
                    if (!chain.TerminalEmitted)
                    {
                        chain.TerminalEmitted = true;
                        QueueDiscardLocked(ref shortDiscards, chain.TelemetryUtteranceId ?? telemetryUtteranceId ?? utteranceId, SpeechDiscardReason.CommitFailed);
                    }
                }
            }
            else if (_directOutboundAudioBytes < MinimumCommitBytes)
            {
                droppedShortBytes = _directOutboundAudioBytes;
                dropTelemetryUid = chain.TelemetryUtteranceId ?? telemetryUtteranceId ?? utteranceId;
                if (hasEarlierPrefix)
                {
                    chain.RemovePendingSlotToken(slotToken);
                    shortTailPromotion = PrepareChainPromotionLocked(
                        idx,
                        endpointLatencyMs,
                        fallbackMetrics: null,
                        smartTurnProbe: smartTurnProbe,
                        promotionReason: "continuation_short_tail_dropped",
                        now: commitAt);
                }
                else
                {
                    _continuationChains.RemoveAt(idx);
                    AbortActiveCaptureOnPrefixLossLocked(chain, commitGen);
                    if (!chain.TerminalEmitted)
                    {
                        chain.TerminalEmitted = true;
                        QueueDiscardLocked(ref shortDiscards, dropTelemetryUid, SpeechDiscardReason.ShortBurst);
                    }
                }
            }
            else
            {
                if (!string.IsNullOrWhiteSpace(preferredItemId))
                    StoreUtteranceAliasLocked(preferredItemId, utteranceId);

                RegisterPendingCommitSlotLocked(
                    slotToken,
                    new CommittedTurnContext(utteranceId, metrics, snapshot),
                    preboundItemId: null,
                    commitAt,
                    commitReason: commitReason,
                    ref evictedCts);

                chain.ConnectionGeneration = commitGen;
                chain.Phase = ContinuationChainPhase.Finalized;
                chain.StoppedUtteranceId = utteranceId;
                registered = true;
            }
        }
        CancelAllCts(evictedCts);
        EmitDiscards(shortDiscards);

        if (dirtyRejected)
        {
            if (shortTailPromotion is { } dirtyPromo)
                CompleteChainPromotionDispatch(dirtyPromo);
            return;
        }

        if (droppedShortBytes is { } shortBytes)
        {
            RecordDroppedEmptyCommitTelemetry(shortBytes, commitReason, dropTelemetryUid);
            // Converge valid prefix A1 FIRST while still holding _directSendTail, and guarantee residual clear
            // via finally even if a SpeechStopped/Final subscriber throws (P2 #7).
            try
            {
                if (shortTailPromotion is { } shortPromo)
                    CompleteChainPromotionDispatch(shortPromo);
            }
            finally
            {
                if (shortBytes > 0)
                    await SendDirectResidualClearAsync(commitGen, "short_continuation_final_commit", ct).ConfigureAwait(false);
            }
            return;
        }
        if (!registered)
            return;

        bool sent;
        try
        {
            double sendTimeoutSec = _commitFinalTimeoutSeconds > 0.0 ? _commitFinalTimeoutSeconds : 10.0;
            using var commitSendCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            commitSendCts.CancelAfter(TimeSpan.FromSeconds(sendTimeoutSec));
            sent = await SendRawJsonDirectAsync("""{"type":"input_audio_buffer.commit"}""", commitSendCts.Token, commitGen).ConfigureAwait(false);
        }
        catch
        {
            List<CancellationTokenSource>? failCancels = null;
            List<(string Uid, SpeechDiscardReason Reason)>? failDiscards = null;
            lock (_stateLock)
            {
                var failed = RemovePendingCommitSlotByTokenLocked(slotToken, ref failCancels, expectedGeneration: commitGen);
                HandleCommitSendFailureLocked(slotToken, commitGen, failed, ref failCancels, ref failDiscards);
                MarkDirectBufferDirtyIfUnflushedLocked(commitGen);
            }
            CancelAllCts(failCancels);
            EmitDiscards(failDiscards);
            return;
        }

        if (!sent)
        {
            List<CancellationTokenSource>? unsentCancels = null;
            List<(string Uid, SpeechDiscardReason Reason)>? unsentDiscards = null;
            lock (_stateLock)
            {
                var unsent = RemovePendingCommitSlotByTokenLocked(slotToken, ref unsentCancels, expectedGeneration: commitGen);
                HandleCommitSendFailureLocked(slotToken, commitGen, unsent, ref unsentCancels, ref unsentDiscards);
                MarkDirectBufferDirtyIfUnflushedLocked(commitGen);
            }
            CancelAllCts(unsentCancels);
            EmitDiscards(unsentDiscards);
            return;
        }

        ChainPromotionDispatch? dispatch = null;
        lock (_stateLock)
        {
            if (_connectionGeneration == commitGen)
                ResetDirectBufferBytesLocked();
            StartPendingCommitSlotDeadlineLocked(slotToken);
            int idx = FindChainIndexByIdLocked(chainId, commitGen);
            if (idx >= 0)
            {
                var chain = _continuationChains[idx];
                if (!chain.PromotionPrepared && !chain.SpeechStoppedDispatched && !chain.TerminalEmitted)
                {
                    chain.PromotionPrepared = true;
                    var segMetrics = new List<SpeechUtteranceMetrics>(chain.Segments.Count);
                    foreach (var seg in chain.Segments)
                    {
                        if (seg.Metrics is { } m)
                            segMetrics.Add(m);
                    }
                    SpeechUtteranceMetrics? mergedMetrics = MergeUtteranceMetrics(segMetrics) ?? metrics;
                    string stoppedPartial = ComposeStoppedPartialLocked(chain, snapshot.EffectiveStoppedLatestPartial);
                    string canonicalStopId = chain.TelemetryUtteranceId ?? utteranceId;
                    if (!string.IsNullOrEmpty(canonicalStopId))
                    {
                        _lastSpeechStoppedItemId = canonicalStopId;
                        StoreStoppedPartialLocked(canonicalStopId, stoppedPartial);
                    }
                    if (mergedMetrics is not null)
                        _lastSpeechStoppedMetrics = mergedMetrics;

                    dispatch = new ChainPromotionDispatch(
                        chain.Id,
                        commitGen,
                        chain.TelemetryUtteranceId,
                        canonicalStopId,
                        stoppedPartial,
                        endpointLatencyMs,
                        mergedMetrics,
                        smartTurnProbe,
                        TelemetryFields: null);
                }
            }
        }

        if (dispatch is { } d)
            CompleteChainPromotionDispatch(d);
    }

    /// <summary>
    /// Live <see cref="RunAsync"/> audio loop used strictly when a Smart-Turn <see cref="IAcousticTurnPredictor"/>
    /// is configured with <see cref="HybridVoiceActivityDetector"/>, unifying live WebSocket capture with the
    /// exact same 800ms tentative commit + 400ms continuation guard engine as Direct mode while keeping
    /// predictor-less 700ms <see cref="AcousticTurnDetector"/> sessions 100% untouched.
    /// </summary>
    private async Task RunHybridVadLiveAudioLoopAsync(IAsyncEnumerable<byte[]> audioStream, CancellationToken ct)
    {
        var frameScratch = new byte[FrameBytes20ms];
        int frameFilled = 0;
        long lastObservedMuteEpoch = Volatile.Read(ref _muteEpoch);

        await foreach (byte[] chunk in audioStream.WithCancellation(ct).ConfigureAwait(false))
        {
            ct.ThrowIfCancellationRequested();
            if (Volatile.Read(ref _stopped) != 0)
                break;

            long currentMuteEpoch = Volatile.Read(ref _muteEpoch);
            if (currentMuteEpoch != lastObservedMuteEpoch)
            {
                // PR #125 Round-1 P1 #4: Drop any stale partial 20ms scratch frame across mute epochs!
                lastObservedMuteEpoch = currentMuteEpoch;
                frameFilled = 0;
            }
            if (Muted)
            {
                frameFilled = 0;
                continue;
            }

            if (chunk is null || chunk.Length == 0)
                continue;

            int offset = 0;
            while (offset < chunk.Length)
            {
                if (Muted || Volatile.Read(ref _muteEpoch) != currentMuteEpoch)
                {
                    lastObservedMuteEpoch = Volatile.Read(ref _muteEpoch);
                    frameFilled = 0;
                    break;
                }

                int toCopy = Math.Min(FrameBytes20ms - frameFilled, chunk.Length - offset);
                Buffer.BlockCopy(chunk, offset, frameScratch, frameFilled, toCopy);
                frameFilled += toCopy;
                offset += toCopy;
                if (frameFilled < FrameBytes20ms)
                    continue;
                frameFilled = 0;

                var frameCopy = new byte[FrameBytes20ms];
                Buffer.BlockCopy(frameScratch, 0, frameCopy, 0, FrameBytes20ms);
                try
                {
                    await AppendAudioPcm16Async(frameCopy, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested || Volatile.Read(ref _stopped) != 0)
                {
                    return;
                }
                catch (Exception ex) when (IsDirectTransportFailure(ex))
                {
                    if (ct.IsCancellationRequested || Volatile.Read(ref _stopped) != 0)
                        return;
                    _telemetry.RecordEvent("voice.asr_capture_interrupted", 0,
                        new Dictionary<string, object?> { ["error"] = ex.GetType().Name });
                }
            }
        }

        // PR #125 Round-1 P1 #8: On natural finite-stream EOF (not user cancel/stop), flush any active
        // Hybrid VAD speech/tentative utterance so its Final drains cleanly before shutdown!
        if (!ct.IsCancellationRequested && Volatile.Read(ref _stopped) == 0 && !Muted)
        {
            try { await FlushTurnIfSpeakingAsync(ct).ConfigureAwait(false); }
            catch { }
        }
    }
}
