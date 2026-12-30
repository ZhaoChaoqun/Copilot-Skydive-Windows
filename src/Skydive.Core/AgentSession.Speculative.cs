using System.Diagnostics;

namespace Skydive.Core;

public sealed partial class AgentSession
{
    private const string SpeculativeTriggerSourceTag = "speech_stopped";

    [Flags]
    private enum VoiceUtteranceFlags
    {
        None = 0,
        Stopped = 1 << 0,
        Speculated = 1 << 1,
        MismatchCounted = 1 << 2,
        Resolved = 1 << 3,
        ReviewBound = 1 << 4,
        OnsetBound = 1 << 5
    }

    private sealed class PushToTalkOnset(bool held, long epoch, ulong? promotionId)
    {
        public bool Held { get; } = held;
        public long Epoch { get; set; } = epoch;
        public ulong? PromotionId { get; set; } = promotionId;
    }

    private sealed class VoiceUtteranceLedger
    {
        private const int MaxEntries = 64;
        private readonly Dictionary<string, (VoiceUtteranceFlags Flags, PushToTalkOnset? Onset)> _entries = new(StringComparer.Ordinal);
        private readonly Queue<string> _order = new();

        public bool Contains(string? id, VoiceUtteranceFlags flag)
        {
            if (string.IsNullOrEmpty(id))
                return false;
            return _entries.TryGetValue(id, out var existing) && (existing.Flags & flag) != 0;
        }

        public PushToTalkOnset? Onset(string? id) =>
            id is not null && _entries.TryGetValue(id, out var entry) &&
            (entry.Flags & VoiceUtteranceFlags.Resolved) == 0 ? entry.Onset : null;

        public bool Insert(string? id, VoiceUtteranceFlags flag, PushToTalkOnset? onset = null)
        {
            if (string.IsNullOrEmpty(id))
                return false;
            if (_entries.TryGetValue(id, out var existing))
            {
                if (onset is not null || (existing.Flags & flag) != 0)
                    return false;
                _entries[id] = (existing.Flags | flag, existing.Onset);
                return true;
            }
            _entries[id] = (flag, onset);
            _order.Enqueue(id);
            while (_order.Count > MaxEntries)
            {
                string evicted = _order.Dequeue();
                _entries.Remove(evicted);
            }
            return true;
        }

        public void ResolveAll()
        {
            foreach (string uid in _order)
                _entries[uid] = (VoiceUtteranceFlags.Resolved, null);
        }
    }

    private enum SpeculativeLaunchStatus
    {
        Launching,
        Active,
        Failed,
        Skipped
    }

    private sealed class PendingSpeculativeTurn
    {
        public Guid Token { get; init; }
        public long PublishSequence { get; set; }
        public string? UtteranceId { get; init; }
        public SpeculativeAttemptState Attempt { get; init; } = new();
        public DecisionPlan? Decision { get; init; }
        public string PartialText { get; init; } = string.Empty;
        public string StrictPromotionKey { get; init; } = string.Empty;
        public long TurnEpoch { get; init; }
        public int FrontmostPid { get; init; }
        public nint FrontmostWindowHandle { get; init; }
        public nint DisplayHandle { get; set; }
        public long DisplayTopologyRevision { get; init; }
        public ulong MemoryRevision { get; init; }
        public long DesktopClearRevision { get; init; }
        public double LaunchedAtMonotonic { get; init; }
        public CapturedFrame? Frame { get; set; }
        public bool ReusedWarmedScreenshot { get; set; }
        public long? FrameScreenAccessRevision { get; set; }
        public int PeekedMemoryNoticeCount { get; set; }
        public string? PeekedInterruptedActionSummary { get; set; }
        public string? PeekedVisualSummary { get; set; }
        public string? PeekedUserClearedNotice { get; set; }
        public long PeekedUserClearedNoticeRevision { get; set; }
        public string? SpeculativeHeaderWithFrame { get; set; }
        public CursorSpeedPreset LaunchCursorSpeed { get; set; }
        public SpeculativeLaunchStatus LaunchStatus { get; set; } = SpeculativeLaunchStatus.Launching;
        public Guid? HandleId { get; set; }
        public string? FailureReason { get; set; }
        public CancellationTokenSource? LaunchCts { get; set; }
        public Task? LaunchTask { get; set; }
    }

    private sealed record PromotedSpeculativeContext(
        SpeculativePromotionSnapshot Snapshot,
        CapturedFrame? Frame,
        int PeekedMemoryNoticeCount,
        string? PeekedInterruptedActionSummary,
        string? PeekedVisualSummary = null,
        long ExpectedEpoch = 0,
        double HeadStartMs = 0.0,
        bool RequestDispatched = true,
        string? TelemetryUtteranceId = null,
        ulong? PromotionTaskId = null,
        string? PeekedUserClearedNotice = null,
        long PeekedUserClearedNoticeRevision = 0,
        long ExpectedDesktopClearRevision = 0,
        DecisionPlan? Decision = null,
        long? FrameScreenAccessRevision = null,
        bool ReusedWarmedScreenshot = false,
        string? SpeculativeHeaderWithFrame = null,
        long ExpectedDisplayTopologyRevision = 0,
        uint? ExpectedInputTick = null,
        long? ExpectedDecisionAccessRevision = null)
    {
        public string Trigger => Decision is null ? SpeculativeTriggerSourceTag : DecisionTrigger;
    }

    private readonly object _voiceStateGate = new();
    private readonly object _speculativeGate = new();

    private bool _voiceSessionActive;
    private long _voiceSessionGeneration;
    private bool _voiceMuted;

    private void AdvanceVoiceGeneration()
    {
        Interlocked.Increment(ref _voiceSessionGeneration);
        _decisionOnset = null;
        _requireFreshDecisionOnset = false;
        if (_options.PushToTalkEnabled)
        {
            lock (_speculativeGate)
                _voiceUtteranceLedger.ResolveAll();
        }
        _cloudDecision?.Reset();
        RetirePendingSpeechLocked();
        lock (_turnControlGate)
        {
            InvalidateSteeringWindowLocked();
            _hasDeferredPreemptedVoiceFragments = false;
            _unactedVoiceBuffer.Clear();
        }
    }

    private void RetirePendingSpeechLocked()
    {
        MarkUtteranceResolved(_activeUtteranceId);
        MarkUtteranceResolved(_activeVoiceTelemetryUtteranceId);
        ResolvePreemptedUtterancesLocked();
        _activeUtteranceId = null;
        _activeVoiceTelemetryUtteranceId = null;
        _voiceUtteranceActive = false;
        _awaitingVoiceUtteranceFinal = false;
        _transcriptBuffer = string.Empty;
    }

    /// <summary>
    /// Synchronously advances the voice session generation counter; when <paramref name="markSessionInactive"/> is
    /// <c>true</c> (Host StopVoice/EmergencyStop/Disconnect/Fault), also closes voice admission and invalidates any
    /// armed speech-stopped watchdog synchronously so no timeout callback can sample the new generation or replay
    /// deferred fragments during teardown (PR #129 R7 P1 #3).
    /// </summary>
    public void InvalidateVoiceSessionGeneration(bool markSessionInactive = false)
    {
        InvalidatePendingReviewAndSteering();
        if (!markSessionInactive)
        {
            lock (_voiceStateGate)
                AdvanceVoiceGeneration();
            return;
        }

        CancellationTokenSource? watchdogToCancel;
        lock (_voiceStateGate)
        {
            AdvanceVoiceGeneration();
            _voiceSessionActive = false;
            unchecked { _speechStoppedWatchdogGeneration++; }
            watchdogToCancel = _speechStoppedWatchdogCts;
            _speechStoppedWatchdogCts = null;
        }
        ClearPrefetchedFrame();
        TryCancel(watchdogToCancel);
    }

    private bool CanRevisedBrakeFinalProceedLocked(long initialRouteEpoch) =>
        (_activeTurn is null && TurnEpoch <= initialRouteEpoch + 1) ||
        (_activeTurn is not null && _activeTurn.Epoch <= initialRouteEpoch);
    private int _voiceMutedFlag;
    private bool IsVoiceMutedNow => Volatile.Read(ref _voiceMutedFlag) != 0;
    private bool _voiceUtteranceActive;
    private bool _awaitingVoiceUtteranceFinal;
    private string _transcriptBuffer = string.Empty;
    private string? _activeUtteranceId;
    private string? _activeVoiceTelemetryUtteranceId;
    private readonly HashSet<string> _cancelledUtteranceIds = new(StringComparer.Ordinal);
    private readonly Queue<string> _cancelledUtteranceOrder = new();
    private readonly HashSet<string> _stoppedOrSupersededUtteranceIds = new(StringComparer.Ordinal);
    private readonly Queue<string> _stoppedOrSupersededUtteranceOrder = new();
    private readonly HashSet<string> _preemptedUtteranceIds = new(StringComparer.Ordinal);
    private readonly Queue<string> _preemptedUtteranceOrder = new();
    private int _pendingAnonymousCancelledFinalCount;
    private int _pendingAnonymousPreemptedFinalCount;
    private bool _hasDeferredPreemptedVoiceFragments;
    public const double DefaultSpeechStoppedFinalTimeoutSeconds = 5.0;

    /// <summary>
    /// Aligns <see cref="AgentSession"/>'s fallback foreground HUD watchdog with <c>SKYDIVE_ASR_FINAL_TIMEOUT_SECONDS</c>
    /// so it never fires before (or when disabled alongside) <see cref="PersistentVoiceClient"/>'s authoritative per-utterance deadline (PR #114).
    /// </summary>
    public static double ResolveFallbackSpeechStoppedTimeoutSeconds(Func<string, string?>? envReader = null)
    {
        double? asrOverride = SkydiveEnvConfig.ResolveAsrFinalTimeoutSecondsOverride(envReader);
        if (asrOverride is null)
            return DefaultSpeechStoppedFinalTimeoutSeconds;
        if (asrOverride.Value <= 0.0)
            return 0.0;
        return Math.Max(DefaultSpeechStoppedFinalTimeoutSeconds, asrOverride.Value + 2.0);
    }

    internal double SpeechStoppedFinalTimeoutSeconds = ResolveFallbackSpeechStoppedTimeoutSeconds();
    private CancellationTokenSource? _speechStoppedWatchdogCts;
    private ulong _speechStoppedWatchdogGeneration;

    private sealed class PendingSemanticVerifyState(
        ulong generation,
        PendingSpeculativeTurn pending,
        string finalPrompt,
        string? utteranceId,
        CancellationTokenSource cts)
    {
        public ulong Generation { get; } = generation;
        public PendingSpeculativeTurn Pending { get; } = pending;
        public string FinalPrompt { get; } = finalPrompt;
        public string? UtteranceId { get; } = utteranceId;
        public CancellationTokenSource Cts { get; } = cts;
        public bool InvalidatedSpeculativeOnly { get; set; }
    }

    private PendingSpeculativeTurn? _pendingSpeculativeTurn;
    private readonly VoiceUtteranceLedger _voiceUtteranceLedger = new();
    private int _speculativeMismatchStreak;
    private double? _speculativeMismatchCooldownUntil;
    private CancellationTokenSource? _speculativePromotionCts;
    private ulong _speculativePromotionTaskId;
    private bool _isPromotingSpeculative;
    private PendingSemanticVerifyState? _pendingSemanticVerify;
    private ulong _speculativeSemanticVerifyGeneration;

    internal bool HasPendingSpeculativeTurnForTesting { get { lock (_speculativeGate) return _pendingSpeculativeTurn is not null; } }
    private long _speculativePublishSequence;
    private bool TryPeekPendingSpeculativeForFinal(out PendingSpeculativeTurn? pending, out long publishSequence)
    {
        lock (_speculativeGate)
        {
            pending = _pendingSpeculativeTurn;
            publishSequence = pending?.PublishSequence ?? _speculativePublishSequence;
            return pending is not null;
        }
    }

    private bool IsSpeculativePublishSequenceSupersededLocked(long expectedPublishSequence)
    {
        lock (_speculativeGate)
            return _pendingSpeculativeTurn is not null || _speculativePublishSequence != expectedPublishSequence;
    }
    internal bool HasActiveSpeculativeTurnForTesting { get { lock (_speculativeGate) return _pendingSpeculativeTurn?.LaunchStatus == SpeculativeLaunchStatus.Active; } }
    internal bool IsVerifyingSpeculativeSemanticForTesting { get { lock (_speculativeGate) return _pendingSemanticVerify is not null; } }
    internal bool IsSpeechStoppedWatchdogArmedForTesting { get { lock (_voiceStateGate) return _speechStoppedWatchdogCts is not null; } }
    internal int SpeculativeMismatchStreakForTesting { get { lock (_speculativeGate) return _speculativeMismatchStreak; } }
    internal double? SpeculativeMismatchCooldownUntilForTesting { get { lock (_speculativeGate) return _speculativeMismatchCooldownUntil; } }
    internal string? ActiveUtteranceIdForTesting { get { lock (_voiceStateGate) return _activeUtteranceId; } }
    internal IReadOnlySet<string> CancelledUtteranceIdsForTesting { get { lock (_voiceStateGate) return new HashSet<string>(_cancelledUtteranceIds, StringComparer.Ordinal); } }
    internal int PendingCancelledFinalCountForTesting { get { lock (_voiceStateGate) return _cancelledUtteranceIds.Count + _pendingAnonymousCancelledFinalCount; } }
    internal bool HasDeferredPreemptedVoiceFragmentsForTesting { get { lock (_turnControlGate) return _hasDeferredPreemptedVoiceFragments; } }

    /// <summary>Optional deterministic test override for live active display handle verification (PR #53).</summary>
    internal Func<nint>? ActiveDisplayHandleProviderForTesting { get; set; }
    /// <summary>Optional deterministic test override for live frontmost external window handle verification (PR #53).</summary>
    internal Func<int, nint>? FrontmostWindowHandleProviderForTesting { get; set; }

    private static double DefaultMonotonicSeconds() =>
        Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency;

    // MARK: - Monotonic TTFT Latency Milestones & Streaming Preview State (PR #50)

    private void ResetStreamingPreviewState()
    {
        lock (_streamingPreviewGate)
        {
            _activeStreamingInkTextId = null;
            _activeStreamingInkTextLastPreview = null;
            _dismissedStreamingText1 = false;
            _inFlightFinalizingStreamingInkTextIds.Clear();
            _dismissedStreamingInkTextIds.Clear();
            _streamedPartialProse = null;
        }
    }

    private void HandleStreamingInkTextDismissed(string dismissedLabelId)
    {
        if (string.IsNullOrWhiteSpace(dismissedLabelId))
            return;
        string normalized = dismissedLabelId.Trim().ToLowerInvariant();
        lock (_streamingPreviewGate)
        {
            if (_activeStreamingInkTextId is { } activeId &&
                string.Equals(InkTextRecord.FormatSyncId(activeId), normalized, StringComparison.OrdinalIgnoreCase))
            {
                _activeStreamingInkTextId = null;
                _activeStreamingInkTextLastPreview = null;
                _dismissedStreamingText1 = true;
                _dismissedStreamingInkTextIds.Add(activeId);
            }

            foreach (var inFlightId in _inFlightFinalizingStreamingInkTextIds)
            {
                if (string.Equals(InkTextRecord.FormatSyncId(inFlightId), normalized, StringComparison.OrdinalIgnoreCase))
                    _dismissedStreamingInkTextIds.Add(inFlightId);
            }
        }
    }

    internal bool IsResponseGenerationCurrent(ulong? responseGeneration)
    {
        if (responseGeneration is not { } gen)
            return true;
        lock (_turnControlGate)
            return _activeResponseGeneration == gen;
    }

    private void ResetTurnLatencyMilestones(double? origin = null)
    {
        lock (_latencyGate)
        {
            _activeTurnLatencyOrigin = origin;
            _activeTurnLastMilestoneMs = 0.0;
            _activeTurnLoggedTtfAcknowledge = false;
            _activeTurnLoggedTtfMeaningful = false;
            _activeTurnLoggedTtfAction = false;
        }
    }

    private double MonotonicTurnElapsedMsLocked()
    {
        double now = _monotonicNowProvider();
        double origin = _activeTurnLatencyOrigin ?? now;
        if (!_activeTurnLatencyOrigin.HasValue)
            _activeTurnLatencyOrigin = origin;
        double rawMs = Math.Max(0.0, (now - origin) * 1000.0);
        double monoMs = Math.Max(_activeTurnLastMilestoneMs, rawMs);
        _activeTurnLastMilestoneMs = monoMs;
        return Math.Round(monoMs, 1, MidpointRounding.AwayFromZero);
    }

    private void EmitTurnTtfAcknowledgeIfNeeded(int turnId, string source)
    {
        Dictionary<string, object?>? fields = null;
        lock (_latencyGate)
        {
            if (_activeTurnLoggedTtfAcknowledge)
                return;
            _activeTurnLoggedTtfAcknowledge = true;
            double ms = MonotonicTurnElapsedMsLocked();
            fields = new Dictionary<string, object?>
            {
                ["ms_since_turn_start"] = ms,
                ["source"] = source
            };
            if (string.Equals(source, "voice", StringComparison.Ordinal) && _lastSpeechStoppedAtMonotonic is { } stoppedAt)
            {
                double sinceStopMs = Math.Max(0.0, (_monotonicNowProvider() - stoppedAt) * 1000.0);
                if (sinceStopMs < 30_000.0)
                    fields["ms_since_speech_stop"] = Math.Round(sinceStopMs, 1, MidpointRounding.AwayFromZero);
            }
            _lastSpeechStoppedAtMonotonic = null;
        }
        _telemetry.RecordEvent("turn.ttf_acknowledge", turnId, fields);
    }

    private void EmitTurnTtfMeaningfulIfNeeded(int turnId, string kind, bool streamed)
    {
        double ms;
        lock (_latencyGate)
        {
            if (_activeTurnLoggedTtfMeaningful)
                return;
            _activeTurnLoggedTtfMeaningful = true;
            ms = MonotonicTurnElapsedMsLocked();
        }
        _transcriptFeedback.ClearIfAcknowledged();
        _telemetry.RecordEvent("turn.ttf_meaningful", turnId, new Dictionary<string, object?>
        {
            ["first_visible_glyph_ms"] = ms,
            ["kind"] = kind,
            ["streamed"] = streamed
        });
    }

    private void EmitTurnTtfActionIfNeeded(int turnId, string tool)
    {
        double ms;
        lock (_latencyGate)
        {
            if (_activeTurnLoggedTtfAction)
                return;
            _activeTurnLoggedTtfAction = true;
            ms = MonotonicTurnElapsedMsLocked();
        }
        _transcriptFeedback.ClearIfAcknowledged();
        _telemetry.RecordEvent("turn.ttf_action", turnId, new Dictionary<string, object?>
        {
            ["first_external_action_ms"] = ms,
            ["tool"] = tool
        });
    }

    // MARK: - Voice Lifecycle, Item-ID Cancellation Hygiene & 200ms Transcript Feedback (PR #50 + PR #53)

    public void OnVoiceSessionStarted()
    {
        ClearAllPartialBrakes(markResolved: true);
        ReleaseVoiceHolds(discard: true);
        CancelSpeechStoppedWatchdog();
        DiscardPendingSpeculative(reason: "cancelled");
        ResetSpeculativeMismatchBackoff();
        CancelSpeculativePromotionInFlight();
        ClearPrefetchedFrame();
        lock (_voiceStateGate)
        {
            AdvanceVoiceGeneration();
            ResetCancelledUtteranceTracking();
            _voiceSessionActive = true;
            _voiceMuted = false;
            Volatile.Write(ref _voiceMutedFlag, 0);
        }
        lock (_latencyGate)
            _lastSpeechStoppedAtMonotonic = null;
        _transcriptFeedback.Clear();
        _cloudDecision?.WarmUp();
    }

    public void OnVoiceMutedChanged(bool isMuted)
    {
        bool hadActive = HasActiveTurn;
        lock (_voiceStateGate)
        {
            _voiceMuted = isMuted;
            Volatile.Write(ref _voiceMutedFlag, isMuted ? 1 : 0);
            if (isMuted)
                InvalidateVoiceSessionGeneration();
        }

        if (isMuted)
        {
            ResetVoiceAdmissionState(resetSessionClusters: false);
            ClearAllPartialBrakes(markResolved: true);
            ReleaseVoiceHolds(discard: true);
            CancelSpeechStoppedWatchdog();
            DiscardPendingSpeculative(reason: "cancelled");
            CancelSpeculativePromotionInFlight();
            ClearPrefetchedFrame();
            if (!hadActive)
                ClearPendingVoiceTranscriptionHud(cancelAwaitingFinal: true);
        }
    }

    public void OnVoiceDisconnected(string reason)
    {
        _ = reason;
        InvalidateVoiceSessionGeneration(markSessionInactive: true);
        ResetVoiceAdmissionState(resetSessionClusters: true);
        ClearAllPartialBrakes(markResolved: true);
        ReleaseVoiceHolds(discard: true);
        CancelSpeechStoppedWatchdog();
        DiscardPendingSpeculative(reason: "cancelled");
        ResetSpeculativeMismatchBackoff();
        CancelSpeculativePromotionInFlight();
        ResetCancelledUtteranceTracking();
        lock (_voiceStateGate)
        {
            _voiceSessionActive = false;
            _voiceMuted = false;
            Volatile.Write(ref _voiceMutedFlag, 0);
            _voiceUtteranceActive = false;
            _awaitingVoiceUtteranceFinal = false;
            _transcriptBuffer = string.Empty;
        }
        lock (_latencyGate)
            _lastSpeechStoppedAtMonotonic = null;
        _transcriptFeedback.Clear();
        ClearPrefetchedFrame();
    }

    public void OnVoiceTranscriptionError(string message, string? itemId = null)
    {
        _ = message;
        string? normalizedItemId = string.IsNullOrWhiteSpace(itemId) ? null : itemId.Trim();
        _cloudDecision?.Reset(normalizedItemId);
        bool belongsToActive = false;
        bool activeVoice = false;
        bool muted = false;

        // PR #120 + PR #150: Always consume matching PartialBrake, mark correlated UID resolved, and retire
        // pending barge-in state BEFORE any early return; only fail-closed revoke when a real hold exists!
        if (normalizedItemId is not null)
        {
            _ = MatchPartialBrake(normalizedItemId, normalizedItemId, consume: true);
            MarkUtteranceResolved(normalizedItemId);
            if (HasVoiceHold(normalizedItemId))
                FailClosedHoldSyncAndScheduleInterrupt(normalizedItemId, "transcription_error");
            else
                RetirePendingBargeInWithoutHold(normalizedItemId);
        }
        else if (HasAnyVoiceHolds())
        {
            FailClosedHoldSyncAndScheduleInterrupt(null, "uncorrelated_transcription_error");
        }

        lock (_voiceStateGate)
        {
            AbandonFailedDecisionChainLocked(normalizedItemId);
            if (normalizedItemId is not null)
            {
                if (_cancelledUtteranceIds.Contains(normalizedItemId) ||
                    _stoppedOrSupersededUtteranceIds.Contains(normalizedItemId))
                {
                    return;
                }
                if (_activeUtteranceId is not null &&
                    !string.Equals(_activeUtteranceId, normalizedItemId, StringComparison.Ordinal))
                {
                    RecordStoppedOrSupersededUtteranceIdLocked(normalizedItemId);
                    return;
                }
                if (_activeUtteranceId is null && _voiceUtteranceActive)
                {
                    RecordStoppedOrSupersededUtteranceIdLocked(normalizedItemId);
                    return;
                }
                RecordStoppedOrSupersededUtteranceIdLocked(normalizedItemId);
            }
            else if (_voiceUtteranceActive)
            {
                return;
            }

            if (!HasActiveTurn)
            {
                belongsToActive = true;
                _awaitingVoiceUtteranceFinal = false;
                _voiceUtteranceActive = false;
                _activeUtteranceId = null;
                _activeVoiceTelemetryUtteranceId = null;
                _transcriptBuffer = string.Empty;
                activeVoice = _voiceSessionActive;
                muted = _voiceMuted;
            }
        }

        if (belongsToActive)
        {
            CancelSpeechStoppedWatchdog();
            DiscardPendingSpeculative(reason: "cancelled");
            ClearPendingVoiceTranscriptionHud(cancelAwaitingFinal: false);
            UpdateSnapshot(s => s with
            {
                State = activeVoice ? AgentSessionState.Listening : AgentSessionState.Idle,
                StatusText = activeVoice ? (muted ? "已静音" : "正在聆听…") : "Ready",
                LiveTranscript = string.Empty,
                VoiceActive = activeVoice
            });
        }
    }

    /// <summary>
    /// Called when local VAD rejects an utterance as far-field or short-burst so any in-flight speculative
    /// inference launched during that utterance is discarded and the HUD returns cleanly to Listening/Idle.
    /// </summary>
    public void OnVoiceUtteranceRejected(string reason = "cancelled")
    {
        _cloudDecision?.Reset();
        if (HasActiveTurn)
            return;

        CancelSpeechStoppedWatchdog();
        bool activeVoice;
        bool muted;
        ulong capturedGen;
        lock (_voiceStateGate)
        {
            _voiceUtteranceActive = false;
            _awaitingVoiceUtteranceFinal = false;
            _activeUtteranceId = null;
            _activeVoiceTelemetryUtteranceId = null;
            _transcriptBuffer = string.Empty;
            activeVoice = _voiceSessionActive;
            muted = _voiceMuted;
            capturedGen = _speechStoppedWatchdogGeneration;
        }
        DiscardPendingSpeculative(reason: reason);
        // PR #168 R1 P2 #8: PersistentVoiceClient emits SpeechDiscarded(uid, ShortBurst/FarField) followed by
        // anonymous OnVoiceUtteranceRejected; preserve static visual KV warmup across benign VAD rejections!
        ClearPrefetchedFrame(preserveVisualWarmup: true);
        lock (_latencyGate)
            _lastSpeechStoppedAtMonotonic = null;
        _transcriptFeedback.Clear();
        UpdateSnapshot(s => s with
        {
            State = activeVoice ? AgentSessionState.Listening : AgentSessionState.Idle,
            StatusText = activeVoice ? (muted ? "已静音" : "正在聆听…") : "Ready",
            LiveTranscript = string.Empty,
            VoiceActive = activeVoice
        });
        if (activeVoice && !muted)
        {
            long capturedVoiceGen = Volatile.Read(ref _voiceSessionGeneration);
            _ = Task.Run(async () =>
            {
                try
                {
                    await FlushDeferredVoiceFragmentsIfNeededAsync(
                        "newer_utterance_rejected",
                        expectedWatchdogGeneration: capturedGen,
                        expectedVoiceSessionGeneration: capturedVoiceGen).ConfigureAwait(false);
                }
                catch { }
            });
        }
    }

    public bool IsVoiceCommandAdmitted(string? uid)
    {
        if (!_options.PushToTalkEnabled)
            return true;
        lock (_turnControlGate)
        lock (_speculativeGate)
            return _voiceUtteranceLedger.Onset(uid) is { Held: true } onset && OwnsOnsetLocked(onset);
    }

    // A promotion can become an adopted turn between speech onset and the brake.
    // Only that exact promotion (including its formal fallback) may inherit the hold.
    private bool OwnsOnsetLocked(PushToTalkOnset onset) =>
        onset.PromotionId is { } id ? IsSpeculativePromotionTaskCurrent(id) : TurnEpoch == onset.Epoch;

    private List<CancellationTokenSource>? TransferPendingBargeInsOnTurnAdoptLocked(
        ulong? adoptingPromotionId,
        long nextEpoch,
        TurnRunState currentTurn)
    {
        List<CancellationTokenSource>? retiredTimers = null;
        List<string>? toRemove = null;
        lock (_speculativeGate)
        {
            foreach (var (uid, entry) in _pendingBargeIns)
            {
                if (_options.PushToTalkEnabled)
                {
                    if (_voiceUtteranceLedger.Onset(uid) is { } onset)
                    {
                        if (adoptingPromotionId.HasValue && onset.PromotionId == adoptingPromotionId)
                        {
                            onset.Epoch = nextEpoch;
                            onset.PromotionId = null;
                            entry.TurnEpoch = nextEpoch;
                            entry.PromotionTaskId = null;
                        }
                        else
                        {
                            _voiceUtteranceLedger.Insert(uid, VoiceUtteranceFlags.Resolved);
                            (toRemove ??= []).Add(uid);
                            if (entry.HoldTimer is { } timer)
                                (retiredTimers ??= []).Add(timer);
                            continue;
                        }
                    }
                }
                else if (adoptingPromotionId.HasValue && entry.PromotionTaskId == adoptingPromotionId)
                {
                    entry.TurnEpoch = nextEpoch;
                    entry.PromotionTaskId = null;
                }
                else if (!entry.HasActiveHold)
                {
                    // Retire uninherited non-PTT orphan records from earlier completed turns so dropped
                    // terminal callbacks can NEVER accumulate unboundedly across independent turns!
                    _voiceUtteranceLedger.Insert(uid, VoiceUtteranceFlags.Resolved);
                    (toRemove ??= []).Add(uid);
                    continue;
                }

                // Seed #170 continuation-boundary follow-up speech strictly for entries belonging to this
                // adopted promotion/turn (or carrying an active commit hold) so orphan pending UIDs from an
                // earlier completed turn NEVER stall an unrelated new turn!
                bool eligibleForFollowUp =
                    entry.RecordFollowUpSpeech &&
                    (entry.TurnEpoch == nextEpoch || entry.HasActiveHold) &&
                    !string.Equals(uid, currentTurn.InitialVoiceUtteranceId, StringComparison.Ordinal) &&
                    !_voiceUtteranceLedger.Contains(uid, VoiceUtteranceFlags.Resolved) &&
                    (!_options.PushToTalkEnabled || _voiceUtteranceLedger.Onset(uid) is { Held: true });

                if (eligibleForFollowUp)
                    currentTurn.ActiveFollowUpSpeechUids.Add(uid);
            }

            if (toRemove is not null)
            {
                foreach (string uid in toRemove)
                    RemovePendingBargeInLocked(uid, out _);
            }
        }
        return retiredTimers;
    }

    // An unheld utterance may only stop the turn it actually interrupted. Never put a
    // partial brake on the revision path: a growing Final is not a new authorization.
    private bool SuppressPushToTalkInput(string? uid, string text, SpeechUtteranceMetrics? metrics,
        bool final, bool identityVerified, Func<bool>? entryStillValid = null)
    {
        if (!_options.PushToTalkEnabled)
            return false;
        if (!identityVerified || uid is null)
            return true;

        long generation;
        PushToTalkOnset? onset;
        lock (_voiceStateGate)
        {
            if (_disposed || !_voiceSessionActive || _voiceMuted)
                return true;
            generation = _voiceSessionGeneration;
            lock (_speculativeGate)
                onset = _voiceUtteranceLedger.Onset(uid);
        }
        if (onset is null)
            return true;
        if (onset.Held && (IsVoiceCommandAdmitted(uid) ||
            (final && MatchPartialBrake(uid, uid, consume: false))))
            return false;

        bool brake = CreateVoiceRouter().Policy.AllowsBasePeak(metrics?.PeakRms) &&
            (ActiveTurnBargeInGuard.IsStandaloneBrake(text) || VoiceRouter.ClassifySteering(text) == SteeringFragment.Redirect);
        if (!final && !brake)
            return true;
        long? brakingEpoch = brake ? RevokePermitAndDetachBrakingHold(uid,
                () => Volatile.Read(ref _voiceSessionGeneration) == generation && !IsVoiceMutedNow &&
                      (entryStillValid is null || entryStillValid()) && OwnsOnsetLocked(onset) &&
                      (_activeTurn is not null || IsPromotingSpeculative)) : null;
        MarkUtteranceResolved(uid);
        if (brakingEpoch is { } epoch)
            _ = InterruptInternalAsync("voice_ptt_brake", discardSpeechHolds: false, expectedTurnEpoch: epoch);
        else
            ReleaseVoiceHold(uid);
        return true;
    }

    /// <returns>The single-use prefetch revision for an admitted idle onset; null for rejected or busy speech.</returns>
    public long? OnVoiceSpeechStarted(string? utteranceId = null, bool pushToTalkHeld = false)
    {
        CancellationTokenSource? watchdogToCancel;
        CancellationTokenSource? interruptedSemanticCts = null;
        long? onsetRevision = null;
        string? assignedTelemetryUid = null;
        bool shouldHoldCommit = false;
        long onsetVoiceGen = 0;
        long? onsetBusyTurnEpoch = null;

        string? incomingCleanUid = string.IsNullOrWhiteSpace(utteranceId) ? null : utteranceId.Trim();
        var decisionOnset = CaptureDecisionOnset(incomingCleanUid, pushToTalkHeld);
        // PR #120: Clear one-shot anonymous partial brake immediately on a new onset while preserving
        // UID/itemId-keyed pending partial-brake revisions across newer speech onsets.
        lock (_voiceStateGate)
        {
            if (!_voiceSessionActive || _voiceMuted || IsUtteranceResolved(incomingCleanUid))
                return null;
            onsetVoiceGen = _voiceSessionGeneration;
            if (_options.PushToTalkEnabled)
            {
                if (incomingCleanUid is null)
                    return null;
                long? pttBusyEpoch = null;
                lock (_turnControlGate)
                lock (_speculativeGate)
                {
                    ulong? promotion = _activeTurn is null && _isPromotingSpeculative ? _speculativePromotionTaskId : null;
                    if (!_voiceUtteranceLedger.Insert(incomingCleanUid, VoiceUtteranceFlags.OnsetBound,
                            new PushToTalkOnset(pushToTalkHeld, TurnEpoch, promotion)))
                        return null;
                    if (_activeTurn is not null || _isPromotingSpeculative)
                        pttBusyEpoch = TurnEpoch;
                }
                // Publish the hold + optional follow-up speech tracking atomically before releasing _voiceStateGate.
                // Even an unheld utterance may be an urgent brake, but only pushToTalkHeld tracks continuation hold.
                if (pttBusyEpoch is { } pttEpoch)
                {
                    HoldVoiceCommit(
                        incomingCleanUid,
                        90,
                        requireVoiceSessionActive: true,
                        expectedVoiceGeneration: onsetVoiceGen,
                        expectedTurnEpoch: pttEpoch,
                        recordFollowUpSpeech: pushToTalkHeld);
                }
                if (!pushToTalkHeld)
                    return null;
            }
            _requireFreshDecisionOnset = false;
            _hasAnonymousPartialBrake = false;
            watchdogToCancel = DetachSpeechStoppedWatchdogLocked();
            assignedTelemetryUid = incomingCleanUid ?? _telemetry.AllocateUtteranceId();
            bool turnBusy;
            lock (_turnControlGate)
            {
                turnBusy = _activeTurn is not null || IsPromotingSpeculative;
                if (turnBusy)
                    onsetBusyTurnEpoch = TurnEpoch;
            }
            shouldHoldCommit = turnBusy;
            if (turnBusy && !_options.PushToTalkEnabled && !string.IsNullOrEmpty(assignedTelemetryUid) && onsetBusyTurnEpoch is { } busyOnsetEpoch)
            {
                // PR #170 R3 P1 #1: Register commit barrier + follow-up speech tracking atomically BEFORE
                // releasing _voiceStateGate so a concurrent speculative promotion can never advance TurnEpoch first!
                HoldVoiceCommit(
                    assignedTelemetryUid,
                    timeoutSeconds: 90.0,
                    requireVoiceSessionActive: true,
                    expectedVoiceGeneration: onsetVoiceGen,
                    expectedTurnEpoch: busyOnsetEpoch,
                    recordFollowUpSpeech: true);
            }
            if (turnBusy)
            {
                _cloudDecision?.Reset();
                BindReviewVoiceOnset(incomingCleanUid);
            }
            if (!turnBusy)
            {
                // PR #168: Preserve existing static-desktop visual KV warmup across idle voice onsets / VAD flickers
                // so same-frame utterances reuse the already-warmed (or in-flight) visual KV prefix without re-warming.
                onsetRevision = _captureCoordinator.InvalidatePrewarmedFrames(preserveVisualWarmup: true);
                bool interruptedSemanticVerify = false;
                lock (_turnControlGate)
                {
                    HasLiveDeferredFragmentsLocked(_voiceClock());
                    lock (_speculativeGate)
                    {
                        if (_pendingSemanticVerify is { } sv)
                        {
                            unchecked { _speculativeSemanticVerifyGeneration++; }
                            _pendingSemanticVerify = null;
                            interruptedSemanticCts = sv.Cts;
                            interruptedSemanticVerify = true;
                            // Codex R1 #8 + R2 P1 #1: Re-buffer an interrupted Final only when it still belongs
                            // to the current live TurnEpoch and was NOT revoked/cancelled for turn abort
                            // (allowing CTS cancellation strictly caused by InvalidatedSpeculativeOnly!).
                            if (!_disposed &&
                                sv.Pending.TurnEpoch == TurnEpoch &&
                                (!sv.Cts.IsCancellationRequested || sv.InvalidatedSpeculativeOnly) &&
                                !string.IsNullOrWhiteSpace(sv.FinalPrompt) &&
                                !ActiveTurnBargeInGuard.IsExplicitCancelOrStopUtterance(sv.FinalPrompt) &&
                                !VoiceBargeInPolicy.ShouldDropNoiseFinalTranscript(sv.FinalPrompt, hasActiveTurn: false))
                            {
                                DateTimeOffset nowVoice = _voiceClock();
                                _unactedVoiceBuffer.Record(sv.FinalPrompt, nowVoice, nowVoice, sv.UtteranceId);
                                _hasDeferredPreemptedVoiceFragments = !_unactedVoiceBuffer.IsEmpty;
                            }
                        }
                    }
                }
                bool preemptedAwaitingFinal = _awaitingVoiceUtteranceFinal;
                bool preemptedPriorUtterance = preemptedAwaitingFinal || _voiceUtteranceActive;
                if (_cloudDecision is not null)
                {
                    if (IsActiveSpeakerAdmissionEnabled || interruptedSemanticVerify)
                    {
                        _decisionOnset = null;
                        _cloudDecision.Reset();
                    }
                    else
                    {
                        lock (_turnControlGate)
                        {
                            bool idle = _activeTurn is null && !IsPromotingSpeculative;
                            // Serialize admission with both permission setters. A revocation drops the
                            // exact sample that the worker rechecks under its own lock at POST time.
                            lock (_snapshotGate)
                            {
                                if (preemptedPriorUtterance && decisionOnset is not null &&
                                    (_decisionOnset is not { } prior || (prior with { Uid = decisionOnset.Uid }) != decisionOnset))
                                    decisionOnset = null;
                                _decisionOnset = decisionOnset;
                                if (idle && _screenAccessEnabled && _desktopControlEnabled &&
                                    (!_cloudDecision.IsActive || decisionOnset is not null))
                                    _cloudDecision.Start(incomingCleanUid, preemptedPriorUtterance);
                                else
                                    _cloudDecision.Reset();
                            }
                        }
                    }
                }
                if (!string.IsNullOrEmpty(_activeUtteranceId))
                {
                    RecordStoppedOrSupersededUtteranceIdLocked(_activeUtteranceId);
                    if (preemptedPriorUtterance)
                        RecordPreemptedUtteranceIdLocked(_activeUtteranceId);
                }
                if (!string.IsNullOrEmpty(_activeVoiceTelemetryUtteranceId) &&
                    !string.Equals(_activeVoiceTelemetryUtteranceId, assignedTelemetryUid, StringComparison.Ordinal))
                {
                    RecordStoppedOrSupersededUtteranceIdLocked(_activeVoiceTelemetryUtteranceId);
                    if (preemptedPriorUtterance)
                        RecordPreemptedUtteranceIdLocked(_activeVoiceTelemetryUtteranceId);
                }
                else if (preemptedAwaitingFinal && string.IsNullOrEmpty(_activeUtteranceId))
                {
                    _pendingAnonymousPreemptedFinalCount++;
                }
                _voiceUtteranceActive = true;
                _awaitingVoiceUtteranceFinal = false;
                _activeUtteranceId = null;
                _activeVoiceTelemetryUtteranceId = assignedTelemetryUid;
                _transcriptBuffer = string.Empty;
            }
        }

        if (!string.IsNullOrEmpty(assignedTelemetryUid))
        {
            _telemetry.RecordEvent("voice.speech_started", Snapshot.TurnId, new Dictionary<string, object?>
            {
                ["utterance_id"] = assignedTelemetryUid,
                ["has_active_turn"] = shouldHoldCommit
            });
            if (SpeakerAdmissionMode != SpeakerAdmissionRuntimeMode.Off)
                _speakerAudioTap.MarkSpeechStarted(assignedTelemetryUid);
        }

        TryCancel(watchdogToCancel);
        TryCancel(interruptedSemanticCts);
        DiscardPendingSpeculative(reason: "cancelled");
        if (onsetRevision is null)
            return null;

        lock (_latencyGate)
            _lastSpeechStoppedAtMonotonic = null;
        _transcriptFeedback.Clear();
        return onsetRevision;
    }

    private void RecordPreemptedUtteranceIdLocked(string id)
    {
        if (string.IsNullOrEmpty(id))
            return;
        if (_preemptedUtteranceIds.Add(id))
        {
            _preemptedUtteranceOrder.Enqueue(id);
            while (_preemptedUtteranceOrder.Count > 64)
            {
                string evicted = _preemptedUtteranceOrder.Dequeue();
                _preemptedUtteranceIds.Remove(evicted);
            }
        }
    }

    private void ResolvePreemptedUtterancesLocked(List<string>? retired = null)
    {
        foreach (string uid in _preemptedUtteranceIds)
            if (MarkUtteranceResolved(uid))
                retired?.Add(uid);
        _preemptedUtteranceIds.Clear();
        _preemptedUtteranceOrder.Clear();
        _pendingAnonymousPreemptedFinalCount = 0;
    }

    private void OnVoiceFragmentsEvicted(string reason, int count, double ageMs)
    {
        _cloudDecision?.Reset();
        if (_unactedVoiceBuffer.IsEmpty)
            _hasDeferredPreemptedVoiceFragments = false;
        _telemetry.RecordEvent("voice.unacted_fragment_evicted", Snapshot.TurnId, new Dictionary<string, object?>
        {
            ["reason"] = reason,
            ["evicted_count"] = count,
            ["oldest_age_ms"] = Math.Round(ageMs, 1),
            ["remaining_count"] = _unactedVoiceBuffer.Count
        });
    }

    private bool HasLiveDeferredFragmentsLocked(DateTimeOffset now)
    {
        if (!_hasDeferredPreemptedVoiceFragments)
            return false;
        _unactedVoiceBuffer.PruneExpired(now);
        _hasDeferredPreemptedVoiceFragments = !_unactedVoiceBuffer.IsEmpty;
        return _hasDeferredPreemptedVoiceFragments;
    }

    private bool IsAudiblePartial(SpeechUtteranceMetrics? metrics) =>
        metrics is { FrameCount: > 0 } heard && double.IsFinite(heard.PeakRms) &&
        heard.PeakRms >= _options.VadMinUtterancePeakRms &&
        double.IsFinite(heard.SpeechDurationMs) && heard.SpeechDurationMs >= 140;

    private void NoteAdmittedPartialLocked(string? text, string? uid, SpeechUtteranceMetrics? metrics, bool verified)
    {
        if (!verified || !_voiceUtteranceActive || _awaitingVoiceUtteranceFinal ||
            uid is null || uid != _activeVoiceTelemetryUtteranceId || !IsAudiblePartial(metrics) ||
            string.IsNullOrWhiteSpace(text) || VoiceBargeInPolicy.ShouldDropNoiseFinalTranscript(text, hasActiveTurn: false))
            return;
        lock (_turnControlGate)
        {
            if (_hasDeferredPreemptedVoiceFragments)
                _unactedVoiceBuffer.NoteSpeechActivity(_voiceClock());
        }
        _cloudDecision?.NoteSpeechActivity(uid);
    }

    /// <summary>
    /// Returns <see langword="true"/> when an arriving Final belongs to an older committed utterance A that was
    /// superseded by a newer utterance B (<c>_voiceUtteranceActive || _awaitingVoiceUtteranceFinal</c>) (PR #86).
    /// Identified utterances match deterministically across both active speech and post-stop awaiting windows;
    /// anonymous slots match only while B is actively speaking so a dropped anonymous A Final can never steal B's Final.
    /// </summary>
    private bool ConsumePreemptedOlderUtteranceMatchLocked(string? normalizedItemId)
    {
        // An empty successor may already have left listening state. Its outstanding
        // predecessors still own their IDs and must resolve in speech order.
        if (IsCloudDecisionEffectivelyActive && normalizedItemId is not null &&
            _preemptedUtteranceIds.Remove(normalizedItemId))
            return true;
        if (!_voiceUtteranceActive && !_awaitingVoiceUtteranceFinal)
            return false;

        if (normalizedItemId is not null)
        {
            if (_preemptedUtteranceIds.Remove(normalizedItemId))
                return true;
            if (_activeUtteranceId is not null && !string.Equals(_activeUtteranceId, normalizedItemId, StringComparison.Ordinal))
            {
                if (_pendingAnonymousPreemptedFinalCount > 0)
                    _pendingAnonymousPreemptedFinalCount--;
                return true;
            }
            if (_voiceUtteranceActive && _pendingAnonymousPreemptedFinalCount > 0 && _activeUtteranceId is null)
            {
                _pendingAnonymousPreemptedFinalCount--;
                return true;
            }
            return false;
        }

        if (_voiceUtteranceActive && _pendingAnonymousPreemptedFinalCount > 0)
        {
            _pendingAnonymousPreemptedFinalCount--;
            return true;
        }
        return false;
    }

    /// <summary>
    /// Safety net (PR #86 + Round-1 P1 atomic claim &amp; generation guard): if newer utterance B completes empty,
    /// noise-only, or times out on the speech-stopped watchdog after earlier fragment(s) A were deferred into
    /// <see cref="_unactedVoiceBuffer"/>, atomically claim and flush A immediately — aborting cleanly and
    /// preserving the buffer if a brand-new utterance C has started speaking or watchdog generation advanced!
    /// </summary>
    private async Task<AgentTurnReport?> FlushDeferredVoiceFragmentsIfNeededAsync(
        string reason,
        ulong? expectedWatchdogGeneration = null,
        CancellationToken ct = default,
        Func<bool>? entryStillValid = null,
        long? expectedVoiceSessionGeneration = null)
    {
        if (entryStillValid is not null && !entryStillValid())
            return null;
        // PR #129 R6 P1 #4: Use the caller's enqueue-time voice generation whenever supplied so a queued background
        // worker can NEVER adopt a post-stop/post-disconnect generation after StopVoiceAsync!
        long capturedVoiceGen = expectedVoiceSessionGeneration ?? Volatile.Read(ref _voiceSessionGeneration);
        ulong onsetGeneration;
        long claimedEpoch;
        lock (_voiceStateGate)
        {
            if (_disposed || !_voiceSessionActive || _voiceMuted || _voiceUtteranceActive ||
                _awaitingVoiceUtteranceFinal || _voiceSessionGeneration != capturedVoiceGen)
                return null;
            if (AwaitingDecisionPredecessorLocked)
                return null;
            onsetGeneration = _speechStoppedWatchdogGeneration;
            if (expectedWatchdogGeneration is { } expectedGen && onsetGeneration != expectedGen)
                return null;
            lock (_turnControlGate)
            {
                if (_activeTurn is not null || IsPromotingSpeculative || !HasLiveDeferredFragmentsLocked(_voiceClock()))
                    return null;
                claimedEpoch = TurnEpoch;
            }
        }

        // Claim in the adoption lock, not here. A new onset invalidates the replay without
        // taking anything out of the buffer or resetting any fragment's lifetime.
        bool VoiceStillCurrent() =>
            Volatile.Read(ref _voiceSessionGeneration) == capturedVoiceGen &&
            Volatile.Read(ref _speechStoppedWatchdogGeneration) == onsetGeneration &&
            (entryStillValid is null || entryStillValid());
        var report = await SubmitTurnCoreAsync(
            string.Empty,
            fromVoice: true,
            ct,
            promotedSpeculative: null,
            forceFreshCapture: false,
            deferredFlushReason: reason,
            entryStillValid: VoiceStillCurrent,
            expectedEpochForFallback: claimedEpoch).ConfigureAwait(false);
        return report.TurnId == 0 ? null : report;
    }

    public void OnVoicePartialTranscript(
        string text,
        string? itemId = null,
        SpeechUtteranceMetrics? utteranceMetrics = null,
        bool identityVerified = false)
    {
        string? normalizedItemId = string.IsNullOrWhiteSpace(itemId) ? null : itemId.Trim();
        if (SuppressPushToTalkInput(normalizedItemId, text, utteranceMetrics, final: false, identityVerified))
            return;
        if (MatchPartialBrake(normalizedItemId, normalizedItemId, consume: false) ||
            (normalizedItemId is not null && IsUtteranceResolved(normalizedItemId)))
        {
            return;
        }

        if (HasActiveTurn || IsPromotingSpeculative)
        {
            bool activeAndUnmuted;
            lock (_voiceStateGate)
                activeAndUnmuted = _voiceSessionActive && !_voiceMuted;
            if (activeAndUnmuted)
                CheckPartialBrake(text, utteranceMetrics, uid: normalizedItemId, itemId: normalizedItemId);
            return;
        }

        lock (_voiceStateGate)
        {
            if (!_voiceSessionActive || _voiceMuted)
                return;
            if (normalizedItemId is not null)
            {
                if (_cancelledUtteranceIds.Contains(normalizedItemId) ||
                    _stoppedOrSupersededUtteranceIds.Contains(normalizedItemId))
                {
                    return;
                }
                // PR #53 Round-2 P1 fix: lock activeUtteranceId once an utterance has stopped awaiting its Final
                // so a late partial from an older utterance A can never hijack B's cancel target or HUD!
                if (_activeUtteranceId is not null &&
                    !string.Equals(_activeUtteranceId, normalizedItemId, StringComparison.Ordinal) &&
                    _awaitingVoiceUtteranceFinal)
                {
                    return;
                }
                _activeUtteranceId = normalizedItemId;
            }
            else if (_pendingAnonymousCancelledFinalCount > 0 && !_voiceUtteranceActive)
            {
                return;
            }

            _transcriptBuffer = text ?? string.Empty;
            NoteAdmittedPartialLocked(text, normalizedItemId, utteranceMetrics, identityVerified);
            if (!IsActiveSpeakerAdmissionEnabled && _cloudDecision is not null && _voiceUtteranceActive && !_awaitingVoiceUtteranceFinal)
            {
                if (!identityVerified || normalizedItemId is null || !ScreenAccessEnabled || !DesktopControlEnabled)
                    _cloudDecision.Reset();
                else if (normalizedItemId == _activeVoiceTelemetryUtteranceId)
                {
                    _cloudDecision.Partial(normalizedItemId, IsAudiblePartial(utteranceMetrics) ? _transcriptBuffer : string.Empty);
                }
            }
        }

        DiscardChangedDecision(normalizedItemId, text, identityVerified && IsAudiblePartial(utteranceMetrics));
        // Leaf observable ONLY — NEVER raises AgentSession.SnapshotChanged!
        _transcriptFeedback.ShowListeningPartial(text);
    }

    public void OnVoiceStablePartialTranscript(
        string text,
        SpeechUtteranceMetrics? utteranceMetrics = null,
        string? itemId = null,
        bool identityVerified = false)
    {
        string? normalizedItemId = string.IsNullOrWhiteSpace(itemId) ? null : itemId.Trim();
        if (SuppressPushToTalkInput(normalizedItemId, text, utteranceMetrics, final: false, identityVerified))
            return;
        if (MatchPartialBrake(normalizedItemId, normalizedItemId, consume: false) ||
            (normalizedItemId is not null && IsUtteranceResolved(normalizedItemId)))
        {
            return;
        }

        if (HasActiveTurn || IsPromotingSpeculative)
        {
            bool activeAndUnmuted;
            lock (_voiceStateGate)
                activeAndUnmuted = _voiceSessionActive && !_voiceMuted;
            if (activeAndUnmuted)
                CheckPartialBrake(text, utteranceMetrics, uid: normalizedItemId, itemId: normalizedItemId);
            return;
        }

        lock (_voiceStateGate)
        {
            if (!_voiceSessionActive || _voiceMuted)
                return;
            if (normalizedItemId is not null)
            {
                if (_cancelledUtteranceIds.Contains(normalizedItemId) ||
                    _stoppedOrSupersededUtteranceIds.Contains(normalizedItemId))
                {
                    return;
                }
                if (_activeUtteranceId is not null &&
                    !string.Equals(_activeUtteranceId, normalizedItemId, StringComparison.Ordinal) &&
                    _awaitingVoiceUtteranceFinal)
                {
                    return;
                }
                _activeUtteranceId = normalizedItemId;
            }
            else if (_pendingAnonymousCancelledFinalCount > 0 && !_voiceUtteranceActive)
            {
                return;
            }

            if (!string.IsNullOrWhiteSpace(text))
            {
                _transcriptBuffer = text.Trim();
                NoteAdmittedPartialLocked(text, normalizedItemId, utteranceMetrics, identityVerified);
            }
        }
        // A stable echo can be tagged with the canonical UID instead of its server item.
        // It may withdraw a different plan but never authorizes a new one.
        DiscardChangedDecision(normalizedItemId, text, IsAudiblePartial(utteranceMetrics));
    }

    public void OnVoiceSpeechStopped(
        SpeechUtteranceMetrics? utteranceMetrics = null,
        string? itemId = null,
        string? authoritativePartial = null)
    {
        string currentPartial;
        string? normalizedItemId = string.IsNullOrWhiteSpace(itemId) ? null : itemId.Trim();
        if (!IsVoiceCommandAdmitted(normalizedItemId))
        {
            if (normalizedItemId is not null && HasVoiceHold(normalizedItemId))
                HoldVoiceCommit(normalizedItemId, SpeechStoppedFinalTimeoutSeconds, requireVoiceSessionActive: true);
            return;
        }
        if (MatchPartialBrake(normalizedItemId, normalizedItemId, consume: false) ||
            (normalizedItemId is not null && IsUtteranceResolved(normalizedItemId)))
        {
            if (normalizedItemId is null)
                _cloudDecision?.Reset();
            else
                _cloudDecision?.Stop(normalizedItemId, allowSalvage: false);
            return;
        }

        string? stoppedTelemetryUid = null;
        bool shouldTransition;
        bool isDuplicateUtterance = false;
        bool shouldLogDuplicateSkip = false;
        string? duplicateUid = null;
        long stopEpoch = 0;
        string effectivePartial = string.Empty;
        long stoppedVoiceGen = 0;
        long? stoppedBusyTurnEpoch = null;

        lock (_voiceStateGate)
        {
            if (!_voiceSessionActive || _voiceMuted || _requireFreshDecisionOnset)
            {
                if (normalizedItemId is null)
                    _cloudDecision?.Reset();
                else
                    _cloudDecision?.Stop(normalizedItemId, allowSalvage: false);
                return;
            }
            stoppedVoiceGen = _voiceSessionGeneration;

            // PR #111 Round-2 entry-first deduplication (P2 #8 safe for anonymous idle stops):
            // check duplicate speech_stopped BEFORE mutating _voiceUtteranceActive / watchdog.
            string? duplicateCandidateUid = normalizedItemId ??
                ((_voiceUtteranceActive || _awaitingVoiceUtteranceFinal)
                    ? (_activeUtteranceId ?? _activeVoiceTelemetryUtteranceId)
                    : null);
            if (!string.IsNullOrEmpty(duplicateCandidateUid))
            {
                lock (_speculativeGate)
                {
                    if (_voiceUtteranceLedger.Contains(duplicateCandidateUid, VoiceUtteranceFlags.Resolved))
                    {
                        if (normalizedItemId is null)
                            _cloudDecision?.Reset();
                        else
                            _cloudDecision?.Stop(normalizedItemId, allowSalvage: false);
                        return;
                    }
                    isDuplicateUtterance = _voiceUtteranceLedger.Contains(duplicateCandidateUid, VoiceUtteranceFlags.Stopped);
                }
                if (isDuplicateUtterance)
                {
                    duplicateUid = duplicateCandidateUid;
                    shouldLogDuplicateSkip = !HasActiveTurn &&
                                             !IsPromotingSpeculative &&
                                             _options.SpeculativePartialAsrEnabled &&
                                             _model.SupportsSpeculativeResponses;
                }
            }

            if (isDuplicateUtterance)
            {
                shouldTransition = false;
                currentPartial = string.Empty;
            }
            else
            {
                bool isStaleOrSuperseded = normalizedItemId is not null &&
                    (_stoppedOrSupersededUtteranceIds.Contains(normalizedItemId) ||
                     _cancelledUtteranceIds.Contains(normalizedItemId) ||
                     (_activeUtteranceId is not null && !string.Equals(_activeUtteranceId, normalizedItemId, StringComparison.Ordinal)));
                if (isStaleOrSuperseded)
                {
                    // Out-of-order delayed stop for older utterance A after newer utterance B already started:
                    // emit voice.speech_stopped under A's own utterance_id without clobbering B's active state!
                    stoppedTelemetryUid = normalizedItemId;
                    shouldTransition = false;
                    currentPartial = string.Empty;
                    lock (_turnControlGate)
                    {
                        if ((_activeTurn is not null || IsPromotingSpeculative) &&
                            normalizedItemId is not null &&
                            HasPendingBargeInForCurrentTurnOrHoldLocked(normalizedItemId))
                            stoppedBusyTurnEpoch = TurnEpoch;
                    }
                }
                else
                {
                    _voiceUtteranceActive = false;
                    lock (_turnControlGate)
                    {
                        shouldTransition = _activeTurn is null && !IsPromotingSpeculative;
                        stopEpoch = TurnEpoch;
                        if (!shouldTransition)
                            stoppedBusyTurnEpoch = stopEpoch;
                    }
                    if (shouldTransition)
                    {
                        _awaitingVoiceUtteranceFinal = true;
                        if (normalizedItemId is not null)
                            _activeUtteranceId = normalizedItemId;
                    }
                    stoppedTelemetryUid = normalizedItemId ?? _activeVoiceTelemetryUtteranceId;
                    if (!string.IsNullOrEmpty(stoppedTelemetryUid))
                    {
                        lock (_speculativeGate)
                            _voiceUtteranceLedger.Insert(stoppedTelemetryUid, VoiceUtteranceFlags.Stopped);
                    }
                    currentPartial = _transcriptBuffer;
                    // PR #111 Round-1 P1 #6: Explicit empty string "" is authoritative empty (retracted partial) — ONLY null falls back!
                    effectivePartial = authoritativePartial is not null
                        ? authoritativePartial.Trim()
                        : currentPartial.Trim();
                    if (_options.PushToTalkEnabled && !string.Equals(effectivePartial, currentPartial.Trim(), StringComparison.Ordinal))
                        effectivePartial = string.Empty;
                    if (shouldTransition && authoritativePartial is not null)
                        _transcriptBuffer = effectivePartial;
                    if (IsActiveSpeakerAdmissionEnabled || normalizedItemId is null)
                        _cloudDecision?.Reset();
                    else
                        _cloudDecision?.Stop(normalizedItemId, allowSalvage: shouldTransition && effectivePartial.Length > 0);
                }

                // PR #120 + PR #170 R3 P1 #1: Refresh commit barrier deadline AND track follow-up speech atomically
                // BEFORE releasing _voiceStateGate so a concurrent speculative promotion cannot advance TurnEpoch first!
                if (!shouldTransition && !string.IsNullOrEmpty(stoppedTelemetryUid) && stoppedBusyTurnEpoch is { } busyStopEpoch)
                {
                    double holdTimeout = double.IsFinite(SpeechStoppedFinalTimeoutSeconds) && SpeechStoppedFinalTimeoutSeconds > 0.0
                        ? SpeechStoppedFinalTimeoutSeconds
                        : 35.0;
                    HoldVoiceCommit(
                        stoppedTelemetryUid,
                        holdTimeout,
                        requireVoiceSessionActive: true,
                        expectedVoiceGeneration: stoppedVoiceGen,
                        expectedTurnEpoch: busyStopEpoch,
                        recordFollowUpSpeech: true);
                }
            }
        }

        if (isDuplicateUtterance)
        {
            if (shouldLogDuplicateSkip)
                RecordSpeculativeSkipped("duplicate_utterance", duplicateUid);
            return;
        }

        if (!string.IsNullOrEmpty(stoppedTelemetryUid))
        {
            _telemetry.RecordEvent("voice.speech_stopped", Snapshot.TurnId, new Dictionary<string, object?>
            {
                ["utterance_id"] = stoppedTelemetryUid,
                ["has_active_turn"] = !shouldTransition
            });
            if (SpeakerAdmissionMode != SpeakerAdmissionRuntimeMode.Off)
            {
                int? voicedMs = utteranceMetrics is { } sm ? (int)Math.Round(sm.SpeechDurationMs) : null;
                _speakerAudioTap.MarkSpeechStopped(stoppedTelemetryUid, voicedMs);
            }
        }

        if (!shouldTransition)
            return;

        lock (_latencyGate)
            _lastSpeechStoppedAtMonotonic = _monotonicNowProvider();

        // PR #65 anti-flicker: keep HUD visually in Listening (cyan) until a real turn starts so coughs / empty ASR
        // never cause cyan -> purple -> cyan flicker, backed by a 5.0s generation-keyed watchdog for orphaned finals.
        UpdateSnapshot(s => s with
        {
            State = AgentSessionState.Listening,
            StatusText = "正在聆听…",
            VoiceActive = true
        });

        DiscardChangedDecision(stoppedTelemetryUid, effectivePartial, normalizedItemId is not null);
        _transcriptFeedback.ShowTranscribing(effectivePartial.Length > 0 ? effectivePartial : currentPartial);
        ArmSpeechStoppedWatchdog();

        if (IsCloudDecisionEffectivelyActive)
        {
            lock (_voiceStateGate)
                if (AwaitingDecisionPredecessorLocked)
                    return;
        }
        if (effectivePartial.Length > 0)
            MaybeLaunchSpeculativeInference(effectivePartial, utteranceMetrics, stoppedTelemetryUid, stopEpoch);
    }

    private CancellationTokenSource? DetachSpeechStoppedWatchdogLocked()
    {
        unchecked { _speechStoppedWatchdogGeneration++; }
        var toCancel = _speechStoppedWatchdogCts;
        _speechStoppedWatchdogCts = null;
        return toCancel;
    }

    private void CancelSpeechStoppedWatchdog()
    {
        CancellationTokenSource? toCancel;
        lock (_voiceStateGate)
            toCancel = DetachSpeechStoppedWatchdogLocked();
        // Cancel ONLY; the owning Task.Run's finally disposes its CTS so concurrent reads never hit ObjectDisposedException.
        TryCancel(toCancel);
    }

    private void ArmSpeechStoppedWatchdog()
    {
        CancellationTokenSource? previous;
        CancellationTokenSource cts;
        CancellationToken token;
        ulong generation;
        double configuredTimeout = SpeechStoppedFinalTimeoutSeconds;
        if (!double.IsFinite(configuredTimeout) || configuredTimeout <= 0.0)
        {
            CancelSpeechStoppedWatchdog();
            return;
        }
        double timeoutSeconds = Math.Max(0.01, configuredTimeout);

        lock (_voiceStateGate)
        {
            if (_disposed)
                return;
            previous = DetachSpeechStoppedWatchdogLocked();
            generation = _speechStoppedWatchdogGeneration;
            cts = new CancellationTokenSource();
            token = cts.Token;
            _speechStoppedWatchdogCts = cts;
        }

        TryCancel(previous);

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(timeoutSeconds), token).ConfigureAwait(false);
                if (!token.IsCancellationRequested && !_disposed)
                    HandleSpeechStoppedWatchdogTimeout(generation, timeoutSeconds);
            }
            catch (OperationCanceledException)
            {
                // Expected when superseded by Final, SpeechStarted, mute, or session stop.
            }
            finally
            {
                lock (_voiceStateGate)
                {
                    if (ReferenceEquals(_speechStoppedWatchdogCts, cts))
                        _speechStoppedWatchdogCts = null;
                }
                cts.Dispose();
            }
        });
    }

    private void HandleSpeechStoppedWatchdogTimeout(ulong expectedGeneration, double timeoutSeconds)
    {
        // PR #129 R8 P1 #4: Sample TurnEpoch BEFORE the first HasActiveTurn check so a replacement text turn B
        // starting right after HasActiveTurn advances TurnEpoch and blocks UpdateSnapshotIf from overwriting Thinking!
        long capturedEpoch = TurnEpoch;
        bool activeVoice;
        bool muted;
        lock (_voiceStateGate)
        {
            if (_disposed || _speechStoppedWatchdogGeneration != expectedGeneration)
                return;
            _speechStoppedWatchdogCts = null;

            if (!_awaitingVoiceUtteranceFinal || HasActiveTurn || IsPromotingSpeculative || _voiceUtteranceActive)
                return;

            _cloudDecision?.Reset();
            if (!string.IsNullOrEmpty(_activeUtteranceId))
                RecordCancelledUtteranceIdLocked(_activeUtteranceId);
            else
                _pendingAnonymousCancelledFinalCount++;

            _awaitingVoiceUtteranceFinal = false;
            _activeUtteranceId = null;
            _activeVoiceTelemetryUtteranceId = null;
            _transcriptBuffer = string.Empty;
            activeVoice = _voiceSessionActive;
            muted = _voiceMuted;

            // Serialize all timeout cleanup side effects under _voiceStateGate against concurrent
            // OnVoiceSpeechStarted / Final so a timed-out utterance can NEVER wipe a brand-new utterance.
            DiscardPendingSpeculative(reason: "cancelled");
            ClearPrefetchedFrame();
            lock (_latencyGate)
                _lastSpeechStoppedAtMonotonic = null;
            _transcriptFeedback.Clear();
        }

        bool stillValidAfterTimeout;
        long capturedVoiceGen;
        lock (_voiceStateGate)
        {
            stillValidAfterTimeout = !_disposed && _voiceSessionActive && _speechStoppedWatchdogGeneration == expectedGeneration;
            activeVoice = _voiceSessionActive;
            muted = _voiceMuted;
            capturedVoiceGen = Volatile.Read(ref _voiceSessionGeneration);
        }
        if (stillValidAfterTimeout)
        {
            // PR #129 R7 P1 #4: Re-verify TurnEpoch, voice generation, and watchdog generation lock-free inside
            // _snapshotGate so an expired timeout can NEVER overwrite a brand-new turn's Thinking state with Listening!
            UpdateSnapshotIf(
                () => !_disposed &&
                      TurnEpoch == capturedEpoch &&
                      Volatile.Read(ref _voiceSessionGeneration) == capturedVoiceGen &&
                      Volatile.Read(ref _speechStoppedWatchdogGeneration) == expectedGeneration,
                s => s with
                {
                    State = activeVoice ? AgentSessionState.Listening : AgentSessionState.Idle,
                    StatusText = activeVoice ? (muted ? "已静音" : "正在聆听…") : "Ready",
                    LiveTranscript = string.Empty,
                    VoiceActive = activeVoice
                });
        }
        _telemetry.RecordEvent("voice.speech_stopped_timeout", Snapshot.TurnId, new Dictionary<string, object?>
        {
            ["timeout_seconds"] = timeoutSeconds
        });
        if (stillValidAfterTimeout && activeVoice && !muted)
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    await FlushDeferredVoiceFragmentsIfNeededAsync(
                        "newer_speech_stopped_timeout",
                        expectedWatchdogGeneration: expectedGeneration,
                        expectedVoiceSessionGeneration: capturedVoiceGen).ConfigureAwait(false);
                }
                catch
                {
                    // Never allow unobserved task exceptions from background watchdog flush.
                }
            });
        }
    }

    private bool MatchesForegroundUtteranceLocked(string? utteranceId, string? itemId)
    {
        string? normUtt = string.IsNullOrWhiteSpace(utteranceId) ? null : utteranceId.Trim();
        string? normItem = string.IsNullOrWhiteSpace(itemId) ? null : itemId.Trim();
        string? activeUid = string.IsNullOrWhiteSpace(_activeVoiceTelemetryUtteranceId) ? null : _activeVoiceTelemetryUtteranceId;
        string? activeId = string.IsNullOrWhiteSpace(_activeUtteranceId) ? null : _activeUtteranceId;

        if (activeUid is null && activeId is null)
            return false;

        // PR #114 Round-1 P1 #4: Canonical utteranceId matching activeUid or activeId is authoritative
        // (server itemId is simply the server-assigned alias for that same utterance, so it never contradicts a canonical uNNN match).
        if (normUtt is not null)
        {
            if ((activeUid is not null && string.Equals(normUtt, activeUid, StringComparison.Ordinal)) ||
                (activeId is not null && string.Equals(normUtt, activeId, StringComparison.Ordinal)))
            {
                return true;
            }
            if (activeUid is not null)
                return false;
        }

        if (normItem is not null)
        {
            return (activeId is not null && string.Equals(normItem, activeId, StringComparison.Ordinal)) ||
                   (activeUid is not null && string.Equals(normItem, activeUid, StringComparison.Ordinal));
        }

        return false;
    }

    /// <summary>
    /// Stateless foreground-strict handler for per-utterance 3s ASR commit deadlines from
    /// <see cref="PersistentVoiceClient.AsrCommitTimedOut"/> (PR #114 / Issue #106):
    /// marks the timed-out utterance superseded without clobbering any newer active utterance, and clears the
    /// HUD/watchdog/pending speculation (reason <c>"asr_final_timeout"</c>) ONLY when it strictly matches the foreground awaiting utterance.
    /// </summary>
    public void OnVoiceAsrCommitTimedOut(string? utteranceId, string? itemId = null, ulong connectionGeneration = 0)
    {
        _ = connectionGeneration;
        string? normUtt = string.IsNullOrWhiteSpace(utteranceId) ? null : utteranceId.Trim();
        string? normItem = string.IsNullOrWhiteSpace(itemId) ? null : itemId.Trim();
        _cloudDecision?.Reset(normUtt ?? normItem);
        CancellationTokenSource? watchdogToCancel = null;
        bool matchedForeground = false;
        bool activeVoice = false;
        bool muted = false;
        ulong capturedGen = 0;

        if (normUtt is not null)
            MarkUtteranceResolved(normUtt);
        _ = MatchPartialBrake(normUtt, normItem, consume: true);

        if (normUtt is not null && HasVoiceHold(normUtt))
        {
            // PR #120 Round-2 P1: Synchronously claim timed-out UID and revoke permit on event thread
            // so a newer turn can NEVER inherit this timed-out hold!
            _telemetry.RecordEvent("voice.commit_barrier_timeout", Snapshot.TurnId, new Dictionary<string, object?>
            {
                ["utterance_id"] = normUtt,
                ["reason"] = "asr_commit_timed_out"
            });
            FailClosedHoldSyncAndScheduleInterrupt(normUtt, "asr_commit_timed_out");
            return;
        }
        if (normUtt is not null || normItem is not null)
            RetirePendingBargeInWithoutHold(normUtt ?? normItem);

        // PR #129 R8 P1 #4: Sample TurnEpoch BEFORE HasActiveTurn inside _voiceStateGate!
        long capturedEpochFinalTimeout = TurnEpoch;
        lock (_voiceStateGate)
        {
            AbandonFailedDecisionChainLocked(normUtt ?? normItem);
            if (normUtt is not null)
            {
                RecordStoppedOrSupersededUtteranceIdLocked(normUtt);
                _preemptedUtteranceIds.Remove(normUtt);
            }
            if (normItem is not null)
            {
                RecordStoppedOrSupersededUtteranceIdLocked(normItem);
                _preemptedUtteranceIds.Remove(normItem);
            }

            if ((_awaitingVoiceUtteranceFinal || _voiceUtteranceActive) &&
                !HasActiveTurn &&
                !IsPromotingSpeculative &&
                MatchesForegroundUtteranceLocked(normUtt, normItem))
            {
                matchedForeground = true;
                watchdogToCancel = DetachSpeechStoppedWatchdogLocked();
                capturedGen = _speechStoppedWatchdogGeneration;
                string? matchedActiveUid = _activeVoiceTelemetryUtteranceId;
                string? matchedActiveId = _activeUtteranceId;
                _awaitingVoiceUtteranceFinal = false;
                _voiceUtteranceActive = false;
                _activeUtteranceId = null;
                _activeVoiceTelemetryUtteranceId = null;
                _transcriptBuffer = string.Empty;
                activeVoice = _voiceSessionActive;
                muted = _voiceMuted;

                // PR #114 Round-1/2 P1 #1/#5: Serialize speculative discard, prewarm clear, and HUD feedback clear
                // under _voiceStateGate and match BOTH foreground activeUid and activeId so alias changes never miss!
                DiscardPendingSpeculative(
                    reason: "asr_final_timeout",
                    utteranceId: normUtt ?? normItem ?? matchedActiveUid ?? matchedActiveId,
                    onlyIfMatchesUtteranceId: matchedActiveUid ?? normUtt ?? normItem,
                    onlyIfMatchesAltUtteranceId: matchedActiveId ?? normItem);
                ClearPrefetchedFrame();
                lock (_latencyGate)
                    _lastSpeechStoppedAtMonotonic = null;
                _transcriptFeedback.Clear();
            }
        }

        if (!matchedForeground)
            return;

        TryCancel(watchdogToCancel);

        bool stillValidFinalTimeout;
        long capturedVoiceGenFinalTimeout;
        lock (_voiceStateGate)
        {
            stillValidFinalTimeout = !_disposed && _voiceSessionActive && _speechStoppedWatchdogGeneration == capturedGen;
            activeVoice = _voiceSessionActive;
            muted = _voiceMuted;
            capturedVoiceGenFinalTimeout = Volatile.Read(ref _voiceSessionGeneration);
        }
        if (stillValidFinalTimeout)
        {
            // PR #129 R7 P1 #4: Lock-free epoch + voiceGen + watchdogGen verification inside _snapshotGate!
            UpdateSnapshotIf(
                () => !_disposed &&
                      TurnEpoch == capturedEpochFinalTimeout &&
                      Volatile.Read(ref _voiceSessionGeneration) == capturedVoiceGenFinalTimeout &&
                      Volatile.Read(ref _speechStoppedWatchdogGeneration) == capturedGen,
                s => s with
                {
                    State = activeVoice ? AgentSessionState.Listening : AgentSessionState.Idle,
                    StatusText = activeVoice ? (muted ? "已静音" : "正在聆听…") : "Ready",
                    LiveTranscript = string.Empty,
                    VoiceActive = activeVoice
                });
        }

        if (stillValidFinalTimeout && activeVoice && !muted)
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    await FlushDeferredVoiceFragmentsIfNeededAsync(
                        "asr_final_timeout",
                        expectedWatchdogGeneration: capturedGen,
                        expectedVoiceSessionGeneration: capturedVoiceGenFinalTimeout).ConfigureAwait(false);
                }
                catch
                {
                    // Never allow unobserved task exceptions from background timeout flush.
                }
            });
        }
    }

    /// <summary>
    /// Authoritative entry point for voice ASR Final completions (including explicit empty <c>""</c> completions,
    /// <c>item_id</c>-scoped cancelled-utterance dropping, active-turn barge-in guard, and TTFT-4 speculative
    /// Final Verification Gate + promotion/fallback) (PR #50 + PR #53).
    /// </summary>
    public async Task<AgentTurnReport?> HandleVoiceFinalTranscriptAsync(
        string rawText,
        SpeechUtteranceMetrics? utteranceMetrics = null,
        string? itemId = null,
        CancellationToken ct = default,
        Func<bool>? entryStillValid = null,
        long? preflightTurnEpoch = null)
    {
        string? normalizedItemId = string.IsNullOrWhiteSpace(itemId) ? null : itemId.Trim();
        bool[] claimedAdmissionByThisCall = [false];
        try
        {
            return await HandleVoiceFinalTranscriptCoreAsync(
                rawText, utteranceMetrics, normalizedItemId, ct, entryStillValid, preflightTurnEpoch, claimedAdmissionByThisCall).ConfigureAwait(false);
        }
        finally
        {
            // Atomically checked inside _turnControlGate: only the claimant (or a pre-claim exit while the turn's
            // gate is still unclaimed) can revoke the gate — zero TOCTOU race with concurrent duplicate Finals!
            if (TryRevokePreflightSteeringBrake(normalizedItemId, callerClaimedAdmission: claimedAdmissionByThisCall[0]) is { } residualRevoked)
                await InterruptInternalAsync("voice_brake", discardSpeechHolds: false, expectedTurnEpoch: residualRevoked).ConfigureAwait(false);
        }
    }

    private async Task<AgentTurnReport?> HandleVoiceFinalTranscriptCoreAsync(
        string rawText,
        SpeechUtteranceMetrics? utteranceMetrics,
        string? normalizedItemId,
        CancellationToken ct,
        Func<bool>? entryStillValid,
        long? preflightTurnEpoch,
        bool[] claimedAdmissionByThisCall)
    {
        if (entryStillValid is not null && !entryStillValid())
            return null;

        // PR #129 R4 P1 #1 + PR #190 P0 #2/#4: Freeze TurnEpoch and voiceSessionGeneration on initial route entry,
        // strictly scoping preflight lookup to preflightTurnEpoch when provided so a stale anonymous Final for
        // turn A can NEVER consume or inherit a newer turn B's anonymous preflight brake!
        long initialRouteEpoch = TryPeekPreflightFinalBrake(normalizedItemId, out long preflightEntryEpoch, requiredEpoch: preflightTurnEpoch)
            ? preflightEntryEpoch
            : (preflightTurnEpoch ?? TurnEpoch);
        long capturedVoiceGen = Volatile.Read(ref _voiceSessionGeneration);
        ulong initialWatchdogGen;
        lock (_voiceStateGate)
        {
            if (_disposed || !_voiceSessionActive || _voiceMuted || _voiceSessionGeneration != capturedVoiceGen)
                return null;
            initialWatchdogGen = _speechStoppedWatchdogGeneration;
        }
        bool EffectiveEntryStillValid() =>
            Volatile.Read(ref _voiceSessionGeneration) == capturedVoiceGen &&
            (entryStillValid is null || entryStillValid());
        string text = rawText ?? string.Empty;
        bool pttPreAuthorized = HasPttPreAuthorizedPreflightBrake(normalizedItemId, requiredEpoch: preflightTurnEpoch);
        if (!pttPreAuthorized &&
            SuppressPushToTalkInput(normalizedItemId, text, utteranceMetrics, final: true,
                identityVerified: normalizedItemId is not null, EffectiveEntryStillValid))
        {
            return null;
        }
        // Unheld PTT speech must settle its own hold or brake above. It never
        // admits a command or opens the gate for a lost chain's anonymous tail.
        bool pttHeldAtOnset = false;
        bool alreadyResolvedOrCancelledForAdmission = false;
        bool hasPendingPartialBrake = MatchPartialBrake(
            normalizedItemId, normalizedItemId, consume: false,
            maxEpoch: initialRouteEpoch, minEpoch: Math.Max(0, initialRouteEpoch - 1));
        lock (_voiceStateGate)
        {
            if (_requireFreshDecisionOnset || _voiceSessionGeneration != capturedVoiceGen || _voiceMuted || !_voiceSessionActive)
                return null;
            lock (_speculativeGate)
                pttHeldAtOnset = _voiceUtteranceLedger.Onset(normalizedItemId)?.Held == true;
            if (!hasPendingPartialBrake)
            {
                alreadyResolvedOrCancelledForAdmission =
                    (normalizedItemId is not null &&
                     (IsUtteranceResolved(normalizedItemId) || _cancelledUtteranceIds.Contains(normalizedItemId))) ||
                    (normalizedItemId is null && _pendingAnonymousCancelledFinalCount > 0 && !_voiceUtteranceActive);
            }
        }
        _cloudDecision?.Reset(normalizedItemId);

        // PR #139: Evaluate Soft-Tag-Only voice admission & addressee gating ONCE per validated non-empty Final
        // BEFORE partial-brake promotion, deferred fragment buffering, Review, Steering, or submission.
        // Skip admission completely for already-resolved or cancelled utterances so existing cancelled-transcript
        // discard telemetry runs without triggering any speaker-admission side effects!
        string trimmedForAdmission = text.Trim();
        if (trimmedForAdmission.Length > 0 && !alreadyResolvedOrCancelledForAdmission)
        {
            // PR #190 P0: Synchronously hard-revoke ExecutionPermit on BrakeOnly / BrakeAndSteer Finals
            // BEFORE awaiting 40 ms speaker admission so queued Enter/Send can NEVER fire during admission!
            _ = TryPreflightSyncBrakeRevoke(
                trimmedForAdmission,
                utteranceMetrics,
                normalizedItemId,
                normalizedItemId,
                EffectiveEntryStillValid,
                expectedTurnEpoch: initialRouteEpoch,
                isPartial: false);

            // P1 #8 + R6 P1 #1a: Atomically claim UID AND snapshot Mode + Epoch + Token inside ONE _voiceAdmissionGate lock!
            (bool claimed, SpeakerAdmissionRuntimeMode claimedMode, long claimedEpoch, CancellationToken claimedToken) =
                TryClaimUtteranceAndCaptureAdmissionModeEpoch(normalizedItemId);
            if (!claimed)
                return null;
            claimedAdmissionByThisCall[0] = true;
            VoiceAdmissionEvaluationOutcome admission = await EvaluateVoiceAdmissionForFinalAsync(
                trimmedForAdmission,
                utteranceMetrics,
                normalizedItemId,
                pttHeldAtOnset,
                EffectiveEntryStillValid,
                ct: ct,
                preCapturedAdmission: (claimedMode, claimedEpoch, claimedToken)).ConfigureAwait(false);
            if (!EffectiveEntryStillValid())
            {
                if (TryRevokePreflightSteeringBrake(normalizedItemId) is { } invalidRevoked)
                    await InterruptInternalAsync("voice_brake", discardSpeechHolds: false, expectedTurnEpoch: invalidRevoked).ConfigureAwait(false);
                return null;
            }

            if (!admission.ShouldProceed && !admission.BypassAsTerminal)
            {
                // Preserve the original brakedTurnEpoch if this Final matched an earlier PartialBrake or Final preflight
                // revoke so a late revised Final can NEVER revoke a newer replacement turn or wipe its deferred chain!
                bool matchedPartialBrake = MatchPartialBrake(
                    normalizedItemId, normalizedItemId, consume: true, out long partialBrakedEpoch,
                    maxEpoch: initialRouteEpoch, minEpoch: Math.Max(0, initialRouteEpoch - 1));
                bool matchedPreflightBrake = TryConsumePreflightFinalBrake(normalizedItemId, out long admPreflightEpoch, requiredEpoch: preflightTurnEpoch);
                long? steeringGateRevokedEpoch = TryRevokePreflightSteeringBrake(normalizedItemId);

                bool matchesForeground = false;
                bool ownsForegroundWatchdog = false;
                bool activeVoiceNow = false;
                bool mutedNow = false;
                bool epochStillMatches = false;
                ulong postDetachWatchdogGen = initialWatchdogGen;
                long targetBrakeEpoch = matchedPartialBrake
                    ? partialBrakedEpoch
                    : matchedPreflightBrake
                        ? admPreflightEpoch
                        : steeringGateRevokedEpoch ?? initialRouteEpoch;
                CancellationTokenSource? suppressedWatchdog = null;
                List<string>? retiredForBrake = null;

                bool effectiveBrakeOnly = admission.BrakeOnly || matchedPreflightBrake || steeringGateRevokedEpoch.HasValue;
                // Evaluate foreground ownership, watchdog detachment, AND compound-brake predecessor retirement
                // atomically in ONE single _voiceStateGate (-> _turnControlGate) critical section so no successor
                // B/C can interleave between foreground ownership check and RetireThroughDecisionBrakeLocked!
                lock (_voiceStateGate)
                {
                    if (normalizedItemId is not null)
                    {
                        MarkUtteranceResolved(normalizedItemId);
                        RecordStoppedOrSupersededUtteranceIdLocked(normalizedItemId);
                        _preemptedUtteranceIds.Remove(normalizedItemId);
                    }
                    matchesForeground = normalizedItemId is null
                        ? (_activeUtteranceId is null && _activeVoiceTelemetryUtteranceId is null)
                        : (string.Equals(_activeUtteranceId, normalizedItemId, StringComparison.Ordinal) ||
                           string.Equals(_activeVoiceTelemetryUtteranceId, normalizedItemId, StringComparison.Ordinal));
                    ownsForegroundWatchdog = matchesForeground && _speechStoppedWatchdogGeneration == initialWatchdogGen;
                    if (ownsForegroundWatchdog)
                    {
                        _voiceUtteranceActive = false;
                        _awaitingVoiceUtteranceFinal = false;
                        _activeUtteranceId = null;
                        _activeVoiceTelemetryUtteranceId = null;
                        _transcriptBuffer = string.Empty;
                        suppressedWatchdog = DetachSpeechStoppedWatchdogLocked();
                        postDetachWatchdogGen = _speechStoppedWatchdogGeneration;
                    }
                    activeVoiceNow = _voiceSessionActive;
                    mutedNow = _voiceMuted;

                    if (effectiveBrakeOnly)
                    {
                        lock (_turnControlGate)
                        {
                            epochStillMatches = TurnEpoch == targetBrakeEpoch;
                            bool inOrderChain = normalizedItemId is not null && _preemptedUtteranceOrder.Contains(normalizedItemId);
                            if (epochStillMatches && (ownsForegroundWatchdog || inOrderChain))
                            {
                                retiredForBrake = [];
                                List<string>? beforeBufferedUids = _unactedVoiceBuffer.IsEmpty
                                    ? null
                                    : _unactedVoiceBuffer.Entries
                                        .Where(static e => !string.IsNullOrEmpty(e.UtteranceId))
                                        .Select(static e => e.UtteranceId!)
                                        .ToList();

                                _ = RetireThroughDecisionBrakeLocked(ownsForegroundWatchdog ? null : normalizedItemId, retiredForBrake);
                                _hasDeferredPreemptedVoiceFragments = !_unactedVoiceBuffer.IsEmpty;

                                foreach (string predUid in retiredForBrake)
                                    RecordStoppedOrSupersededUtteranceIdLocked(predUid);

                                if (beforeBufferedUids is not null)
                                {
                                    foreach (string bufUid in beforeBufferedUids)
                                    {
                                        if (!_unactedVoiceBuffer.Entries.Any(e => string.Equals(e.UtteranceId, bufUid, StringComparison.Ordinal)))
                                        {
                                            MarkUtteranceResolved(bufUid);
                                            RecordStoppedOrSupersededUtteranceIdLocked(bufUid);
                                            retiredForBrake.Add(bufUid);
                                        }
                                    }
                                }
                            }
                        }
                    }
                }
                TryCancel(suppressedWatchdog);
                DiscardPendingSpeculative(
                    reason: "voice_admission_suppressed",
                    utteranceId: normalizedItemId,
                    onlyIfMatchesUtteranceId: normalizedItemId);

                // Compound urgent brake from a suppressed non-owner (e.g. "别发，改给玉林"):
                // predecessor retirement already happened atomically above; now brake active turn or reset HUD
                // strictly when this utterance still owns postDetachWatchdogGen and TurnEpoch == targetBrakeEpoch!
                if (effectiveBrakeOnly)
                {
                    if (retiredForBrake is { Count: > 0 })
                    {
                        foreach (string predUid in retiredForBrake)
                        {
                            DiscardPendingSpeculative(
                                reason: "voice_admission_compound_brake",
                                utteranceId: predUid,
                                onlyIfMatchesUtteranceId: predUid);
                        }
                    }

                    if (HasActiveTurn || IsPromotingSpeculative)
                    {
                        long? brakingEpoch = RevokePermitAndDetachBrakingHold(
                            normalizedItemId,
                            EffectiveEntryStillValid,
                            expectedTurnEpoch: targetBrakeEpoch);
                        if (brakingEpoch is { } validEpoch)
                            await InterruptInternalAsync("voice_brake", discardSpeechHolds: false, expectedTurnEpoch: validEpoch).ConfigureAwait(false);
                        else
                            ReleaseVoiceHold(normalizedItemId);
                    }
                    else
                    {
                        ReleaseVoiceHold(normalizedItemId);
                        if (epochStillMatches && ownsForegroundWatchdog &&
                            Volatile.Read(ref _speechStoppedWatchdogGeneration) == postDetachWatchdogGen &&
                            TurnEpoch == targetBrakeEpoch)
                        {
                            ClearPrefetchedFrame(preserveVisualWarmup: true);
                            _transcriptFeedback.Clear();
                            UpdateSnapshot(s => s with
                            {
                                State = activeVoiceNow ? AgentSessionState.Listening : AgentSessionState.Idle,
                                StatusText = activeVoiceNow ? (mutedNow ? "已静音" : "正在聆听…") : "Ready",
                                LiveTranscript = string.Empty,
                                VoiceActive = activeVoiceNow
                            });
                        }
                    }
                    return null;
                }

                ReleaseVoiceHold(normalizedItemId);
                if (ownsForegroundWatchdog && !HasActiveTurn && !IsPromotingSpeculative &&
                    Volatile.Read(ref _speechStoppedWatchdogGeneration) == postDetachWatchdogGen)
                {
                    ClearPrefetchedFrame(preserveVisualWarmup: true);
                    var flushed = await FlushDeferredVoiceFragmentsIfNeededAsync(
                        "voice_admission_suppressed_newer_final",
                        expectedWatchdogGeneration: null,
                        ct,
                        EffectiveEntryStillValid,
                        capturedVoiceGen).ConfigureAwait(false);
                    if (flushed is not null)
                        return flushed;

                    _transcriptFeedback.Clear();
                    UpdateSnapshot(s => s with
                    {
                        State = activeVoiceNow ? AgentSessionState.Listening : AgentSessionState.Idle,
                        StatusText = activeVoiceNow ? (mutedNow ? "已静音" : "正在聆听…") : "Ready",
                        LiveTranscript = string.Empty,
                        VoiceActive = activeVoiceNow
                    });
                }
                return null;
            }
        }

        // 0b. P0 #2 + P1 #4: Consume any Final preflight brake recorded BEFORE Task.Run / admission await!
        //     - If a newer replacement turn B already started (TurnEpoch != preflightBrakedEpoch), retire this stale
        //       Final cleanly without steering, merging, or preempting turn B!
        //     - If this Final is a pure BrakeOnly (even when turn A already finished unwinding to Idle!), finalize
        //       locally via InterruptInternalAsync(expectedTurnEpoch: preflightBrakedEpoch) and NEVER submit to Idle!
        if (TryConsumePreflightFinalBrake(normalizedItemId, out long preflightBrakedEpoch, requiredEpoch: preflightTurnEpoch))
        {
            if (TurnEpoch != preflightBrakedEpoch && (HasActiveTurn || IsPromotingSpeculative))
            {
                ClearPendingVoiceAdmissionForUid(normalizedItemId);
                if (normalizedItemId is not null)
                    MarkUtteranceResolved(normalizedItemId);
                ReleaseVoiceHold(normalizedItemId);
                return null;
            }

            if (VoiceBrakeClassifier.ClassifyBrakeIntent(trimmedForAdmission).Kind == VoiceBrakeIntentKind.BrakeOnly)
            {
                ClearPendingVoiceAdmissionForUid(normalizedItemId);
                if (normalizedItemId is not null)
                    MarkUtteranceResolved(normalizedItemId);
                ReleaseVoiceHold(normalizedItemId);
                if (TurnEpoch == preflightBrakedEpoch)
                    await InterruptInternalAsync("voice_brake", discardSpeechHolds: false, expectedTurnEpoch: preflightBrakedEpoch).ConfigureAwait(false);
                return null;
            }

            // Admitted compound BrakeAndSteer Final whose active turn was synchronously preflight-revoked:
            // re-anchor initialRouteEpoch strictly to preflightBrakedEpoch and let Step 4 / Idle submit ONCE!
            initialRouteEpoch = preflightBrakedEpoch;
        }

        // 0. PR #120 + PR #129 R6 P1 #2 + PR #190 P0 #2/#4: Partial-brake revised-Final promotion (must run BEFORE
        // cancelled/superseded filtering!). Bind the exact brakedTurnEpoch bounded by [initialRouteEpoch - 1, initialRouteEpoch]
        // so a stale anonymous Final for turn A can NEVER steal turn B's anonymous partial brake!
        if (MatchPartialBrake(
                normalizedItemId, normalizedItemId, consume: true, out long brakedTurnEpoch,
                maxEpoch: initialRouteEpoch, minEpoch: Math.Max(0, initialRouteEpoch - 1)))
        {
            if (normalizedItemId is not null)
            {
                MarkUtteranceResolved(normalizedItemId);
                lock (_voiceStateGate)
                    RecordStoppedOrSupersededUtteranceIdLocked(normalizedItemId);
                ReleaseVoiceHold(normalizedItemId);
            }

            string revisedTrimmed = text.Trim();
            bool mutedNow;
            bool newerSpeechActive;
            lock (_voiceStateGate)
            {
                mutedNow = _voiceMuted;
                newerSpeechActive = (_voiceUtteranceActive || _awaitingVoiceUtteranceFinal) &&
                                    normalizedItemId is not null &&
                                    !string.IsNullOrEmpty(_activeVoiceTelemetryUtteranceId) &&
                                    !string.Equals(normalizedItemId, _activeVoiceTelemetryUtteranceId, StringComparison.Ordinal);
            }

            if (revisedTrimmed.Length > 0 && !mutedNow)
            {
                var router = CreateVoiceRouter();
                if (HasActiveTurn || IsPromotingSpeculative)
                {
                    DiscardPendingSpeculative(reason: "cancelled");
                    // PR #129 R5/R6 P1 #2: Anchor revised compound Final strictly to the original brakedTurnEpoch
                    // stored on PendingPartialBrake (not a later replacement turn B's epoch!).
                    bool RevisedEntryStillValid() =>
                        EffectiveEntryStillValid() && CanRevisedBrakeFinalProceedLocked(brakedTurnEpoch);

                    bool unacted;
                    lock (_turnControlGate)
                        unacted = IsPromotingSpeculative || IsActiveTurnUnactedVoiceLocked(_activeTurn);
                    VoiceRouteDecision route = router.Route(revisedTrimmed, utteranceMetrics, unacted);
                    if (route.Kind == VoiceRouteDecisionKind.Steer)
                    {
                        // PR #120 Round-2 P1: If the partial brake ALREADY revoked the old turn's permit while it's
                        // still unwinding, EnqueueSteering returns false — fall back cleanly to SubmitTurnCoreAsync
                        // so the revised compound Final is NEVER swallowed!
                        string revisedUid = normalizedItemId ?? _telemetry.AllocateUtteranceId();
                        (string? revisedHeader, Func<string?>? revisedAmbient) = PrepareVoiceAdmissionForTurn(normalizedItemId, consume: false);
                        if (EnqueueSteering(revisedTrimmed, revisedUid, RevisedEntryStillValid,
                                expectedTurnEpoch: brakedTurnEpoch,
                                voiceAdmissionHeader: revisedHeader,
                                ephemeralAmbientProvider: revisedAmbient))
                        {
                            ClearPendingVoiceAdmissionForUid(normalizedItemId);
                            return null;
                        }
                        return await SubmitTurnCoreAsync(
                            revisedTrimmed,
                            fromVoice: true,
                            ct,
                            promotedSpeculative: null,
                            forceFreshCapture: false,
                            voiceUtteranceId: normalizedItemId,
                            allowCompoundRedirect: true,
                            entryStillValid: RevisedEntryStillValid).ConfigureAwait(false);
                    }
                    else if (route.Kind == VoiceRouteDecisionKind.Merge)
                    {
                        return await SubmitTurnCoreAsync(
                            revisedTrimmed,
                            fromVoice: true,
                            ct,
                            promotedSpeculative: null,
                            forceFreshCapture: false,
                            voiceUtteranceId: normalizedItemId,
                            allowCompoundRedirect: true,
                            entryStillValid: RevisedEntryStillValid).ConfigureAwait(false);
                    }
                    else if (route.Kind == VoiceRouteDecisionKind.Brake)
                    {
                        await InterruptInternalAsync("voice_brake", discardSpeechHolds: false, expectedTurnEpoch: brakedTurnEpoch).ConfigureAwait(false);
                        return null;
                    }
                }
                else
                {
                    bool RevisedEntryStillValid() =>
                        EffectiveEntryStillValid() && CanRevisedBrakeFinalProceedLocked(brakedTurnEpoch);

                    VoiceRouteDecision route = router.Route(revisedTrimmed, utteranceMetrics, unacted: false);
                    if (route.Kind is VoiceRouteDecisionKind.Steer or VoiceRouteDecisionKind.Merge)
                    {
                        if (newerSpeechActive)
                        {
                            lock (_turnControlGate)
                            {
                                if (!RevisedEntryStillValid())
                                    return null;
                                DateTimeOffset now = _voiceClock();
                                _unactedVoiceBuffer.Record(revisedTrimmed, now, now, normalizedItemId, allowCompoundRedirect: true);
                                _hasDeferredPreemptedVoiceFragments = !_unactedVoiceBuffer.IsEmpty;
                            }
                            DiscardPendingSpeculative(reason: "cancelled");
                        }
                        else
                        {
                            return await SubmitTurnCoreAsync(
                                revisedTrimmed,
                                fromVoice: true,
                                ct,
                                promotedSpeculative: null,
                                forceFreshCapture: false,
                                voiceUtteranceId: normalizedItemId,
                                allowCompoundRedirect: true,
                                entryStillValid: RevisedEntryStillValid).ConfigureAwait(false);
                        }
                    }
                }
            }
            return null;
        }

        // 1. Check item_id-scoped or anonymous cancelled-utterance drop FIRST so the first late Final of a
        // cancelled (and atomically resolved) UID still records voice.cancelled_transcript_discarded once,
        // while any subsequent duplicate Final is terminally rejected by IsUtteranceResolved below!
        bool wasCancelledUtterance = false;
        bool wasAlreadySuperseded = false;
        bool newerUtteranceInProgress = false;
        int remainingAnonymousCancelled = 0;

        lock (_voiceStateGate)
        {
            if (normalizedItemId is not null)
            {
                wasAlreadySuperseded = _stoppedOrSupersededUtteranceIds.Contains(normalizedItemId);
                RecordStoppedOrSupersededUtteranceIdLocked(normalizedItemId);
                if (_cancelledUtteranceIds.Remove(normalizedItemId))
                {
                    MarkUtteranceResolved(normalizedItemId);
                    wasCancelledUtterance = true;
                    newerUtteranceInProgress =
                        (_activeUtteranceId is not null && !string.Equals(_activeUtteranceId, normalizedItemId, StringComparison.Ordinal)) ||
                        _voiceUtteranceActive ||
                        _awaitingVoiceUtteranceFinal;
                    if (!newerUtteranceInProgress)
                        _transcriptBuffer = string.Empty;
                }
            }
            else if (_pendingAnonymousCancelledFinalCount > 0)
            {
                _pendingAnonymousCancelledFinalCount--;
                remainingAnonymousCancelled = _pendingAnonymousCancelledFinalCount;
                wasCancelledUtterance = true;
                newerUtteranceInProgress = _voiceUtteranceActive || _awaitingVoiceUtteranceFinal;
                if (!newerUtteranceInProgress)
                    _transcriptBuffer = string.Empty;
            }
        }

        if (wasCancelledUtterance)
        {
            ResolveActiveTurnFollowUpSpeech(normalizedItemId);
            if (!newerUtteranceInProgress)
            {
                DiscardPendingSpeculative(reason: "cancelled");
                ClearPrefetchedFrame(preserveVisualWarmup: true);
                lock (_latencyGate)
                    _lastSpeechStoppedAtMonotonic = null;
            }

            var fields = new Dictionary<string, object?>
            {
                ["raw_length"] = text.Length,
                ["had_active_turn"] = HasActiveTurn,
                ["preserved_newer_utterance"] = newerUtteranceInProgress
            };
            if (normalizedItemId is not null)
                fields["item_id"] = normalizedItemId;
            else
                fields["remaining_cancelled"] = remainingAnonymousCancelled;

            _telemetry.RecordEvent("voice.cancelled_transcript_discarded", Snapshot.TurnId, fields);

            if (!HasActiveTurn && !newerUtteranceInProgress)
            {
                _transcriptFeedback.Clear();
                bool activeVoice;
                bool muted;
                lock (_voiceStateGate) { activeVoice = _voiceSessionActive; muted = _voiceMuted; }
                UpdateSnapshot(s => s with
                {
                    State = activeVoice ? AgentSessionState.Listening : AgentSessionState.Idle,
                    StatusText = activeVoice ? (muted ? "已静音" : "正在聆听…") : "Ready",
                    LiveTranscript = string.Empty,
                    VoiceActive = activeVoice
                });
            }
            return null;
        }

        // PR #120 Round-1 P1 #4: If this utterance was ALREADY marked Resolved (e.g. ASR timeout, prior cancel,
        // or fail-closed discard), ignore duplicate late Finals WITHOUT calling ReleaseVoiceHold!
        if (normalizedItemId is not null && IsUtteranceResolved(normalizedItemId))
            return null;

        string finalPrompt = text.Trim();

        // 2. Empty / whitespace final completion (PR #53 Hygiene Fix #2 + PR #86 preempted empty guard & deferred flush).
        if (finalPrompt.Length == 0)
        {
            if (normalizedItemId is not null)
            {
                MarkUtteranceResolved(normalizedItemId);
                ReleaseVoiceHold(normalizedItemId);
            }
            else
            {
                WakeContinuationSpeechHoldWaiter(clearFollowUpUids: true);
            }
            bool belongsToActiveUtterance;
            bool activeVoice;
            bool muted;
            ulong? emptyPredecessorGeneration = null;
            CancellationTokenSource? watchdogToCancel = null;
            lock (_voiceStateGate)
            {
                bool isPreemptedOlderEmpty = !HasActiveTurn &&
                                             !IsPromotingSpeculative &&
                                             ConsumePreemptedOlderUtteranceMatchLocked(normalizedItemId);
                if (isPreemptedOlderEmpty)
                {
                    belongsToActiveUtterance = false;
                    if (IsCloudDecisionEffectivelyActive && !_voiceUtteranceActive && !_awaitingVoiceUtteranceFinal)
                        emptyPredecessorGeneration = _speechStoppedWatchdogGeneration;
                }
                else if (normalizedItemId is not null)
                {
                    belongsToActiveUtterance = !wasAlreadySuperseded &&
                        !_voiceUtteranceActive &&
                        (_activeUtteranceId is null || string.Equals(_activeUtteranceId, normalizedItemId, StringComparison.Ordinal));
                }
                else
                {
                    belongsToActiveUtterance = !_voiceUtteranceActive;
                }

                if (belongsToActiveUtterance)
                {
                    _awaitingVoiceUtteranceFinal = false;
                    _voiceUtteranceActive = false;
                    _activeUtteranceId = null;
                    _activeVoiceTelemetryUtteranceId = null;
                    _transcriptBuffer = string.Empty;
                    watchdogToCancel = DetachSpeechStoppedWatchdogLocked();
                }
                activeVoice = _voiceSessionActive;
                muted = _voiceMuted;
            }

            _telemetry.RecordEvent("transcription.empty_completed", Snapshot.TurnId, new Dictionary<string, object?>
            {
                ["raw_length"] = text.Length,
                ["had_active_turn"] = HasActiveTurn,
                ["preserved_newer_utterance"] = !belongsToActiveUtterance
            });

            if (emptyPredecessorGeneration is { } emptyGeneration)
                return await FlushDeferredVoiceFragmentsIfNeededAsync("decision_predecessor_empty",
                    emptyGeneration, ct, EffectiveEntryStillValid, capturedVoiceGen).ConfigureAwait(false);
            if (!belongsToActiveUtterance)
                return null;

            TryCancel(watchdogToCancel);
            DiscardPendingSpeculative(reason: "empty_final");
            ClearPrefetchedFrame(preserveVisualWarmup: true);
            lock (_latencyGate)
                _lastSpeechStoppedAtMonotonic = null;

            if (!HasActiveTurn)
            {
                var flushed = await FlushDeferredVoiceFragmentsIfNeededAsync("empty_newer_final", expectedWatchdogGeneration: null, ct, EffectiveEntryStillValid).ConfigureAwait(false);
                if (flushed is not null)
                    return flushed;

                _transcriptFeedback.Clear();
                UpdateSnapshot(s => s with
                {
                    State = activeVoice ? AgentSessionState.Listening : AgentSessionState.Idle,
                    StatusText = activeVoice ? (muted ? "已静音" : "正在聆听…") : "Ready",
                    LiveTranscript = string.Empty,
                    VoiceActive = activeVoice
                });
            }
            return null;
        }

        // 2b. PR #86 + PR #96: Defer & coalesce preempted utterance A's Final when newer speech B is already active
        // (preserving immutable utterance_id lineage across deferred fragments!).
        bool isPreemptedOlderUtterance = false;
        bool snapshotUtteranceActive = false;
        bool snapshotAwaitingFinal = false;
        bool noiseOnly = VoiceBargeInPolicy.ShouldDropNoiseFinalTranscript(finalPrompt, hasActiveTurn: false);
        bool decisionBrake = IsCloudDecisionEffectivelyActive && ActiveTurnBargeInGuard.IsStandaloneBrake(finalPrompt);
        bool explicitCancel = ActiveTurnBargeInGuard.IsExplicitCancelOrStopUtterance(finalPrompt);
        bool decisionRedirect = IsCloudDecisionEffectivelyActive && !decisionBrake &&
            (explicitCancel || VoiceRouter.ClassifySteering(finalPrompt) == SteeringFragment.Redirect ||
             PartialASRShadowEvaluator.IsCorrectionTail(finalPrompt));
        bool cancelEarlier = decisionBrake || decisionRedirect || explicitCancel;
        int discardedBuffered = 0, bufferedCount = 0;
        bool stoppedIdleChain = false;
        List<string>? retiredPredecessors = null;
        ulong? settledChainGeneration = null;
        string? immutableTelemetryUid;
        CancellationTokenSource? matchedWatchdog = null;
        lock (_voiceStateGate)
        {
            if (!EffectiveEntryStillValid() || _requireFreshDecisionOnset || IsUtteranceResolved(normalizedItemId))
                return null;
            if (!HasActiveTurn && !IsPromotingSpeculative)
            {
                if (!noiseOnly && normalizedItemId is not null && _preemptedUtteranceIds.Count != 0 &&
                    (_preemptedUtteranceIds.Contains(normalizedItemId) || MatchesForegroundUtteranceLocked(normalizedItemId, null)))
                    retiredPredecessors = [];
                isPreemptedOlderUtterance = ConsumePreemptedOlderUtteranceMatchLocked(normalizedItemId);
                snapshotUtteranceActive = _voiceUtteranceActive;
                snapshotAwaitingFinal = _awaitingVoiceUtteranceFinal;
                if (!isPreemptedOlderUtterance && !noiseOnly && !cancelEarlier && AwaitingDecisionPredecessorLocked)
                {
                    // Even a real successor cannot authorize an unknown predecessor.
                    // Hold it in the same bounded buffer, after the missing segment.
                    if (normalizedItemId is null || normalizedItemId != _activeVoiceTelemetryUtteranceId)
                        return null;
                    RecordPreemptedUtteranceIdLocked(normalizedItemId);
                    _preemptedUtteranceIds.Remove(normalizedItemId);
                    isPreemptedOlderUtterance = true;
                    _voiceUtteranceActive = _awaitingVoiceUtteranceFinal = false;
                    _activeUtteranceId = _activeVoiceTelemetryUtteranceId = null;
                    _transcriptBuffer = string.Empty;
                    matchedWatchdog = DetachSpeechStoppedWatchdogLocked();
                }
            }
            if (normalizedItemId is not null && !MarkUtteranceResolved(normalizedItemId))
                return null;
            if (isPreemptedOlderUtterance)
            {
                immutableTelemetryUid = normalizedItemId;
                // Claim and buffer together so a racing stop cannot be overtaken by an
                // older Final or by a newer empty Final attempting to flush the buffer.
                lock (_turnControlGate)
                {
                    if (!EffectiveEntryStillValid() || TurnEpoch != initialRouteEpoch)
                        return null;
                    if (IsCloudDecisionEffectivelyActive && normalizedItemId is not null &&
                        !_preemptedUtteranceOrder.Contains(normalizedItemId))
                        return null;
                    if (cancelEarlier)
                    {
                        _cloudDecision?.Reset();
                        discardedBuffered = decisionBrake || decisionRedirect
                            ? RetireThroughDecisionBrakeLocked(normalizedItemId, retiredPredecessors)
                            : _unactedVoiceBuffer.ClearAndCount();
                    }
                    // A compound redirect replaces the cancelled prefix. The full
                    // correction, including its negation, precedes any newer words.
                    if (!noiseOnly && (!cancelEarlier || decisionRedirect))
                    {
                        immutableTelemetryUid ??= _telemetry.AllocateUtteranceId();
                        DateTimeOffset now = _voiceClock();
                        _unactedVoiceBuffer.Record(finalPrompt, now, now, immutableTelemetryUid, allowCompoundRedirect: decisionRedirect,
                            speechOrder: IsCloudDecisionEffectivelyActive ? _preemptedUtteranceOrder : null);
                        bufferedCount = _unactedVoiceBuffer.Count;
                    }
                    if (!noiseOnly)
                        _hasDeferredPreemptedVoiceFragments = !_unactedVoiceBuffer.IsEmpty;
                    if (!noiseOnly && !cancelEarlier && _hasDeferredPreemptedVoiceFragments && normalizedItemId is not null)
                    {
                        if (IsCloudDecisionEffectivelyActive && utteranceMetrics?.TranscriptRepaired == true)
                            _cloudDecision?.Reset();
                        else if (!IsActiveSpeakerAdmissionEnabled)
                            _cloudDecision?.DeferFinal(normalizedItemId, finalPrompt);
                    }
                    if (IsCloudDecisionEffectivelyActive && !_voiceUtteranceActive && !_awaitingVoiceUtteranceFinal &&
                        !AwaitingDecisionPredecessorLocked && _hasDeferredPreemptedVoiceFragments)
                        settledChainGeneration = _speechStoppedWatchdogGeneration;
                }
            }
            else
            {
                bool matchesCurrent = normalizedItemId is null ||
                                      (_activeUtteranceId is not null &&
                                       string.Equals(_activeUtteranceId, normalizedItemId, StringComparison.Ordinal));
                immutableTelemetryUid = matchesCurrent
                    ? (_activeVoiceTelemetryUtteranceId ?? normalizedItemId)
                    : (normalizedItemId ?? _activeVoiceTelemetryUtteranceId);
                if (matchesCurrent || _activeUtteranceId is null)
                {
                    // Only a real successor supersedes outstanding speech. A cough or
                    // punctuation-only Final can arrive before the previous actual words.
                    if (!noiseOnly)
                        ResolvePreemptedUtterancesLocked(retiredPredecessors);
                    _awaitingVoiceUtteranceFinal = false;
                    _voiceUtteranceActive = false;
                    _activeUtteranceId = null;
                    matchedWatchdog = DetachSpeechStoppedWatchdogLocked();
                    if (decisionBrake || decisionRedirect)
                    {
                        lock (_turnControlGate)
                        {
                            // Retire the epoch while claiming the stop. An older Final may
                            // have left the UID ledger but not yet entered the replay buffer.
                            if (_activeTurn is null && !IsPromotingSpeculative && TurnEpoch == initialRouteEpoch)
                            {
                                _unactedVoiceBuffer.Clear();
                                _hasDeferredPreemptedVoiceFragments = false;
                                if (decisionBrake)
                                {
                                    AdvanceTurnEpoch();
                                    stoppedIdleChain = true;
                                }
                            }
                        }
                    }
                }
                _transcriptBuffer = text;
            }
        }
        TryCancel(matchedWatchdog);
        // A barge-in can outlive its original turn. Only settle the IDs that
        // this idle Final actually retired, never an unrelated speaker's hold.
        if (retiredPredecessors is not null)
            foreach (string uid in retiredPredecessors)
                ReleaseVoiceHold(uid);
        immutableTelemetryUid ??= _telemetry.AllocateUtteranceId();

        if (stoppedIdleChain)
        {
            ReleaseVoiceHold(immutableTelemetryUid);
            DiscardPendingSpeculative("cancelled", onlyIfMatchesUtteranceId: immutableTelemetryUid);
            ClearPrefetchedFrame();
            _transcriptFeedback.Clear();
            return null;
        }

        if (isPreemptedOlderUtterance)
        {
            ReleaseVoiceHold(normalizedItemId);
            if (cancelEarlier)
            {
                if (discardedBuffered > 0)
                {
                    _telemetry.RecordEvent("voice.unacted_discarded", Snapshot.TurnId, new Dictionary<string, object?>
                    {
                        ["reason"] = "explicit_cancel",
                        ["discarded_count"] = discardedBuffered,
                        ["utterance_id"] = immutableTelemetryUid
                    });
                }
            }
            else if (!noiseOnly)
            {
                DiscardPendingSpeculative(reason: "cancelled", utteranceId: immutableTelemetryUid, onlyIfMatchesUtteranceId: immutableTelemetryUid);
                _telemetry.RecordEvent("voice.fragment_deferred_while_speaking", Snapshot.TurnId, new Dictionary<string, object?>
                {
                    ["buffered_count"] = bufferedCount,
                    ["utterance_id"] = immutableTelemetryUid,
                    ["voice_utterance_active"] = snapshotUtteranceActive,
                    ["awaiting_newer_final"] = snapshotAwaitingFinal
                });
            }
            if (settledChainGeneration is { } settled)
                return await FlushDeferredVoiceFragmentsIfNeededAsync("decision_chain_settled",
                    settled, ct, EffectiveEntryStillValid, capturedVoiceGen).ConfigureAwait(false);
            return null;
        }

        if (!EffectiveEntryStillValid() ||
            TryHandleReviewFinal(finalPrompt, normalizedItemId, utteranceMetrics, initialRouteEpoch, capturedVoiceGen))
        {
            ClearPendingVoiceAdmissionForUid(normalizedItemId ?? immutableTelemetryUid);
            ResolveActiveTurnFollowUpSpeech(normalizedItemId ?? immutableTelemetryUid);
            return null;
        }

        // 4. Active-turn cooperative voice router: Ignore / Brake / Merge / Steer (PR #39 + PR #120).
        if (HasActiveTurn || IsPromotingSpeculative)
        {
            DiscardPendingSpeculative(reason: "cancelled");
            bool unacted;
            lock (_turnControlGate)
                unacted = IsPromotingSpeculative || IsActiveTurnUnactedVoiceLocked(_activeTurn);

            var router = CreateVoiceRouter();
            VoiceRouteDecision route = router.Route(finalPrompt, utteranceMetrics, unacted);
            switch (route.Kind)
            {
                case VoiceRouteDecisionKind.Ignore:
                {
                    ClearPendingVoiceAdmissionForUid(normalizedItemId ?? immutableTelemetryUid);
                    ClearPrefetchedFrame();
                    LiveSpeakerHint ignoredSpeaker = IsActiveSpeakerAdmissionEnabled
                        ? _speakerAudioTap.GetLiveSpeakerHint(normalizedItemId ?? immutableTelemetryUid)
                        : LiveSpeakerHint.Unknown;
                    var ignoreFields = VoiceTelemetryPrivacy.BuildBargeInIgnoredFields(
                        finalPrompt,
                        route.IgnoreReason ?? "ignored",
                        utteranceMetrics,
                        ignoredSpeaker,
                        _telemetry.KeepText);
                    _telemetry.RecordEvent("voice.barge_in_ignored", Snapshot.TurnId, ignoreFields);
                    // P0 #1: If preflight stamped this exact turn's PreflightSteeringBrakeUid and acoustic routing
                    // subsequently chose Ignore, atomically hard-revoke that turn regardless of desktop validity!
                    if (TryRevokePreflightSteeringBrake(normalizedItemId ?? immutableTelemetryUid) is { } ignoredRevoked)
                        await InterruptInternalAsync("voice_brake", discardSpeechHolds: false, expectedTurnEpoch: ignoredRevoked).ConfigureAwait(false);
                    ReleaseVoiceHold(normalizedItemId ?? immutableTelemetryUid);
                    if (TryConsumePreflightFinalBrake(normalizedItemId ?? immutableTelemetryUid, out long ignorePreflightEpoch, requiredEpoch: preflightTurnEpoch))
                        await InterruptInternalAsync("voice_brake", discardSpeechHolds: false, expectedTurnEpoch: ignorePreflightEpoch).ConfigureAwait(false);
                    return null;
                }

                case VoiceRouteDecisionKind.Brake:
                {
                    ClearPendingVoiceAdmissionForUid(normalizedItemId ?? immutableTelemetryUid);
                    long? steeringGateRevoked = TryRevokePreflightSteeringBrake(normalizedItemId ?? immutableTelemetryUid);
                    long brakeTargetEpoch = steeringGateRevoked
                        ?? (TryConsumePreflightFinalBrake(normalizedItemId ?? immutableTelemetryUid, out long preflightEpoch, requiredEpoch: preflightTurnEpoch)
                            ? preflightEpoch
                            : initialRouteEpoch);
                    // PR #120 Round-1 P0 #1 + PR #129 R3/R4 P1 #1: Re-verify BOTH voice generation AND frozen
                    // brakeTargetEpoch inside _turnControlGate so a stale Final can NEVER brake a newer turn!
                    long? brakingEpoch = steeringGateRevoked
                        ?? RevokePermitAndDetachBrakingHold(normalizedItemId ?? immutableTelemetryUid, EffectiveEntryStillValid, expectedTurnEpoch: brakeTargetEpoch);
                    if (brakingEpoch is { } validEpoch)
                        await InterruptInternalAsync("voice_brake", discardSpeechHolds: false, expectedTurnEpoch: validEpoch).ConfigureAwait(false);
                    return null;
                }

                case VoiceRouteDecisionKind.Steer:
                {
                    _ = TryConsumePreflightFinalBrake(normalizedItemId ?? immutableTelemetryUid, out _, requiredEpoch: preflightTurnEpoch);
                    // Yield the active plan FIRST so releasing the hold can never race a queued commit-risk action!
                    // Keep raw user text separate from [Voice admission] metadata so VoiceRouter.ClassifySteering,
                    // coalescing, and HUD feedback always see pure user text!
                    (string? steerAdmissionHeader, Func<string?>? steerAmbientProvider) =
                        PrepareVoiceAdmissionForTurn(immutableTelemetryUid, consume: false);
                    bool steered = EnqueueSteering(finalPrompt, immutableTelemetryUid, EffectiveEntryStillValid,
                        expectedTurnEpoch: initialRouteEpoch, mode: _options.JevMode,
                        voiceAdmissionHeader: steerAdmissionHeader,
                        ephemeralAmbientProvider: steerAmbientProvider);
                    if (!steered && TryRevokePreflightSteeringBrake(normalizedItemId ?? immutableTelemetryUid) is { } failedSteerRevoked)
                        await InterruptInternalAsync("voice_brake", discardSpeechHolds: false, expectedTurnEpoch: failedSteerRevoked).ConfigureAwait(false);
                    ReleaseVoiceHold(normalizedItemId ?? immutableTelemetryUid);
                    if (steered)
                    {
                        ClearPendingVoiceAdmissionForUid(immutableTelemetryUid);
                        return null;
                    }
                    if (!EffectiveEntryStillValid())
                        return null;
                    // Active turn finished just before EnqueueSteering — fall through cleanly with frozen initialRouteEpoch!
                    return await SubmitTurnCoreAsync(
                        finalPrompt,
                        fromVoice: true,
                        ct,
                        promotedSpeculative: null,
                        forceFreshCapture: false,
                        voiceUtteranceId: immutableTelemetryUid,
                        allowCompoundRedirect: true,
                        entryStillValid: EffectiveEntryStillValid,
                        expectedEpochForFallback: initialRouteEpoch).ConfigureAwait(false);
                }

                case VoiceRouteDecisionKind.Merge:
                default:
                {
                    // PR #170: Do NOT wake continuation hold before SubmitTurnCoreAsync advances TurnEpoch
                    // so the old plan can never sneak a continuation request ahead of the merged replacement turn!
                    ReleaseVoiceHold(normalizedItemId ?? immutableTelemetryUid, wakeContinuationHold: false);
                    try
                    {
                        return await SubmitTurnCoreAsync(
                            finalPrompt,
                            fromVoice: true,
                            ct,
                            promotedSpeculative: null,
                            forceFreshCapture: false,
                            voiceUtteranceId: immutableTelemetryUid,
                            allowCompoundRedirect: true,
                            entryStillValid: EffectiveEntryStillValid,
                            expectedEpochForFallback: initialRouteEpoch).ConfigureAwait(false);
                    }
                    finally
                    {
                        ResolveActiveTurnFollowUpSpeech(normalizedItemId ?? immutableTelemetryUid, expectedTurnEpoch: initialRouteEpoch);
                    }
                }
            }
        }

        if (normalizedItemId is not null)
            ReleaseVoiceHold(normalizedItemId);

        // 5. Idle noise-final drop (punctuation-only etc.) — clear noise B's telemetry UID before flushing
        // deferred earlier fragments so noise B can NEVER contaminate replayed fragment A's lineage!
        if (noiseOnly)
        {
            lock (_voiceStateGate)
            {
                if (string.Equals(_activeVoiceTelemetryUtteranceId, immutableTelemetryUid, StringComparison.Ordinal))
                    _activeVoiceTelemetryUtteranceId = null;
            }
            var flushedNoise = await FlushDeferredVoiceFragmentsIfNeededAsync("noise_newer_final", expectedWatchdogGeneration: null, ct, EffectiveEntryStillValid).ConfigureAwait(false);
            if (flushedNoise is not null)
                return flushedNoise;

            bool activeVoice;
            bool muted;
            lock (_voiceStateGate) { activeVoice = _voiceSessionActive; muted = _voiceMuted; }
            DiscardPendingSpeculative(reason: "empty_final");
            ClearPrefetchedFrame();
            _transcriptFeedback.Clear();
            UpdateSnapshot(s => s with
            {
                State = activeVoice ? AgentSessionState.Listening : AgentSessionState.Idle,
                StatusText = activeVoice ? (muted ? "已静音" : "正在聆听…") : "Ready",
                LiveTranscript = string.Empty,
                VoiceActive = activeVoice
            });
            return null;
        }

        if (decisionBrake)
            return null;

        // 6. TTFT-4 Final Verification Gate when a pending speculative turn exists!
        // Atomically capture (pending, publishSequence) ONCE so both pending and idle fallbacks enforce monotonic publishSequence!
        bool hasPendingSpec = TryPeekPendingSpeculativeForFinal(out PendingSpeculativeTurn? capturedPending, out long capturedPublishSequence);
        if (!HasActiveTurn && !IsPromotingSpeculative && hasPendingSpec)
        {
            return await HandleFinalTranscriptWithPendingSpeculativeAsync(finalPrompt, ct, immutableTelemetryUid,
                EffectiveEntryStillValid, initialRouteEpoch,
                normalizedItemId == immutableTelemetryUid && utteranceMetrics?.TranscriptRepaired != true,
                capturedPending, capturedPublishSequence).ConfigureAwait(false);
        }

        return await SubmitTurnCoreAsync(
            finalPrompt,
            fromVoice: true,
            ct,
            promotedSpeculative: null,
            forceFreshCapture: false,
            voiceUtteranceId: immutableTelemetryUid,
            entryStillValid: EffectiveEntryStillValid,
            expectedEpochForFallback: initialRouteEpoch,
            expectedSpeculativePublishSequence: capturedPublishSequence).ConfigureAwait(false);
    }

    private void ClearPendingVoiceTranscriptionHud(bool cancelAwaitingFinal)
    {
        bool shouldCancelOnset = false;
        lock (_voiceStateGate)
        {
            _transcriptBuffer = string.Empty;
            _voiceUtteranceActive = false;
            if (cancelAwaitingFinal && _awaitingVoiceUtteranceFinal)
            {
                if (!string.IsNullOrEmpty(_activeUtteranceId))
                    RecordCancelledUtteranceIdLocked(_activeUtteranceId);
                else
                    _pendingAnonymousCancelledFinalCount++;
                _activeUtteranceId = null;
                _awaitingVoiceUtteranceFinal = false;
                shouldCancelOnset = true;
            }
        }
        if (shouldCancelOnset)
            CancelSpeechStoppedWatchdog();
        lock (_latencyGate)
            _lastSpeechStoppedAtMonotonic = null;
        _transcriptFeedback.Clear();
        if (shouldCancelOnset)
            ClearPrefetchedFrame();
    }

    private void RecordCancelledUtteranceIdLocked(string id)
    {
        if (string.IsNullOrEmpty(id))
            return;
        // Atomically retire the cancelled UID in the resolved ledger so a duplicate late Final can NEVER re-admit it!
        MarkUtteranceResolved(id);
        if (_cancelledUtteranceIds.Add(id))
        {
            _cancelledUtteranceOrder.Enqueue(id);
            while (_cancelledUtteranceOrder.Count > 64)
            {
                string evicted = _cancelledUtteranceOrder.Dequeue();
                _cancelledUtteranceIds.Remove(evicted);
            }
        }
    }

    private void RecordStoppedOrSupersededUtteranceIdLocked(string id)
    {
        if (string.IsNullOrEmpty(id))
            return;
        if (_stoppedOrSupersededUtteranceIds.Add(id))
        {
            _stoppedOrSupersededUtteranceOrder.Enqueue(id);
            while (_stoppedOrSupersededUtteranceOrder.Count > 64)
            {
                string evicted = _stoppedOrSupersededUtteranceOrder.Dequeue();
                _stoppedOrSupersededUtteranceIds.Remove(evicted);
            }
        }
    }

    private void ResetCancelledUtteranceTracking()
    {
        lock (_voiceStateGate)
        {
            // ASR UIDs are session-wide and survive microphone restarts. Retain bounded
            // tombstones so delayed Finals cannot attach to speech after an unlock.
            RetirePendingSpeechLocked();
            foreach (string uid in _cancelledUtteranceIds)
                MarkUtteranceResolved(uid);
            _cancelledUtteranceIds.Clear();
            _cancelledUtteranceOrder.Clear();
            _stoppedOrSupersededUtteranceIds.Clear();
            _stoppedOrSupersededUtteranceOrder.Clear();
            _pendingAnonymousCancelledFinalCount = 0;
            lock (_speculativeGate)
                _voiceUtteranceLedger.ResolveAll();
        }
        lock (_turnControlGate)
            _hasDeferredPreemptedVoiceFragments = false;
    }

    // MARK: - Isolated Partial ASR Speculative Inference & Context-First Final Verification Gate (PR #53)

    private bool IsPromotingSpeculative { get { lock (_speculativeGate) return _isPromotingSpeculative; } }

    private nint CurrentActiveDisplayHandle(CapturedFrame? fallbackFrame = null)
    {
        if (ActiveDisplayHandleProviderForTesting is { } testOverride)
            return testOverride();
        nint live = _desktop.ActiveDisplayHandle;
        if (live != 0)
            return live;
        nint activeCaptured = _captureCoordinator.ActiveCapturedDisplayHandle;
        if (activeCaptured != 0)
            return activeCaptured;
        if (fallbackFrame is { MonitorHandle: not 0 } f)
            return f.MonitorHandle;
        if (_captureCoordinator.LatestCapturedFrame is { MonitorHandle: not 0 } latest)
            return latest.MonitorHandle;
        return 0;
    }

    private nint CurrentFrontmostWindowHandle(int pid)
    {
        if (FrontmostWindowHandleProviderForTesting is { } testOverride)
            return testOverride(pid);
        return _desktop.ActiveExternalWindowHandle;
    }

    private bool IsPictureGeometryCompatibleForSpeculation(CapturedFrame frame)
    {
        if (frame.ImageWidth <= 0 || frame.ImageHeight <= 0 || !frame.DesktopBounds.IsValid)
            return true;

        int w = Math.Max(1, frame.ImageWidth);
        int h = Math.Max(1, frame.ImageHeight);
        double rawPpp = ResolveDisplayPointsPerPixelForTier2(frame) ?? (frame.DesktopBounds.Width / (double)w);
        double ppp = Math.Round(rawPpp * 100.0) / 100.0;
        CursorSpeedPreset speed = _desktop.CursorSpeed;
        // Codex R2 P1: ALWAYS verify against the live model client so external SyncPictureGeometry updates
        // (e.g. DesktopAgentHost display resolution change) can never be masked by a stale local cache!
        if (!_model.MatchesSyncedPictureGeometry(w, h, ppp, speed))
            return false;

        if (_lastSyncedPictureWidth > 0 &&
            _lastSyncedPictureHeight > 0 &&
            _lastSyncedPointsPerPixel is { } syncedPpp &&
            _lastSyncedCursorSpeedPreset is { } syncedSpeed)
        {
            return _lastSyncedPictureWidth == w &&
                   _lastSyncedPictureHeight == h &&
                   Math.Abs(syncedPpp - ppp) < 0.01 &&
                   syncedSpeed == speed;
        }

        return true;
    }

    private void CancelSpeculativePromotionInFlight()
    {
        _ = InvalidateSpeculativePromotionDetachingCts(out var toCancel, out var semanticToCancel);
        TryCancel(toCancel);
        TryCancel(semanticToCancel);
    }

    /// <summary>
    /// Atomically invalidates any in-flight speculative promotion AND semantic verification under
    /// <c>_speculativeGate</c>, returning both CTSs for lock-free cancellation. Safe to invoke inside
    /// <c>_turnControlGate</c> (lock order <c>_turnControlGate -&gt; _speculativeGate</c>, PR #120 Round-3 P1).
    /// </summary>
    private bool InvalidateSpeculativePromotionDetachingCts(
        out CancellationTokenSource? toCancel,
        out CancellationTokenSource? semanticToCancel)
    {
        lock (_speculativeGate)
        {
            bool wasPromoting = _isPromotingSpeculative;
            unchecked { _speculativePromotionTaskId++; }
            toCancel = _speculativePromotionCts;
            _speculativePromotionCts = null;
            _isPromotingSpeculative = false;

            unchecked { _speculativeSemanticVerifyGeneration++; }
            semanticToCancel = _pendingSemanticVerify?.Cts;
            _pendingSemanticVerify = null;
            return wasPromoting;
        }
    }

    private bool IsSpeculativePromotionTaskCurrent(ulong? promotionTaskId)
    {
        if (promotionTaskId is not { } id)
            return false;
        lock (_speculativeGate)
            return _isPromotingSpeculative && _speculativePromotionTaskId == id;
    }

    private void ResetSpeculativeMismatchBackoff()
    {
        lock (_speculativeGate)
        {
            _speculativeMismatchStreak = 0;
            _speculativeMismatchCooldownUntil = null;
        }
    }

    private string? ResolveTelemetryUtteranceId(string? explicitUtteranceId)
    {
        if (!string.IsNullOrWhiteSpace(explicitUtteranceId))
            return explicitUtteranceId.Trim();
        lock (_voiceStateGate)
            return !string.IsNullOrWhiteSpace(_activeVoiceTelemetryUtteranceId)
                ? _activeVoiceTelemetryUtteranceId
                : _activeUtteranceId;
    }

    private void RecordSpeculativeSkipped(string reason, string? utteranceId = null, string trigger = SpeculativeTriggerSourceTag)
    {
        var fields = new Dictionary<string, object?>
        {
            ["reason"] = reason,
            ["trigger_source"] = trigger,
            ["request_dispatched"] = false
        };
        string? resolvedUid = ResolveTelemetryUtteranceId(utteranceId);
        if (!string.IsNullOrEmpty(resolvedUid))
            fields["utterance_id"] = resolvedUid;
        _telemetry.RecordEvent("speculative.skipped", Snapshot.TurnId, fields);
    }

    private void RecordSpeculativeMiss(
        string reason,
        string? utteranceId,
        bool requestDispatched,
        long expectedEpoch,
        PartialASRStrictDiffKind? mismatchKind = null,
        string trigger = SpeculativeTriggerSourceTag)
    {
        double now = _monotonicNowProvider();
        string? resolvedUid = ResolveTelemetryUtteranceId(utteranceId);
        lock (_speculativeGate)
        {
            if (expectedEpoch == TurnEpoch)
            {
                if (string.Equals(reason, "text_mismatch", StringComparison.Ordinal))
                {
                    if (mismatchKind != PartialASRStrictDiffKind.TailAppend && requestDispatched &&
                        (string.IsNullOrEmpty(resolvedUid) ||
                         _voiceUtteranceLedger.Insert(resolvedUid, VoiceUtteranceFlags.MismatchCounted)))
                    {
                        _speculativeMismatchStreak++;
                        if (_speculativeMismatchStreak >= 2)
                            _speculativeMismatchCooldownUntil = now + TerraRateLimitGate.DefaultCooldownSeconds;
                    }
                }
                else if (!string.Equals(reason, "cancelled", StringComparison.Ordinal))
                {
                    _speculativeMismatchStreak = 0;
                }
            }
        }
        var missFields = new Dictionary<string, object?>
        {
            ["hit"] = false,
            ["reason"] = reason,
            ["trigger_source"] = trigger,
            ["request_dispatched"] = requestDispatched
        };
        if (!string.IsNullOrEmpty(resolvedUid))
            missFields["utterance_id"] = resolvedUid;
        if (mismatchKind is { } kind)
            missFields["speculative_mismatch_kind"] = kind.ToTelemetryTag();
        _telemetry.RecordEvent("speculative.outcome", Snapshot.TurnId, missFields);
    }

    private bool ShouldSkipSpeculation(string? utteranceId = null, string trigger = SpeculativeTriggerSourceTag)
    {
        double now = _monotonicNowProvider();
        string? localReason = null;
        lock (_speculativeGate)
        {
            if (_speculativeMismatchCooldownUntil is { } until)
            {
                if (now >= until)
                {
                    _speculativeMismatchStreak = 0;
                    _speculativeMismatchCooldownUntil = null;
                }
                else
                {
                    localReason = "text_mismatch_cooldown";
                }
            }
        }

        string? reason = _model.SpeculativeSkipReason ?? localReason;
        if (reason is null)
            return false;

        RecordSpeculativeSkipped(reason, utteranceId, trigger);
        return true;
    }

    private bool DiscardPendingSpeculative(
        string? reason,
        string? utteranceId = null,
        string? onlyIfMatchesUtteranceId = null,
        string? onlyIfMatchesAltUtteranceId = null,
        PendingSpeculativeTurn? onlyIfSameInstance = null,
        PartialASRStrictDiffKind? mismatchKind = null)
    {
        PendingSpeculativeTurn? pending;
        SpeculativeLaunchStatus status;
        Guid? handleId;
        CancellationTokenSource? semanticCtsToCancel = null;
        lock (_speculativeGate)
        {
            pending = _pendingSpeculativeTurn;
            if (onlyIfSameInstance is not null && !ReferenceEquals(pending, onlyIfSameInstance))
                return false;
            if (pending is not null &&
                (onlyIfMatchesUtteranceId is not null || onlyIfMatchesAltUtteranceId is not null))
            {
                bool matched = !string.IsNullOrEmpty(pending.UtteranceId) &&
                    ((onlyIfMatchesUtteranceId is not null &&
                      string.Equals(pending.UtteranceId, onlyIfMatchesUtteranceId, StringComparison.Ordinal)) ||
                     (onlyIfMatchesAltUtteranceId is not null &&
                      string.Equals(pending.UtteranceId, onlyIfMatchesAltUtteranceId, StringComparison.Ordinal)));
                if (!matched)
                    return false;
            }
            _pendingSpeculativeTurn = null;
            status = pending?.LaunchStatus ?? SpeculativeLaunchStatus.Skipped;
            handleId = pending?.HandleId;
            if (_pendingSemanticVerify is { } sv && (pending is null || ReferenceEquals(sv.Pending, pending)))
            {
                semanticCtsToCancel = sv.Cts;
                if (reason is "user_cleared_annotations" or "annotations_cleared")
                {
                    // Codex R1 P1 #2: Clearing desktop annotations invalidates ONLY the speculative screenshot,
                    // NOT the user's Final! Keep ownership intact so the verify task wakes and submits a clean
                    // fresh-capture cold fallback instead of swallowing the Final.
                    sv.InvalidatedSpeculativeOnly = true;
                }
                else
                {
                    unchecked { _speculativeSemanticVerifyGeneration++; }
                    _pendingSemanticVerify = null;
                }
            }
        }
        TryCancel(semanticCtsToCancel);
        if (pending is null)
            return false;

        // PR #111: Atomically cancel and query cross-thread dispatch state across ALL launch phases!
        bool requestDispatched = pending.Attempt.CancelAndQueryDispatched();
        TryCancel(pending.LaunchCts);
        if (status == SpeculativeLaunchStatus.Active && handleId is { } id)
            _ = _model.DiscardSpeculativeResponseAsync(id);

        if (reason is not null && status != SpeculativeLaunchStatus.Skipped)
            RecordSpeculativeMiss(reason, utteranceId ?? pending.UtteranceId, requestDispatched, pending.TurnEpoch,
                mismatchKind, pending.Attempt.TriggerSource);
        return true;
    }

    private void MaybeLaunchSpeculativeInference(
        string partialText,
        SpeechUtteranceMetrics? utteranceMetrics,
        string? utteranceId,
        long stopEpoch)
    {
        if (IsActiveSpeakerAdmissionEnabled ||
            !_options.SpeculativePartialAsrEnabled ||
            !_model.SupportsSpeculativeResponses ||
            HasActiveTurn ||
            IsPromotingSpeculative ||
            IsVerifyingSpeculativeSemanticForTesting ||
            TurnEpoch != stopEpoch)
        {
            return;
        }

        bool voiceActive;
        bool muted;
        bool awaitingFinal;
        lock (_voiceStateGate)
        {
            voiceActive = _voiceSessionActive;
            muted = _voiceMuted;
            awaitingFinal = _awaitingVoiceUtteranceFinal;
        }

        if (!voiceActive || muted || !awaitingFinal)
            return;

        string? resolvedUid = ResolveTelemetryUtteranceId(utteranceId);

        // TTFT-4.1 (One Commit, One Bet): enforce at most one speculative launch per utterance commit.
        if (!string.IsNullOrEmpty(resolvedUid))
        {
            bool alreadySpeculated;
            lock (_speculativeGate)
                alreadySpeculated = _voiceUtteranceLedger.Contains(resolvedUid, VoiceUtteranceFlags.Speculated);
            if (alreadySpeculated)
            {
                RecordSpeculativeSkipped("duplicate_utterance", resolvedUid);
                return;
            }
        }

        // PR #86: When earlier fragment(s) from the same multi-clause utterance are buffered for coalescing,
        // skip speculating on the bare trailing partial so incomplete partials never waste tokens or trip cooldown.
        bool hasBufferedDeferred;
        lock (_turnControlGate)
            hasBufferedDeferred = HasLiveDeferredFragmentsLocked(_voiceClock());
        if (hasBufferedDeferred)
        {
            RecordSpeculativeSkipped("deferred_voice_fragments", resolvedUid);
            return;
        }

        if (_desktop.IsInUnstableDisplayTransition)
        {
            RecordSpeculativeSkipped("display_transition", resolvedUid);
            return;
        }

        string trimmed = (partialText ?? string.Empty).Trim();
        string strictKey = PartialASRShadowEvaluator.StrictPromotionKey(trimmed);
        if (trimmed.Length == 0 || strictKey.Length == 0)
            return;

        if (ActiveTurnBargeInGuard.IsExplicitCancelOrStopUtterance(trimmed))
            return;

        double minPeakRms = _options.VadMinUtterancePeakRms;
        if (utteranceMetrics is { } metrics && minPeakRms > 0.0 && metrics.PeakRms < minPeakRms)
            return;

        string? existingUidToDiscard = null;
        bool hasExisting = false;
        bool duplicateExisting = false;
        lock (_speculativeGate)
        {
            if (_pendingSpeculativeTurn is { } existing)
            {
                if (!string.IsNullOrEmpty(resolvedUid) &&
                    string.Equals(existing.UtteranceId, resolvedUid, StringComparison.Ordinal))
                {
                    duplicateExisting = true;
                }
                else
                {
                    hasExisting = true;
                    existingUidToDiscard = existing.UtteranceId;
                }
            }
        }
        if (duplicateExisting)
        {
            RecordSpeculativeSkipped("duplicate_utterance", resolvedUid);
            return;
        }
        if (hasExisting)
            DiscardPendingSpeculative(reason: "cancelled", utteranceId: existingUidToDiscard);

        if (ShouldSkipSpeculation(resolvedUid))
            return;

        int frontPid = _desktop.ActiveExternalProcessId;
        nint frontWindow = CurrentFrontmostWindowHandle(frontPid);
        CapturedFrame? peekedFrame = null;
        _ = _captureCoordinator.TryPeekFreshPrefetchedFrame(out peekedFrame, out _);
        nint initialDisplay = CurrentActiveDisplayHandle(peekedFrame);
        ulong snapshotMemoryRevision = MemoryRevision;
        double launchedAtMonotonic = _monotonicNowProvider();

        // PR #111 Round-1 P1 #5: Atomically re-verify stopEpoch, awaiting state, and utterance identity BEFORE
        // publishing _pendingSpeculativeTurn so an interrupt during foreground queries NEVER launches a stale bet!
        lock (_voiceStateGate)
        {
            if (!_voiceSessionActive || _voiceMuted || !_awaitingVoiceUtteranceFinal ||
                TurnEpoch != stopEpoch || HasActiveTurn || IsPromotingSpeculative)
            {
                return;
            }
            if (!string.IsNullOrEmpty(resolvedUid) &&
                (_cancelledUtteranceIds.Contains(resolvedUid) ||
                 (_activeUtteranceId is not null && !string.Equals(_activeUtteranceId, resolvedUid, StringComparison.Ordinal))))
            {
                return;
            }

            var pending = new PendingSpeculativeTurn
            {
                Token = Guid.NewGuid(),
                UtteranceId = resolvedUid,
                PartialText = trimmed,
                StrictPromotionKey = strictKey,
                TurnEpoch = stopEpoch,
                FrontmostPid = frontPid,
                FrontmostWindowHandle = frontWindow,
                DisplayHandle = initialDisplay,
                DisplayTopologyRevision = _desktop.DisplayTopologyRevision,
                MemoryRevision = snapshotMemoryRevision,
                DesktopClearRevision = CurrentDesktopClearRevision,
                LaunchCursorSpeed = _desktop.CursorSpeed,
                LaunchedAtMonotonic = launchedAtMonotonic,
                LaunchStatus = SpeculativeLaunchStatus.Launching
            };
            TryLaunchSpeculationLocked(pending);
        }
    }

    private bool TryLaunchSpeculationLocked(PendingSpeculativeTurn pending)
    {
        lock (_speculativeGate)
        {
            if (_pendingSemanticVerify is not null)
                return false;
            if (pending.Decision is { } plan)
            {
                VoiceUtteranceFlags forbidden = plan.Proposal.SalvagedPostStop
                    ? (VoiceUtteranceFlags.Speculated | VoiceUtteranceFlags.Resolved)
                    : (VoiceUtteranceFlags.Speculated | VoiceUtteranceFlags.Resolved | VoiceUtteranceFlags.Stopped);
                if (_pendingSpeculativeTurn is not null || _isPromotingSpeculative ||
                    _voiceUtteranceLedger.Contains(pending.UtteranceId, forbidden) ||
                    _cloudDecision?.TryClaim(plan.Proposal) != true)
                    return false;
            }
            if (!string.IsNullOrEmpty(pending.UtteranceId) &&
                !_voiceUtteranceLedger.Insert(pending.UtteranceId, VoiceUtteranceFlags.Speculated))
                return false;
            var cts = pending.LaunchCts = new CancellationTokenSource();
            pending.PublishSequence = ++_speculativePublishSequence;
            _pendingSpeculativeTurn = pending;
            pending.LaunchTask = Task.Run(() => RunSpeculativeLaunchAsync(pending, cts.Token), CancellationToken.None);
            return true;
        }
    }

    private async Task RunSpeculativeLaunchAsync(PendingSpeculativeTurn pending, CancellationToken ct)
    {
        bool IsStillValid()
        {
            if (ct.IsCancellationRequested || pending.Attempt.IsCancelled || TurnEpoch != pending.TurnEpoch || HasActiveTurn)
                return false;
            if (pending.Decision is { } plan && !pending.Attempt.WasDispatched && !MaySendDecisionPlan(plan))
                return false;
            lock (_voiceStateGate)
            {
                if (_voiceMuted || !_voiceSessionActive)
                    return false;
            }
            lock (_speculativeGate)
                return ReferenceEquals(_pendingSpeculativeTurn, pending);
        }

        try
        {
            if (!IsStillValid())
                return;

            // Pure read-only frame resolution: NEVER calls FinalizeCapturedFrame, UpdateCoordinateSpace,
            // SyncPictureGeometry, or consumes pending notices prior to Final verification!
            // Shared ResolveInitialVoiceFrameAsync (consume: false) reuses verified warmed/prewarmed frames or captures fresh.
            CapturedFrame? resolvedFrame = null;
            bool reusedWarmedScreenshot = false;
            long? specFrameAccessRev = null;
            if (TryReadScreenAccessRevision(out long launchAccessRev, out CancellationToken launchRevokeCt) && _options.EnableAutoCaptureOnTurnStart)
            {
                specFrameAccessRev = launchAccessRev;
                ResolvedInitialVoiceFrame specResolved = await ResolveInitialVoiceFrameAsync(
                    consume: false,
                    invalidatedByInterruptedTurn: false,
                    forceFreshCapture: false,
                    livePid: pending.FrontmostPid,
                    liveWindowHandle: pending.FrontmostWindowHandle,
                    liveDisplayHandle: pending.DisplayHandle,
                    expectedScreenAccessRevision: launchAccessRev,
                    revocationCt: launchRevokeCt,
                    ct: ct).ConfigureAwait(false);
                resolvedFrame = specResolved.Frame;
                reusedWarmedScreenshot = specResolved.ReusedWarmedScreenshot;
            }

            if (!IsStillValid())
                return;

            // Re-verify ScreenAccessEnabled & revision after async capture so disabling (even false->true) mid-capture
            // NEVER attaches a screenshot to a speculative request.
            if (resolvedFrame is not null && (specFrameAccessRev is not { } capRev || !IsScreenAccessStillValid(capRev)))
            {
                lock (_speculativeGate)
                {
                    if (ReferenceEquals(_pendingSpeculativeTurn, pending))
                    {
                        pending.LaunchStatus = SpeculativeLaunchStatus.Skipped;
                        _pendingSpeculativeTurn = null;
                    }
                }
                return;
            }

            if (resolvedFrame is not null)
            {
                if (!IsPictureGeometryCompatibleForSpeculation(resolvedFrame))
                {
                    RecordSpeculativeSkipped("geometry_changed", pending.UtteranceId, pending.Attempt.TriggerSource);
                    lock (_speculativeGate)
                    {
                        if (ReferenceEquals(_pendingSpeculativeTurn, pending))
                        {
                            pending.LaunchStatus = SpeculativeLaunchStatus.Skipped;
                            _pendingSpeculativeTurn = null;
                        }
                    }
                    return;
                }

                if (pending.DisplayHandle == 0)
                    pending.DisplayHandle = CurrentActiveDisplayHandle(resolvedFrame);

                // PR #111 Round-2 P1 #4: Unify post-capture focus & frame handle consistency check across BOTH
                // prewarmed AND freshly captured frames right before HTTP dispatch (catching A->B->A bounce on fresh capture!).
                int livePidAfterCap = _desktop.ActiveExternalProcessId;
                nint liveWindowAfterCap = CurrentFrontmostWindowHandle(livePidAfterCap);
                nint liveDisplayAfterCap = CurrentActiveDisplayHandle(resolvedFrame);
                if (!SessionCaptureCoordinator.IsPrefetchedFrameCompatible(
                        resolvedFrame,
                        pending.FrontmostPid,
                        pending.FrontmostWindowHandle,
                        pending.DisplayHandle,
                        livePidAfterCap,
                        liveWindowAfterCap,
                        liveDisplayAfterCap))
                {
                    lock (_speculativeGate)
                    {
                        if (ReferenceEquals(_pendingSpeculativeTurn, pending))
                        {
                            pending.LaunchStatus = SpeculativeLaunchStatus.Skipped;
                            _pendingSpeculativeTurn = null;
                        }
                    }
                    return;
                }
            }

            if (ShouldSkipSpeculation(pending.UtteranceId, pending.Attempt.TriggerSource))
            {
                lock (_speculativeGate)
                {
                    if (ReferenceEquals(_pendingSpeculativeTurn, pending))
                    {
                        pending.LaunchStatus = SpeculativeLaunchStatus.Skipped;
                        _pendingSpeculativeTurn = null;
                    }
                }
                return;
            }

            var (peekedNotices, peekedNoticeCount) = PeekMemoryUpdateNotices();
            string? peekedInterrupted = PeekInterruptedActionSummary();
            string? peekedVisual = PeekVisualSummary();
            var (peekedClearNotice, peekedClearRev) = PeekUserClearedNotice();

            string instructions = BuildTurnSystemInstructions(resolvedFrame, summaryOnly: false);

            PixelRect? composerPictureRect = ComputeComposerPictureRect(_desktop.GetComposerExclusionRect(), resolvedFrame);
            CursorSpeedPreset launchCursorSpeed = _desktop.CursorSpeed;
            pending.LaunchCursorSpeed = launchCursorSpeed;
            string turnHeader = _wire.BuildTurnHeader(
                _clock(),
                _sessionClock.Elapsed.TotalSeconds,
                lastRoundTripSeconds: null,
                resolvedFrame?.ImageWidth ?? 0,
                resolvedFrame?.ImageHeight ?? 0,
                _desktop.HeldInputs,
                focusedUiSummary: null,
                activeTaskSummary: _tasks.FormatSummaryLine(),
                inputSource: "voice",
                composerPictureRect: composerPictureRect,
                multiDisplaySummary: _desktop.DescribeMultiDisplayTopology(),
                interruptedActionsSummary: peekedInterrupted,
                memoryUpdateNotices: peekedNotices,
                interruptedDrawingSummary: peekedVisual,
                userClearedAnnotationsNotice: peekedClearNotice,
                displayPointsPerPixel: ResolveDisplayPointsPerPixelForTier2(resolvedFrame),
                cursorSpeedPreset: launchCursorSpeed,
                visibleOverlaysSummary: _overlayProjector.DescribeVisibleOverlays());

            string requestText = pending.Decision is { } early
                ? $"{LivePartialNotice}\n{early.Prompt}"
                : pending.PartialText;
            string? specFrameSummary = resolvedFrame is not null ? BuildInitialFrameCaption(resolvedFrame, seq: 0) : null;
            string specHeaderWithFrame = string.IsNullOrWhiteSpace(specFrameSummary)
                ? turnHeader
                : string.IsNullOrWhiteSpace(turnHeader)
                    ? specFrameSummary
                    : $"{turnHeader}\n{specFrameSummary}";
            string framedUserText = string.IsNullOrWhiteSpace(specHeaderWithFrame)
                ? requestText
                : $"{specHeaderWithFrame}\n\n{requestText}";

            var images = resolvedFrame is not null
                ? new[]
                {
                    new FrameAttachment(
                        resolvedFrame.Jpeg,
                        resolvedFrame.ImageWidth,
                        resolvedFrame.ImageHeight,
                        string.Empty)
                }
                : Array.Empty<FrameAttachment>();

            if (!IsStillValid())
                return;

            if (CurrentDesktopClearRevision != pending.DesktopClearRevision)
                return;

            if (resolvedFrame is not null && (specFrameAccessRev is not { } sendRev || !IsScreenAccessStillValid(sendRev)))
                return;

            pending.Frame = resolvedFrame;
            pending.ReusedWarmedScreenshot = reusedWarmedScreenshot;
            pending.FrameScreenAccessRevision = resolvedFrame is not null ? specFrameAccessRev : null;
            pending.PeekedMemoryNoticeCount = peekedNoticeCount;
            pending.PeekedInterruptedActionSummary = peekedInterrupted;
            pending.PeekedVisualSummary = peekedVisual;
            pending.PeekedUserClearedNotice = peekedClearNotice;
            pending.PeekedUserClearedNoticeRevision = peekedClearRev;
            pending.SpeculativeHeaderWithFrame = specHeaderWithFrame;

            var specRequest = new ModelTurnRequest(
                Instructions: instructions,
                UserText: framedUserText,
                Images: images,
                IsContinuation: false);

            Guid? handleId = await _model.StartSpeculativeResponseAsync(
                specRequest,
                pending.UtteranceId,
                pending.Attempt,
                ct).ConfigureAwait(false);
            if (handleId is null)
            {
                lock (_speculativeGate)
                {
                    if (ReferenceEquals(_pendingSpeculativeTurn, pending))
                    {
                        pending.LaunchStatus = SpeculativeLaunchStatus.Failed;
                        pending.FailureReason = "speculative_failed";
                    }
                }
                return;
            }

            if (!IsStillValid())
            {
                _ = pending.Attempt.CancelAndQueryDispatched();
                await _model.DiscardSpeculativeResponseAsync(handleId.Value).ConfigureAwait(false);
                return;
            }

            lock (_speculativeGate)
            {
                if (ReferenceEquals(_pendingSpeculativeTurn, pending))
                {
                    pending.HandleId = handleId.Value;
                    pending.LaunchStatus = SpeculativeLaunchStatus.Active;
                }
                else
                {
                    _ = pending.Attempt.CancelAndQueryDispatched();
                    _ = _model.DiscardSpeculativeResponseAsync(handleId.Value);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Expected on discard/interrupt.
        }
        catch
        {
            lock (_speculativeGate)
            {
                if (ReferenceEquals(_pendingSpeculativeTurn, pending))
                {
                    pending.LaunchStatus = SpeculativeLaunchStatus.Failed;
                    pending.FailureReason = "speculative_failed";
                }
            }
        }
    }

    /// <summary>
    /// Evaluates context invariants <c>(frontmostPid, frontmostWindowHandle, liveDisplayHandle, memoryRevision)</c>.
    /// Returns the miss reason string if any invariant diverged, or <c>null</c> when all match (PR #53).
    /// </summary>
    private string? VerifySpeculativeContextInvariants(PendingSpeculativeTurn pending)
    {
        if (pending.Decision is { } plan && !DecisionDesktopCurrent(plan.Onset, plan.Proposal))
            return "decision_context_changed";
        if (_desktop.IsInUnstableDisplayTransition)
            return "display_transition";
        if (_desktop.DisplayTopologyRevision != pending.DisplayTopologyRevision)
            return "display_changed";
        if (pending.Frame is not null && !ScreenAccessEnabled)
            return "screen_access_changed";
        // Codex R1 P1 #1: Re-verify cursor speed preset & picture geometry at promotion time now that
        // SyncPictureGeometry no longer bumps _conversationStateVersion (preserving KV chain!).
        if (_desktop.CursorSpeed != pending.LaunchCursorSpeed)
            return "cursor_speed_changed";
        if (pending.Frame is { } specFrame && !IsPictureGeometryCompatibleForSpeculation(specFrame))
            return "geometry_changed";
        int livePid = _desktop.ActiveExternalProcessId;
        if (livePid != pending.FrontmostPid)
            return "frontmost_changed";
        if (CurrentFrontmostWindowHandle(livePid) != pending.FrontmostWindowHandle)
            return "window_changed";
        if (pending.DisplayHandle != 0)
        {
            nint liveDisplay = CurrentActiveDisplayHandle();
            if (liveDisplay != 0 && liveDisplay != pending.DisplayHandle)
                return "display_changed";
        }
        if (MemoryRevision != pending.MemoryRevision)
            return "memory_changed";
        if (CurrentDesktopClearRevision != pending.DesktopClearRevision)
            return "annotations_cleared";
        lock (_turnControlGate)
            if (!DecisionPrefixMatchesLocked(pending.Decision?.Proposal, HasLiveDeferredFragmentsLocked(_voiceClock())))
                return pending.Decision is null ? "deferred_fragments_added" : "deferred_fragments_changed";
        return null;
    }

    private (string EarlyText, string FinalText, int PriorCount, bool PrefixValid) BuildSemanticVerificationPair(
        PendingSpeculativeTurn pending,
        string finalPrompt)
    {
        lock (_turnControlGate)
        {
            bool hasDeferred = HasLiveDeferredFragmentsLocked(_voiceClock());
            if (pending.Decision is { } earlyPlan)
            {
                if (!DecisionPrefixMatchesLocked(earlyPlan.Proposal, hasDeferred))
                    return (pending.PartialText, finalPrompt, earlyPlan.Proposal.Predecessors.Length, false);

                var preds = earlyPlan.Proposal.Predecessors;
                if (preds.Length == 0)
                    return (pending.PartialText, finalPrompt, 0, true);

                string[] priorTexts = preds.Select(static p => p.Text).ToArray();
                string earlyFull = PersistentVoiceClient.JoinContinuationSegments([.. priorTexts, pending.PartialText]);
                string finalFull = PersistentVoiceClient.JoinContinuationSegments([.. priorTexts, finalPrompt]);
                return (earlyFull, finalFull, preds.Length, true);
            }

            if (hasDeferred)
                return (pending.PartialText, finalPrompt, _unactedVoiceBuffer.Count, false);

            return (pending.PartialText, finalPrompt, 0, true);
        }
    }

    private void RecordSemanticVerifyTelemetry(
        PendingSpeculativeTurn pending,
        string eligibility,
        string verdict,
        string reason,
        double? probability,
        double latencyMs,
        int priorCount,
        int earlyChars,
        int finalChars)
    {
        // Strictly whitelisted privacy-safe metadata ONLY (zero transcript text, app names, or raw payloads).
        _telemetry.RecordEvent("voice.speculative_semantic_verify", Snapshot.TurnId, new Dictionary<string, object?>
        {
            ["backend"] = "local",
            ["trigger_source"] = pending.Attempt.TriggerSource,
            ["eligibility"] = eligibility,
            ["verdict"] = verdict,
            ["reason"] = reason,
            ["probability"] = probability,
            ["latency_ms"] = latencyMs,
            ["prior_count"] = priorCount,
            ["early_chars"] = earlyChars,
            ["final_chars"] = finalChars
        });
    }

    private async Task<AgentTurnReport?> HandleFinalTranscriptWithPendingSpeculativeAsync(
        string finalPrompt,
        CancellationToken ct,
        string? voiceUtteranceId = null,
        Func<bool>? entryStillValid = null,
        long? expectedRouteEpoch = null,
        bool decisionFinalVerified = false,
        PendingSpeculativeTurn? capturedPending = null,
        long? capturedPublishSequence = null)
    {
        if (entryStillValid is not null && !entryStillValid())
            return null;

        PendingSpeculativeTurn? pending;
        SpeculativeLaunchStatus initialStatus;
        string? initialFailureReason;
        long observedPublishSequence;
        lock (_speculativeGate)
        {
            pending = _pendingSpeculativeTurn;
            observedPublishSequence = _speculativePublishSequence;
            initialStatus = pending?.LaunchStatus ?? SpeculativeLaunchStatus.Skipped;
            initialFailureReason = pending?.FailureReason;
        }

        if (pending is null)
        {
            if (capturedPublishSequence is { } capSeq && observedPublishSequence != capSeq)
                return null;
            return await SubmitTurnCoreAsync(
                finalPrompt,
                fromVoice: true,
                ct,
                promotedSpeculative: null,
                forceFreshCapture: false,
                voiceUtteranceId: voiceUtteranceId,
                entryStillValid: entryStillValid,
                expectedEpochForFallback: expectedRouteEpoch,
                expectedSpeculativePublishSequence: capturedPublishSequence).ConfigureAwait(false);
        }

        if (capturedPending is not null && !ReferenceEquals(pending, capturedPending))
            return null;

        // PR #129 R6 P1 #3: Verify pending belongs to THIS Final's original route epoch and utterance identity BEFORE
        // touching or borrowing pending.TurnEpoch so a stale Final can NEVER discard or borrow a newer session's pending!
        if ((expectedRouteEpoch is { } reqRouteEpoch && pending.TurnEpoch != reqRouteEpoch) ||
            (!string.IsNullOrWhiteSpace(voiceUtteranceId) &&
             !string.IsNullOrWhiteSpace(pending.UtteranceId) &&
             !string.Equals(voiceUtteranceId, pending.UtteranceId, StringComparison.Ordinal)))
        {
            return null;
        }

        string? effectiveUid = pending.UtteranceId ?? voiceUtteranceId;

        bool muted;
        lock (_voiceStateGate)
            muted = _voiceMuted;

        if (muted)
        {
            DiscardPendingSpeculative(reason: "cancelled", utteranceId: effectiveUid, onlyIfSameInstance: pending);
            return null;
        }

        if (TurnEpoch != pending.TurnEpoch)
        {
            // PR #129 R3/R6 P1 #3: An intervening turn/stop already advanced TurnEpoch — discard ONLY this pending cleanly!
            DiscardPendingSpeculative(reason: "cancelled", utteranceId: effectiveUid, onlyIfSameInstance: pending);
            return null;
        }

        // P1 #7: Only AFTER verifying pending belongs to THIS Final's epoch & utterance identity, atomically claim
        // and discard strictly `onlyIfSameInstance: pending` when retained 4-state receipts wait; if a newer
        // same-epoch pending already replaced `pending`, return null without clobbering the newer utterance!
        if (_lateReceiptRouter.HasAnyReceipts())
        {
            if (!DiscardPendingSpeculative(reason: "retained_effect_ledger_sync", utteranceId: effectiveUid, onlyIfSameInstance: pending))
                return null;
            return await SubmitTurnCoreAsync(
                finalPrompt,
                fromVoice: true,
                ct,
                promotedSpeculative: null,
                forceFreshCapture: false,
                voiceUtteranceId: effectiveUid,
                entryStillValid: entryStillValid,
                expectedEpochForFallback: expectedRouteEpoch,
                expectedSpeculativePublishSequence: pending.PublishSequence).ConfigureAwait(false);
        }

        if (pending.Decision is not null &&
            (!decisionFinalVerified || !pending.Attempt.WasDispatched || pending.Attempt.IsCancelled))
        {
            DiscardPendingSpeculative("decision_not_confirmed", onlyIfSameInstance: pending);
            ClearPrefetchedFrame();
            return await SubmitTurnCoreAsync(finalPrompt, fromVoice: true, ct, promotedSpeculative: null,
                forceFreshCapture: true, voiceUtteranceId: voiceUtteranceId, entryStillValid: entryStillValid,
                expectedEpochForFallback: pending.TurnEpoch,
                expectedSpeculativePublishSequence: pending.PublishSequence).ConfigureAwait(false);
        }

        if (initialStatus == SpeculativeLaunchStatus.Skipped)
        {
            lock (_speculativeGate)
            {
                if (ReferenceEquals(_pendingSpeculativeTurn, pending))
                    _pendingSpeculativeTurn = null;
            }
            return await SubmitTurnCoreAsync(finalPrompt, fromVoice: true, ct, promotedSpeculative: null, forceFreshCapture: false, voiceUtteranceId: voiceUtteranceId, entryStillValid: entryStillValid, expectedEpochForFallback: pending.TurnEpoch, expectedSpeculativePublishSequence: pending.PublishSequence).ConfigureAwait(false);
        }

        // PR #53 Round-2 P1 fix: verify context invariants (app/window/display/memory) BEFORE strict text
        // matching so a simultaneous text mismatch + window/display switch still invalidates stale speechOnset
        // and forces a fresh post-switch screenshot!
        if (VerifySpeculativeContextInvariants(pending) is { } contextMiss)
        {
            DiscardPendingSpeculative(reason: contextMiss, utteranceId: effectiveUid, onlyIfSameInstance: pending);
            ClearPrefetchedFrame();
            return await SubmitTurnCoreAsync(finalPrompt, fromVoice: true, ct, promotedSpeculative: null, forceFreshCapture: true, voiceUtteranceId: voiceUtteranceId, entryStillValid: entryStillValid, expectedEpochForFallback: pending.TurnEpoch, expectedSpeculativePublishSequence: pending.PublishSequence).ConfigureAwait(false);
        }

        // Freeze Final arrival timestamp BEFORE any optional local Gemma semantic verification so head_start_ms
        // never double-counts semantic verification latency (Codex R1 P2 #7).
        double finalArrivedAtMonotonic = _monotonicNowProvider();
        CancellationTokenSource? preRegisteredPromoCts = null;
        ulong? preRegisteredPromoId = null;
        uint? semanticRescueInputTick = null;
        long? semanticRescueAccessRev = null;

        if (!PartialASRShadowEvaluator.MatchesForSpeculativePromotion(pending.PartialText, finalPrompt))
        {
            PartialASRStrictDiffKind mismatchKind = pending.Decision is not null
                ? PartialASRShadowEvaluator.ClassifyEarlyPlannerMismatch(pending.PartialText, finalPrompt)
                : PartialASRShadowEvaluator.ClassifySpeculativeMismatch(pending.PartialText, finalPrompt);

            // macOS PR #169/#172 Windows-native alignment (v1.72.0):
            // Strictly post-Final, Equivalent-only local Gemma semantic rescue when explicitly enabled
            // (SKYDIVE_DECISION_BACKEND=local + SKYDIVE_CLOUD_DECISION_MODE=active).
            // Require already-dispatched Active handle + verified non-repaired Final identity (Codex R1 P1 #2/#5)
            // so Launching->Skipped and anonymous/repaired transcripts never enter the async verify path.
            if (initialStatus == SpeculativeLaunchStatus.Active &&
                decisionFinalVerified &&
                pending.Attempt.WasDispatched &&
                !pending.Attempt.IsCancelled &&
                _cloudDecision is { SupportsSemanticHandoffVerification: true } semanticSidecar)
            {
                (string earlyText, string finalText, int priorCount, bool prefixValid) = BuildSemanticVerificationPair(pending, finalPrompt);
                SpeculativeSemanticRescueDecision gateDecision = prefixValid
                    ? SpeculativeSemanticRescueGate.EvaluateChain(pending.PartialText, finalPrompt, earlyText, finalText)
                    : new SpeculativeSemanticRescueDecision(null, "prefix_mismatch");

                if (!gateDecision.IsEligible)
                {
                    RecordSemanticVerifyTelemetry(
                        pending,
                        eligibility: gateDecision.Reason,
                        verdict: "skipped",
                        reason: gateDecision.Reason,
                        probability: null,
                        latencyMs: 0.0,
                        priorCount: priorCount,
                        earlyChars: earlyText.Length,
                        finalChars: finalText.Length);
                    DiscardPendingSpeculative(reason: "text_mismatch", utteranceId: effectiveUid, onlyIfSameInstance: pending,
                        mismatchKind: mismatchKind);
                    return await SubmitTurnCoreAsync(finalPrompt, fromVoice: true, ct, promotedSpeculative: null, forceFreshCapture: false, voiceUtteranceId: voiceUtteranceId, entryStillValid: entryStillValid, expectedEpochForFallback: pending.TurnEpoch, expectedSpeculativePublishSequence: pending.PublishSequence).ConfigureAwait(false);
                }

                uint preVerifyInputTick = _desktop.GetLastInputTick();
                long preVerifyAccessRev = Volatile.Read(ref _decisionAccessRevision);
                using var verifyCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                ulong verifyGen = 0;
                PendingSemanticVerifyState? verifyState = null;
                lock (_voiceStateGate)
                {
                    lock (_turnControlGate)
                    {
                        lock (_speculativeGate)
                        {
                            bool canRegister = !_disposed &&
                                               _voiceSessionActive &&
                                               !_voiceMuted &&
                                               (entryStillValid is null || entryStillValid()) &&
                                               TurnEpoch == pending.TurnEpoch &&
                                               _activeTurn is null &&
                                               !_isPromotingSpeculative &&
                                               _pendingSemanticVerify is null &&
                                               ReferenceEquals(_pendingSpeculativeTurn, pending) &&
                                               pending.LaunchStatus == SpeculativeLaunchStatus.Active;
                            if (canRegister)
                            {
                                unchecked { _speculativeSemanticVerifyGeneration++; }
                                verifyGen = _speculativeSemanticVerifyGeneration;
                                verifyState = new PendingSemanticVerifyState(
                                    verifyGen, pending, finalPrompt, effectiveUid, verifyCts);
                                _pendingSemanticVerify = verifyState;
                            }
                        }
                    }
                }

                if (verifyState is null)
                    return null;

                double verifyStartSec = _monotonicNowProvider();
                LocalHandoffVerdict semanticVerdict;
                try
                {
                    semanticVerdict = await semanticSidecar
                        .VerifyEarlyHandoffCompatibilityAsync(earlyText, finalText, verifyCts.Token)
                        .ConfigureAwait(false);
                }
                catch
                {
                    lock (_speculativeGate)
                    {
                        if (ReferenceEquals(_pendingSemanticVerify, verifyState))
                            _pendingSemanticVerify = null;
                    }
                    throw;
                }
                double verifyElapsedMs = Math.Max(0.0, (_monotonicNowProvider() - verifyStartSec) * 1000.0);

                // Off-lock desktop / focus / input probes performed BEFORE atomically transferring _pendingSemanticVerify
                // ownership so an intervening OnVoiceSpeechStarted still sees _pendingSemanticVerify and preserves A!
                string? postContextMiss = VerifySpeculativeContextInvariants(pending);
                bool inputOrPermissionDrifted =
                    _desktop.GetLastInputTick() != preVerifyInputTick ||
                    _desktop.HeldInputs.Count != 0 ||
                    !ScreenAccessEnabled ||
                    !DesktopControlEnabled ||
                    preVerifyAccessRev != Volatile.Read(ref _decisionAccessRevision) ||
                    (pending.Decision is not null && (!decisionFinalVerified || !pending.Attempt.WasDispatched || pending.Attempt.IsCancelled));

                // Atomic handoff inside canonical _voiceStateGate -> _turnControlGate -> _speculativeGate:
                // either transfer directly into _isPromotingSpeculative (Compatible) OR claim a unique
                // fallback ownedPromotionTaskId (Incompatible/Abstain/Drifted/AnnotationsCleared) OR exit on lost ownership!
                bool stillOwnsFinal;
                bool handoffPromote = false;
                bool handoffFallback = false;
                bool fallbackForceFreshCapture = false;
                string? fallbackDiscardReason = null;
                PartialASRStrictDiffKind? fallbackMismatchKind = null;
                PendingSpeculativeTurn? detachedForFallback = null;
                SpeculativeLaunchStatus detachedStatus = SpeculativeLaunchStatus.Skipped;
                Guid? detachedHandleId = null;
                CancellationTokenSource? fallbackCts = null;
                ulong fallbackPromoId = 0;
                CancellationTokenSource? previousPromoCtsToCancelFromVerify = null;

                lock (_voiceStateGate)
                {
                    lock (_turnControlGate)
                    {
                        lock (_speculativeGate)
                        {
                            bool ownsVerify = ReferenceEquals(_pendingSemanticVerify, verifyState) &&
                                              _speculativeSemanticVerifyGeneration == verifyGen;
                            if (ownsVerify)
                                _pendingSemanticVerify = null;

                            stillOwnsFinal = ownsVerify &&
                                             !_disposed &&
                                             _voiceSessionActive &&
                                             !_voiceMuted &&
                                             !ct.IsCancellationRequested &&
                                             (entryStillValid is null || entryStillValid()) &&
                                             TurnEpoch == pending.TurnEpoch &&
                                             _activeTurn is null &&
                                             !_isPromotingSpeculative &&
                                             !_voiceUtteranceActive &&
                                             !_awaitingVoiceUtteranceFinal;

                            if (stillOwnsFinal)
                            {
                                bool hasDeferred = HasLiveDeferredFragmentsLocked(_voiceClock());
                                bool postPrefixValid = pending.Decision is { } earlyPlan
                                    ? DecisionPrefixMatchesLocked(earlyPlan.Proposal, hasDeferred)
                                    : !hasDeferred;
                                bool pendingIntact = ReferenceEquals(_pendingSpeculativeTurn, pending) &&
                                                     pending.LaunchStatus == SpeculativeLaunchStatus.Active;
                                bool canPromote = !verifyState.InvalidatedSpeculativeOnly &&
                                                  !verifyCts.IsCancellationRequested &&
                                                  semanticVerdict.Kind == LocalHandoffVerdictKind.Compatible &&
                                                  pendingIntact &&
                                                  postPrefixValid &&
                                                  postContextMiss is null &&
                                                  !inputOrPermissionDrifted;

                                if (canPromote)
                                {
                                    preRegisteredPromoCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                                    unchecked { _speculativePromotionTaskId++; }
                                    preRegisteredPromoId = _speculativePromotionTaskId;
                                    previousPromoCtsToCancelFromVerify = _speculativePromotionCts;
                                    _speculativePromotionCts = preRegisteredPromoCts;
                                    _isPromotingSpeculative = true;
                                    semanticRescueInputTick = preVerifyInputTick;
                                    semanticRescueAccessRev = preVerifyAccessRev;
                                    handoffPromote = true;
                                }
                                else
                                {
                                    fallbackCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                                    unchecked { _speculativePromotionTaskId++; }
                                    fallbackPromoId = _speculativePromotionTaskId;
                                    previousPromoCtsToCancelFromVerify = _speculativePromotionCts;
                                    _speculativePromotionCts = fallbackCts;
                                    _isPromotingSpeculative = true;
                                    handoffFallback = true;

                                    if (ReferenceEquals(_pendingSpeculativeTurn, pending))
                                    {
                                        detachedForFallback = pending;
                                        detachedStatus = pending.LaunchStatus;
                                        detachedHandleId = pending.HandleId;
                                        _pendingSpeculativeTurn = null;
                                    }

                                    if (verifyState.InvalidatedSpeculativeOnly || !postPrefixValid || postContextMiss is not null || inputOrPermissionDrifted || !pendingIntact)
                                    {
                                        fallbackForceFreshCapture = true;
                                        fallbackDiscardReason = verifyState.InvalidatedSpeculativeOnly
                                            ? "annotations_cleared"
                                            : !pendingIntact
                                                ? (pending.FailureReason ?? "speculative_failed")
                                                : !postPrefixValid
                                                    ? "decision_context_changed"
                                                    : postContextMiss ?? "context_changed";
                                    }
                                    else
                                    {
                                        fallbackForceFreshCapture = false;
                                        fallbackDiscardReason = "text_mismatch";
                                        fallbackMismatchKind = mismatchKind;
                                    }
                                }
                            }
                        }
                    }
                }
                TryCancel(previousPromoCtsToCancelFromVerify);

                RecordSemanticVerifyTelemetry(
                    pending,
                    eligibility: gateDecision.Reason,
                    verdict: semanticVerdict.Kind switch
                    {
                        LocalHandoffVerdictKind.Compatible => "compatible",
                        LocalHandoffVerdictKind.Incompatible => "incompatible",
                        _ => "abstain"
                    },
                    reason: stillOwnsFinal
                        ? (verifyState.InvalidatedSpeculativeOnly ? "annotations_cleared" : (semanticVerdict.AbstainReason ?? "ok"))
                        : "ownership_lost",
                    probability: semanticVerdict.Kind == LocalHandoffVerdictKind.Abstain ? null : Math.Round(semanticVerdict.Probability, 4),
                    latencyMs: Math.Round(verifyElapsedMs, 1),
                    priorCount: priorCount,
                    earlyChars: earlyText.Length,
                    finalChars: finalText.Length);

                // Outcome 1: Lost ownership (new speech onset, mute, stop, lock, epoch advance, dispose) ->
                // NEVER double-submit or borrow a newer pending!
                if (!stillOwnsFinal)
                {
                    DiscardPendingSpeculative(reason: "cancelled", utteranceId: effectiveUid, onlyIfSameInstance: pending);
                    return null;
                }

                // Outcome 2: Still owns Final, falling back cleanly under atomic fallbackPromoId ownership!
                if (handoffFallback)
                {
                    try
                    {
                        if (detachedForFallback is not null)
                        {
                            bool dispatched = detachedForFallback.Attempt.CancelAndQueryDispatched();
                            TryCancel(detachedForFallback.LaunchCts);
                            if (detachedStatus == SpeculativeLaunchStatus.Active && detachedHandleId is { } detId)
                                _ = _model.DiscardSpeculativeResponseAsync(detId);
                            if (fallbackDiscardReason is not null && detachedStatus != SpeculativeLaunchStatus.Skipped)
                            {
                                RecordSpeculativeMiss(fallbackDiscardReason, effectiveUid, dispatched, detachedForFallback.TurnEpoch,
                                    fallbackMismatchKind, detachedForFallback.Attempt.TriggerSource);
                            }
                        }
                        if (fallbackForceFreshCapture)
                            ClearPrefetchedFrame();

                        bool fallbackStillEligible;
                        lock (_speculativeGate)
                            fallbackStillEligible = _isPromotingSpeculative && _speculativePromotionTaskId == fallbackPromoId && !fallbackCts!.IsCancellationRequested;
                        if (!fallbackStillEligible)
                            return null;

                        return await SubmitTurnCoreAsync(
                            finalPrompt,
                            fromVoice: true,
                            fallbackCts!.Token,
                            promotedSpeculative: null,
                            forceFreshCapture: fallbackForceFreshCapture,
                            voiceUtteranceId: voiceUtteranceId,
                            entryStillValid: entryStillValid,
                            expectedEpochForFallback: pending.TurnEpoch,
                            ownedPromotionTaskId: fallbackPromoId).ConfigureAwait(false);
                    }
                    finally
                    {
                        lock (_speculativeGate)
                        {
                            if (_speculativePromotionTaskId == fallbackPromoId)
                            {
                                _isPromotingSpeculative = false;
                                _speculativePromotionCts = null;
                            }
                        }
                        fallbackCts?.Dispose();
                    }
                }

                // Outcome 3: Compatible (>= 0.80) + all invariants verified + promotion ALREADY atomically registered!
                if (!handoffPromote)
                    return null;
            }
            else
            {
                DiscardPendingSpeculative(reason: "text_mismatch", utteranceId: effectiveUid, onlyIfSameInstance: pending,
                    mismatchKind: mismatchKind);
                return await SubmitTurnCoreAsync(finalPrompt, fromVoice: true, ct, promotedSpeculative: null, forceFreshCapture: false, voiceUtteranceId: voiceUtteranceId, entryStillValid: entryStillValid, expectedEpochForFallback: pending.TurnEpoch, expectedSpeculativePublishSequence: pending.PublishSequence).ConfigureAwait(false);
            }
        }

        if (initialStatus == SpeculativeLaunchStatus.Failed)
        {
            DiscardPendingSpeculative(reason: initialFailureReason ?? "speculative_failed", utteranceId: effectiveUid, onlyIfSameInstance: pending);
            return await SubmitTurnCoreAsync(finalPrompt, fromVoice: true, ct, promotedSpeculative: null, forceFreshCapture: false, voiceUtteranceId: voiceUtteranceId, entryStillValid: entryStillValid, expectedEpochForFallback: pending.TurnEpoch, expectedSpeculativePublishSequence: pending.PublishSequence).ConfigureAwait(false);
        }

        // PR #111 Round-2 P1 #1: Anchor verifyEpoch strictly to pending.TurnEpoch (never re-sample after foreground queries!).
        long verifyEpoch = pending.TurnEpoch;
        if (preRegisteredPromoId is null && verifyEpoch != TurnEpoch)
        {
            DiscardPendingSpeculative(reason: "cancelled", utteranceId: effectiveUid, onlyIfSameInstance: pending);
            return null;
        }
        var promotionCts = preRegisteredPromoCts ?? CancellationTokenSource.CreateLinkedTokenSource(ct);
        ulong promotionTaskId;
        Task? launchTaskToAwait;
        Guid? resolvedHandleIdForCleanup = null;
        ulong? promotedGenerationForCleanup = null;

        bool registeredPromotion;
        bool clearedBeforePromotionRegistration = false;
        CancellationTokenSource? previousPromoCtsToCancel = null;
        if (preRegisteredPromoId is { } ownedPromoId)
        {
            promotionTaskId = ownedPromoId;
            launchTaskToAwait = null;
            registeredPromotion = true;
        }
        else
        {
            // PR #129 R7 P1 #1: Acquire strictly in canonical lock order _turnControlGate -> _speculativeGate
            // (NEVER calling HasActiveTurn inside _speculativeGate, which caused lock-order inversion with OnVoiceFaulted!).
            lock (_turnControlGate)
            {
                lock (_speculativeGate)
                {
                    bool stillValidVoice = (entryStillValid is null || entryStillValid()) &&
                                           verifyEpoch == TurnEpoch &&
                                           _activeTurn is null &&
                                           !IsVoiceMutedNow;
                    if (!stillValidVoice || !ReferenceEquals(_pendingSpeculativeTurn, pending))
                    {
                        registeredPromotion = false;
                        promotionTaskId = 0;
                        launchTaskToAwait = null;
                        clearedBeforePromotionRegistration = stillValidVoice &&
                            _pendingSpeculativeTurn is null &&
                            CurrentDesktopClearRevision != pending.DesktopClearRevision;
                    }
                    else
                    {
                        unchecked { _speculativePromotionTaskId++; }
                        promotionTaskId = _speculativePromotionTaskId;
                        previousPromoCtsToCancel = _speculativePromotionCts;
                        _speculativePromotionCts = promotionCts;
                        _isPromotingSpeculative = true;
                        launchTaskToAwait = pending.LaunchStatus == SpeculativeLaunchStatus.Launching ? pending.LaunchTask : null;
                        registeredPromotion = true;
                    }
                }
            }
            TryCancel(previousPromoCtsToCancel);
        }
        if (!registeredPromotion)
        {
            promotionCts.Dispose();
            if (clearedBeforePromotionRegistration)
            {
                ClearPrefetchedFrame();
                return await SubmitTurnCoreAsync(
                    finalPrompt,
                    fromVoice: true,
                    ct,
                    promotedSpeculative: null,
                    forceFreshCapture: true,
                    voiceUtteranceId: voiceUtteranceId,
                    entryStillValid: entryStillValid,
                    expectedEpochForFallback: verifyEpoch,
                    expectedSpeculativePublishSequence: pending.PublishSequence).ConfigureAwait(false);
            }
            return null;
        }

        void ReleasePromotionState()
        {
            lock (_speculativeGate)
            {
                if (_speculativePromotionTaskId == promotionTaskId)
                {
                    _isPromotingSpeculative = false;
                    _speculativePromotionCts = null;
                }
            }
        }

        bool IsStillEligibleToSubmit() =>
            !promotionCts.IsCancellationRequested &&
            (entryStillValid is null || entryStillValid()) &&
            IsSpeculativePromotionTaskCurrent(promotionTaskId) &&
            verifyEpoch == TurnEpoch &&
            !HasActiveTurn &&
            !IsVoiceMutedNow;

        try
        {
            if (launchTaskToAwait is not null)
                await launchTaskToAwait.WaitAsync(promotionCts.Token).ConfigureAwait(false);

            if (!IsStillEligibleToSubmit())
            {
                DiscardPendingSpeculative(reason: "cancelled", utteranceId: effectiveUid, onlyIfSameInstance: pending);
                return null;
            }

            PendingSpeculativeTurn? resolved;
            SpeculativeLaunchStatus resolvedStatus;
            Guid? resolvedHandleId;
            string? resolvedFailureReason;
            lock (_speculativeGate)
            {
                resolved = ReferenceEquals(_pendingSpeculativeTurn, pending) ? pending : null;
                resolvedStatus = resolved?.LaunchStatus ?? SpeculativeLaunchStatus.Failed;
                resolvedHandleId = resolved?.HandleId;
                resolvedFailureReason = resolved?.FailureReason;
            }

            if (resolved is null)
            {
                if (!IsStillEligibleToSubmit())
                    return null;
                return await SubmitTurnCoreAsync(finalPrompt, fromVoice: true, promotionCts.Token, promotedSpeculative: null, forceFreshCapture: false, voiceUtteranceId: voiceUtteranceId, entryStillValid: entryStillValid, expectedEpochForFallback: verifyEpoch, ownedPromotionTaskId: promotionTaskId).ConfigureAwait(false);
            }

            if (resolvedStatus == SpeculativeLaunchStatus.Skipped)
            {
                lock (_speculativeGate)
                {
                    if (ReferenceEquals(_pendingSpeculativeTurn, resolved))
                        _pendingSpeculativeTurn = null;
                }
                if (!IsStillEligibleToSubmit())
                    return null;
                return await SubmitTurnCoreAsync(finalPrompt, fromVoice: true, promotionCts.Token, promotedSpeculative: null, forceFreshCapture: false, voiceUtteranceId: voiceUtteranceId, entryStillValid: entryStillValid, expectedEpochForFallback: verifyEpoch, ownedPromotionTaskId: promotionTaskId).ConfigureAwait(false);
            }

            if (VerifySpeculativeContextInvariants(resolved) is { } postAwaitContextMiss)
            {
                DiscardPendingSpeculative(reason: postAwaitContextMiss, utteranceId: effectiveUid, onlyIfSameInstance: pending);
                ClearPrefetchedFrame();
                if (!IsStillEligibleToSubmit())
                    return null;
                return await SubmitTurnCoreAsync(finalPrompt, fromVoice: true, promotionCts.Token, promotedSpeculative: null, forceFreshCapture: true, voiceUtteranceId: voiceUtteranceId, entryStillValid: entryStillValid, expectedEpochForFallback: verifyEpoch, ownedPromotionTaskId: promotionTaskId).ConfigureAwait(false);
            }

            lock (_speculativeGate)
            {
                if (ReferenceEquals(_pendingSpeculativeTurn, resolved))
                    _pendingSpeculativeTurn = null;
            }

            if (resolvedStatus != SpeculativeLaunchStatus.Active || resolvedHandleId is not { } handleId)
            {
                bool dispatched = resolved.Attempt.CancelAndQueryDispatched();
                RecordSpeculativeMiss(resolvedFailureReason ?? "speculative_failed", effectiveUid, dispatched, resolved.TurnEpoch,
                    trigger: resolved.Attempt.TriggerSource);
                if (!IsStillEligibleToSubmit())
                    return null;
                return await SubmitTurnCoreAsync(finalPrompt, fromVoice: true, promotionCts.Token, promotedSpeculative: null, forceFreshCapture: false, voiceUtteranceId: voiceUtteranceId, entryStillValid: entryStillValid, expectedEpochForFallback: verifyEpoch, ownedPromotionTaskId: promotionTaskId).ConfigureAwait(false);
            }

            resolvedHandleIdForCleanup = handleId;
            SpeculativePromotionResult promotionResult = await _model.PromoteSpeculativeResponseAsync(handleId, promotionCts.Token)
                .ConfigureAwait(false);
            promotedGenerationForCleanup = promotionResult.Snapshot?.ResponseGeneration;

            if (!IsStillEligibleToSubmit())
            {
                if (promotionResult.Promoted)
                    await _model.AbortSpeculativePromotionAsync(handleId, promotedGenerationForCleanup).ConfigureAwait(false);
                else
                    await _model.DiscardSpeculativeResponseAsync(handleId).ConfigureAwait(false);
                resolvedHandleIdForCleanup = null;
                promotedGenerationForCleanup = null;
                return null;
            }

            bool HasSemanticRescueInputOrAccessDrift() =>
                (semanticRescueInputTick is { } tick &&
                 (_desktop.GetLastInputTick() != tick || _desktop.HeldInputs.Count != 0)) ||
                (semanticRescueAccessRev is { } rev &&
                 rev != Volatile.Read(ref _decisionAccessRevision));

            if (!promotionResult.Promoted || promotionResult.Snapshot is not { } snapshot)
            {
                resolvedHandleIdForCleanup = null;
                promotedGenerationForCleanup = null;
                bool dispatched = resolved.Attempt.CancelAndQueryDispatched();
                bool contextDrifted = VerifySpeculativeContextInvariants(resolved) is not null || HasSemanticRescueInputOrAccessDrift();
                RecordSpeculativeMiss(promotionResult.FailureReason ?? "speculative_failed", effectiveUid, dispatched, resolved.TurnEpoch,
                    trigger: resolved.Attempt.TriggerSource);
                if (contextDrifted)
                    ClearPrefetchedFrame();
                if (!IsStillEligibleToSubmit())
                    return null;
                if (promotionResult.TerminalMetadata is { IsHardSafetyOrZeroUsageStop: true } hardMeta)
                {
                    return CompleteHardStoppedSpeculativeWithoutRetry(resolved, effectiveUid, finalPrompt, hardMeta, promotionTaskId, promotionCts.Token, entryStillValid);
                }
                return await SubmitTurnCoreAsync(finalPrompt, fromVoice: true, promotionCts.Token, promotedSpeculative: null, forceFreshCapture: contextDrifted, voiceUtteranceId: voiceUtteranceId, entryStillValid: entryStillValid, expectedEpochForFallback: verifyEpoch, ownedPromotionTaskId: promotionTaskId).ConfigureAwait(false);
            }

            // PR #111 + PR #179 R3 + v1.72 R1 P1 #3 + R2 P1 #2: Fail-closed post-await context & physical input re-verification
            // AFTER PromoteSpeculativeResponseAsync BEFORE confirming formal adoption; atomically abort AND read
            // terminal metadata under the SAME lock so a hard stop settling in the window can NEVER fall through to a duplicate POST!
            string? postPromoteContextMiss = VerifySpeculativeContextInvariants(resolved);
            if (postPromoteContextMiss is null && HasSemanticRescueInputOrAccessDrift())
            {
                postPromoteContextMiss = "context_changed";
            }
            if (postPromoteContextMiss is not null)
            {
                bool dispatched = resolved.Attempt.CancelAndQueryDispatched() ||
                                  snapshot.ReceivedResponseCreated ||
                                  snapshot.IsCompleted;
                ResponseTerminalMetadata? abortedMeta = await _model
                    .AbortSpeculativePromotionWithMetadataAsync(handleId, snapshot.ResponseGeneration)
                    .ConfigureAwait(false);
                ResponseTerminalMetadata? liveTermMeta = snapshot.TerminalMetadata ?? abortedMeta;
                resolvedHandleIdForCleanup = null;
                promotedGenerationForCleanup = null;
                RecordSpeculativeMiss(postPromoteContextMiss, effectiveUid, dispatched, resolved.TurnEpoch,
                    trigger: resolved.Attempt.TriggerSource);
                ClearPrefetchedFrame();

                if (!IsStillEligibleToSubmit())
                    return null;

                if (liveTermMeta is { IsHardSafetyOrZeroUsageStop: true })
                    return CompleteHardStoppedSpeculativeWithoutRetry(resolved, effectiveUid, finalPrompt, liveTermMeta, promotionTaskId, promotionCts.Token, entryStillValid);

                return await SubmitTurnCoreAsync(finalPrompt, fromVoice: true, promotionCts.Token, promotedSpeculative: null, forceFreshCapture: true, voiceUtteranceId: voiceUtteranceId, entryStillValid: entryStillValid, expectedEpochForFallback: verifyEpoch, ownedPromotionTaskId: promotionTaskId).ConfigureAwait(false);
            }

            double headStartMs = Math.Round(Math.Max(0.0, (finalArrivedAtMonotonic - resolved.LaunchedAtMonotonic) * 1000.0), 1, MidpointRounding.AwayFromZero);
            bool hitDispatched = resolved.Attempt.WasDispatched || snapshot.ReceivedResponseCreated || snapshot.IsCompleted;

            // Phase 2 confirmation executes atomically inside SubmitTurnCoreAsync's _turnControlGate critical section
            // while keeping _speculativePromotionCts & _isPromotingSpeculative alive until registration completes
            // (zero cancellation blind spot on mute/disconnect/interrupt, PR #111 Round-2 P1 #2)!
            var promotedContext = new PromotedSpeculativeContext(
                snapshot,
                resolved.Frame,
                resolved.PeekedMemoryNoticeCount,
                resolved.PeekedInterruptedActionSummary,
                resolved.PeekedVisualSummary,
                ExpectedEpoch: verifyEpoch,
                HeadStartMs: headStartMs,
                RequestDispatched: hitDispatched,
                TelemetryUtteranceId: effectiveUid,
                PromotionTaskId: promotionTaskId,
                PeekedUserClearedNotice: resolved.PeekedUserClearedNotice,
                PeekedUserClearedNoticeRevision: resolved.PeekedUserClearedNoticeRevision,
                ExpectedDesktopClearRevision: resolved.DesktopClearRevision,
                Decision: resolved.Decision,
                FrameScreenAccessRevision: resolved.FrameScreenAccessRevision,
                ReusedWarmedScreenshot: resolved.ReusedWarmedScreenshot,
                SpeculativeHeaderWithFrame: resolved.SpeculativeHeaderWithFrame,
                ExpectedDisplayTopologyRevision: resolved.DisplayTopologyRevision,
                ExpectedInputTick: semanticRescueInputTick,
                ExpectedDecisionAccessRevision: semanticRescueAccessRev);

            // Ownership transfers into SubmitTurnCoreAsync (which unconditionally aborts if rejected before adoption).
            resolvedHandleIdForCleanup = null;
            promotedGenerationForCleanup = null;
            return await SubmitTurnCoreAsync(finalPrompt, fromVoice: true, promotionCts.Token, promotedSpeculative: promotedContext, forceFreshCapture: false, voiceUtteranceId: voiceUtteranceId, entryStillValid: entryStillValid)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (promotionCts.IsCancellationRequested)
        {
            DiscardPendingSpeculative(reason: "cancelled", utteranceId: effectiveUid, onlyIfSameInstance: pending);
            if (resolvedHandleIdForCleanup is { } leakedId)
                _ = _model.AbortSpeculativePromotionAsync(leakedId, promotedGenerationForCleanup);
            return null;
        }
        finally
        {
            ReleasePromotionState();
            promotionCts.Dispose();
        }
    }

    private AgentTurnReport? CompleteHardStoppedSpeculativeWithoutRetry(
        PendingSpeculativeTurn resolved,
        string? effectiveUid,
        string finalPrompt,
        ResponseTerminalMetadata hardMeta,
        ulong promotionTaskId,
        CancellationToken callerCt = default,
        Func<bool>? entryStillValid = null)
    {
        bool preserveNewerActiveVoice = false;
        bool voiceSessionLive;
        bool voiceMutedLive;
        long capturedVoiceGen = 0;
        ulong capturedWatchdogGen = 0;
        CancellationTokenSource? watchdogToCancel = null;
        lock (_voiceStateGate)
        {
            voiceSessionLive = _voiceSessionActive;
            voiceMutedLive = _voiceMuted;

            string? liveUid = _activeVoiceTelemetryUtteranceId ?? _activeUtteranceId;
            bool hasActiveIdleSpeech = _voiceSessionActive && (_voiceUtteranceActive || _awaitingVoiceUtteranceFinal);
            // Grok R1 P1 #2: An empty effectiveUid MUST NEVER clobber a newer active utterance; only an exact UID match clears it!
            bool matchesThisUtterance = !string.IsNullOrEmpty(effectiveUid) &&
                                        !string.IsNullOrEmpty(liveUid) &&
                                        string.Equals(liveUid, effectiveUid, StringComparison.Ordinal);

            lock (_turnControlGate)
            {
                long currentEpoch = TurnEpoch;
                lock (_speculativeGate)
                {
                    bool ownsPromotionNow = _isPromotingSpeculative &&
                                            _speculativePromotionTaskId == promotionTaskId &&
                                            _speculativePromotionCts is not { IsCancellationRequested: true } &&
                                            !callerCt.IsCancellationRequested &&
                                            !IsVoiceMutedNow &&
                                            (entryStillValid is null || entryStillValid()) &&
                                            currentEpoch == resolved.TurnEpoch &&
                                            _activeTurn is null;
                    // Codex R3 P2 #2 + R4 P2: If promotion ownership, cancellation, mute, or voice generation was lost,
                    // bail out cleanly without touching voice buffers, feedback, decision state, or HUD!
                    if (!ownsPromotionNow)
                        return null;

                    // Ban further Early-Planner re-dispatch on this chain & clear promotion atomically in ONE lock!
                    _cloudDecision?.Reset();
                    _decisionOnset = null;
                    _isPromotingSpeculative = false;
                    _speculativePromotionCts = null;

                    if (matchesThisUtterance || !hasActiveIdleSpeech)
                    {
                        _voiceUtteranceActive = false;
                        _awaitingVoiceUtteranceFinal = false;
                        _activeUtteranceId = null;
                        _activeVoiceTelemetryUtteranceId = null;
                        _transcriptBuffer = string.Empty;
                        watchdogToCancel = DetachSpeechStoppedWatchdogLocked();
                    }
                    else
                    {
                        preserveNewerActiveVoice = true;
                    }

                    // Codex R1 P1 #5: Rebind any newer unresolved PTT/busy speech onsets bound to this promotionTaskId
                    // to the current idle TurnEpoch so clearing promotion state never orphans newer utterance B!
                    foreach (var (uid, entry) in _pendingBargeIns)
                    {
                        if (!string.IsNullOrEmpty(effectiveUid) && string.Equals(uid, effectiveUid, StringComparison.Ordinal))
                            continue;
                        if (_voiceUtteranceLedger.Contains(uid, VoiceUtteranceFlags.Resolved))
                            continue;
                        if (entry.PromotionTaskId == promotionTaskId)
                        {
                            entry.PromotionTaskId = null;
                            entry.TurnEpoch = currentEpoch;
                            if (_voiceUtteranceLedger.Onset(uid) is { } onset && onset.PromotionId == promotionTaskId)
                            {
                                onset.PromotionId = null;
                                onset.Epoch = currentEpoch;
                            }
                            if (_voiceSessionActive)
                                preserveNewerActiveVoice = true;
                        }
                        else if (_voiceSessionActive)
                        {
                            preserveNewerActiveVoice = true;
                        }
                    }
                }

                if (!preserveNewerActiveVoice)
                {
                    _unactedVoiceBuffer.Clear();
                    _hasDeferredPreemptedVoiceFragments = false;
                }
                else
                {
                    // Codex R3 P1 #4: When preserving newer utterance B, still remove all deferred fragments
                    // already consumed by this hard-stopped P+A speculation so P can NEVER prepend onto B!
                    var consumedIds = new HashSet<string>(StringComparer.Ordinal);
                    if (!string.IsNullOrEmpty(effectiveUid))
                        consumedIds.Add(effectiveUid);
                    if (resolved.Decision?.Proposal.Predecessors is { Length: > 0 } preds)
                    {
                        foreach (var (predUid, _) in preds)
                        {
                            if (!string.IsNullOrEmpty(predUid))
                                consumedIds.Add(predUid);
                        }
                    }
                    if (consumedIds.Count > 0)
                    {
                        _unactedVoiceBuffer.RemoveUtteranceIds(consumedIds);
                        _hasDeferredPreemptedVoiceFragments = !_unactedVoiceBuffer.IsEmpty;
                    }
                }
            }

            capturedVoiceGen = _voiceSessionGeneration;
            capturedWatchdogGen = _speechStoppedWatchdogGeneration;
        }
        TryCancel(watchdogToCancel);
        ClearPrefetchedFrame();
        if (!preserveNewerActiveVoice)
            _transcriptFeedback.Clear();

        int turnId = Interlocked.Increment(ref _turnCounter);
        string notice = ResponseSafetyHelper.LocalizedNonCompletedNotice(hardMeta.Outcome);
        string stopReason = hardMeta.TelemetryStatus;

        _telemetry.RecordEvent("turn.done", turnId, new Dictionary<string, object?>
        {
            ["completed"] = false,
            ["interrupted"] = false,
            ["budget_exhausted"] = false,
            ["steps"] = 1,
            ["tool_calls"] = 0,
            ["final_say"] = notice,
            ["stop_reason"] = stopReason,
            ["speculative_hard_stop"] = true,
            ["early_planner"] = resolved.Decision is not null
        });

        // Codex R3 P2 #3: Verify TurnEpoch, voice session generation, AND watchdog generation inside _snapshotGate
        // so a brand-new same-epoch speech onset arriving after releasing promotion is NEVER overwritten to Idle!
        bool keepListening = preserveNewerActiveVoice && voiceSessionLive;
        bool updatedHud = false;
        UpdateSnapshotIf(
            () => TurnEpoch == resolved.TurnEpoch &&
                  Volatile.Read(ref _voiceSessionGeneration) == capturedVoiceGen &&
                  Volatile.Read(ref _speechStoppedWatchdogGeneration) == capturedWatchdogGen,
            s =>
            {
                updatedHud = true;
                return s with
                {
                    State = keepListening ? AgentSessionState.Listening : AgentSessionState.Idle,
                    StatusText = keepListening ? (voiceMutedLive ? "已静音" : "正在聆听…") : "Ready",
                    LiveSayText = notice,
                    StepCount = 1,
                    VoiceActive = keepListening,
                    HeldInputs = _desktop.HeldInputs.ToArray()
                };
            });
        if (updatedHud)
            SayUpdated?.Invoke(notice);

        return new AgentTurnReport(
            TurnId: turnId,
            Completed: false,
            Interrupted: false,
            BudgetExhausted: false,
            FinalSay: notice,
            StepsExecuted: 1,
            ToolCallsExecuted: 0,
            StopReason: stopReason,
            EffectiveUserInput: finalPrompt,
            EffectiveUtteranceId: effectiveUid);
    }
}
