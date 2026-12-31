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
        OnsetBound = 1 << 5,
        Cancelled = 1 << 6,
        Superseded = 1 << 7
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

        /// <summary>
        /// P0 #5: When an unconfirmed PTT active partial starts a new turn (advancing TurnEpoch from
        /// <paramref name="fromEpoch"/> to <paramref name="toEpoch"/>), atomically migrate that exact UID's
        /// held onset to <paramref name="toEpoch"/> so its authoritative Final / empty Final / brake remain owned!
        /// </summary>
        public void MigrateHeldOnsetEpoch(string? id, long fromEpoch, long toEpoch)
        {
            if (string.IsNullOrEmpty(id))
                return;
            foreach (string uid in _order)
            {
                if (!_entries.TryGetValue(uid, out var entry) || entry.Onset is not { } onset)
                    continue;
                if ((entry.Flags & VoiceUtteranceFlags.Resolved) != 0)
                    continue;
                if (string.Equals(uid, id, StringComparison.Ordinal))
                {
                    if (onset.Held && onset.Epoch == fromEpoch)
                        _entries[uid] = (entry.Flags, new PushToTalkOnset(true, toEpoch, null));
                }
                else if (onset.Epoch <= fromEpoch)
                {
                    _entries[uid] = (entry.Flags | VoiceUtteranceFlags.Resolved, null);
                }
            }
        }
    }

    private readonly object _voiceStateGate = new();
    private readonly object _speculativeGate = new();

    private bool _voiceSessionActive;
    private long _voiceSessionGeneration = 1;
    private bool _voiceMuted;

    private void AdvanceVoiceGeneration()
    {
        Interlocked.Increment(ref _voiceSessionGeneration);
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

    private readonly VoiceUtteranceLedger _voiceUtteranceLedger = new();

    internal bool IsSpeechStoppedWatchdogArmedForTesting { get { lock (_voiceStateGate) return _speechStoppedWatchdogCts is not null; } }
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

    private void EmitTurnTtfAcknowledgeIfNeeded(int turnId, string source, bool isPartialDispatch = false)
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
                ["source"] = source,
                ["input_stage"] = isPartialDispatch ? "partial" : "final"
            };
            // #162: Only attach ms_since_speech_stop on Final-stage voice turns; unconfirmed partial-started turns
            // must never borrow a previous utterance's _lastSpeechStoppedAtMonotonic!
            if (string.Equals(source, "voice", StringComparison.Ordinal) &&
                !isPartialDispatch &&
                _lastSpeechStoppedAtMonotonic is { } stoppedAt)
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
        IReadOnlyList<string> prevUids = _voiceCoordinator.RetireAllWorkAndReset(clearCompletedAnchor: true, clearAmbient: false);
        MarkUtterancesResolved(prevUids);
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
        if (_cloudDecision is { IsActive: true } activeDecision)
            _ = activeDecision.WarmUpRouterAsync();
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
            // P0 #1: Revoke/interrupt any still-unconfirmed partial turn BEFORE clearing coordinator state
            // (confirmed active turns continue unaffected!).
            CancelUnconfirmedActiveTurnOnVoiceEnd("voice_muted_unconfirmed");
            ResetVoiceAdmissionState(resetSessionClusters: false);
            ClearAllPartialBrakes(markResolved: true);
            ReleaseVoiceHolds(discard: true);
            CancelSpeechStoppedWatchdog();
            IReadOnlyList<string> mutedUids = _voiceCoordinator.RetireAllWorkAndReset(clearCompletedAnchor: false, clearAmbient: false);
            MarkUtterancesResolved(mutedUids);
            ClearPrefetchedFrame();
            if (!hadActive)
                ClearPendingVoiceTranscriptionHud(cancelAwaitingFinal: true);
        }
    }

    public void OnVoiceDisconnected(string reason)
    {
        _ = reason;
        InvalidateVoiceSessionGeneration(markSessionInactive: true);
        // P0 #1: Revoke/interrupt any still-unconfirmed partial turn BEFORE clearing coordinator state.
        CancelUnconfirmedActiveTurnOnVoiceEnd("voice_disconnected_unconfirmed");
        ResetVoiceAdmissionState(resetSessionClusters: true);
        ClearAllPartialBrakes(markResolved: true);
        ReleaseVoiceHolds(discard: true);
        CancelSpeechStoppedWatchdog();
        IReadOnlyList<string> discUids = _voiceCoordinator.RetireAllWorkAndReset(clearCompletedAnchor: true, clearAmbient: false);
        MarkUtterancesResolved(discUids);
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
        if (normalizedItemId is not null)
            _voiceCoordinator.RetireUtterance(normalizedItemId);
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

    private bool OwnsOnsetLocked(PushToTalkOnset onset) =>
        TurnEpoch == onset.Epoch;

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
                      _activeTurn is not null) : null;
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
        long? onsetRevision = null;
        string? assignedTelemetryUid = null;
        bool shouldHoldCommit = false;
        long onsetVoiceGen = 0;
        long? onsetBusyTurnEpoch = null;

        string? incomingCleanUid = string.IsNullOrWhiteSpace(utteranceId) ? null : utteranceId.Trim();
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
                    if (!_voiceUtteranceLedger.Insert(incomingCleanUid, VoiceUtteranceFlags.OnsetBound,
                            new PushToTalkOnset(pushToTalkHeld, TurnEpoch, null)))
                        return null;
                    if (_activeTurn is not null)
                        pttBusyEpoch = TurnEpoch;
                }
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
            _hasAnonymousPartialBrake = false;
            watchdogToCancel = DetachSpeechStoppedWatchdogLocked();
            assignedTelemetryUid = incomingCleanUid ?? _telemetry.AllocateUtteranceId();
            bool turnBusy;
            lock (_turnControlGate)
            {
                turnBusy = _activeTurn is not null;
                if (turnBusy)
                    onsetBusyTurnEpoch = TurnEpoch;
            }
            shouldHoldCommit = turnBusy;
            if (turnBusy && !_options.PushToTalkEnabled && !string.IsNullOrEmpty(assignedTelemetryUid) && onsetBusyTurnEpoch is { } busyOnsetEpoch)
            {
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
                BindReviewVoiceOnset(incomingCleanUid);
            }
            if (!turnBusy)
            {
                onsetRevision = _captureCoordinator.InvalidatePrewarmedFrames(preserveVisualWarmup: true);
                lock (_turnControlGate)
                    HasLiveDeferredFragmentsLocked(_voiceClock());
                bool preemptedAwaitingFinal = _awaitingVoiceUtteranceFinal;
                bool preemptedPriorUtterance = preemptedAwaitingFinal || _voiceUtteranceActive;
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
            onsetGeneration = _speechStoppedWatchdogGeneration;
            if (expectedWatchdogGeneration is { } expectedGen && onsetGeneration != expectedGen)
                return null;
            lock (_turnControlGate)
            {
                if (_activeTurn is not null || !HasLiveDeferredFragmentsLocked(_voiceClock()))
                    return null;
                claimedEpoch = TurnEpoch;
            }
        }

        bool VoiceStillCurrent() =>
            Volatile.Read(ref _voiceSessionGeneration) == capturedVoiceGen &&
            Volatile.Read(ref _speechStoppedWatchdogGeneration) == onsetGeneration &&
            (entryStillValid is null || entryStillValid());
        var report = await SubmitTurnCoreAsync(
            string.Empty,
            fromVoice: true,
            ct,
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

        string trimmed = (text ?? string.Empty).Trim();
        if (trimmed.Length == 0)
            return;

        bool alreadyStopped = false;
        if (normalizedItemId is not null)
        {
            lock (_speculativeGate)
                alreadyStopped = _voiceUtteranceLedger.Contains(normalizedItemId, VoiceUtteranceFlags.Stopped);
        }

        bool activeAndUnmuted;
        long capturedVoiceGen;
        string? effectiveUid;
        lock (_voiceStateGate)
        {
            activeAndUnmuted = _voiceSessionActive && !_voiceMuted;
            capturedVoiceGen = _voiceSessionGeneration;
            effectiveUid = normalizedItemId ?? _activeVoiceTelemetryUtteranceId;
        }
        if (!activeAndUnmuted)
            return;

        // P1 #4: Run 0ms emergency brake / Confirm Gate cancel BEFORE post-speechStopped revision early return!
        // A late post-speechStopped partial revision such as "别发" MUST still revoke ExecutionPermit synchronously!
        PendingActionReview? visibleReview;
        long currentEpoch;
        lock (_turnControlGate)
        {
            visibleReview = _activeTurn?.Review is { Visible: true, Invalidated: false } rev ? rev : null;
            currentEpoch = TurnEpoch;
        }
        if (visibleReview is not null)
        {
            if (CreateVoiceRouter().Policy.AllowsBasePeak(utteranceMetrics?.PeakRms) &&
                ActionReviewVoiceMatcher.ShouldCancelOnPartial(trimmed))
            {
                LiveSpeakerHint partialSpeaker = ResolveLiveSpeakerHintForTelemetry(effectiveUid);
                var partialInput = new VoiceRouterInput(
                    VoiceRouterState.ConfirmPending,
                    _voiceCoordinator.ActivePlanGoal,
                    SpeechConfirmed: false,
                    Text: trimmed,
                    LiveSpeaker: partialSpeaker);
                var cancelVerdict = new VoiceRouterVerdict(
                    SemanticVoiceRouteDecision.Stop,
                    new Dictionary<SemanticVoiceRouteDecision, double>
                    {
                        [SemanticVoiceRouteDecision.Wait] = 0.0,
                        [SemanticVoiceRouteDecision.Ambient] = 0.0,
                        [SemanticVoiceRouteDecision.Run] = 0.0,
                        [SemanticVoiceRouteDecision.Redirect] = 0.0,
                        [SemanticVoiceRouteDecision.Stop] = 1.0
                    },
                    0.0,
                    ShortCircuitedReason: "confirm_partial_cancel");
                _telemetry.RecordEvent(
                    "voice.router_decision",
                    Snapshot.TurnId,
                    VoiceTelemetryPrivacy.BuildRouterDecisionFields(
                        partialInput, cancelVerdict, _telemetry.KeepText, effectiveUid, currentEpoch));
                lock (_turnControlGate)
                {
                    if (_activeTurn is { } turn && ReferenceEquals(turn.Review, visibleReview))
                    {
                        turn.Permit.InvalidateApprovedDispatch();
                        if (!visibleReview.Choice.TrySetResult(ActionReviewStatus.Cancelled))
                            visibleReview.Invalidated = true;
                    }
                }
                long? revoked = RevokePermitAndDetachBrakingHold(effectiveUid, expectedTurnEpoch: currentEpoch);
                if (revoked is { } validEpoch)
                    _ = InterruptInternalAsync("partial_voice_cancel", discardSpeechHolds: false, expectedTurnEpoch: validEpoch);
            }
            return;
        }

        if (HasActiveTurn)
        {
            CheckPartialBrake(trimmed, utteranceMetrics, uid: normalizedItemId, itemId: normalizedItemId);
            if (alreadyStopped)
            {
                if (!MatchPartialBrake(normalizedItemId, normalizedItemId, consume: false))
                    _ = _voiceCoordinator.UpdatePostStopPartialRevision(trimmed, normalizedItemId!);
                return;
            }
            if (!MatchPartialBrake(normalizedItemId, normalizedItemId, consume: false) &&
                CreateVoiceRouter().Policy.AllowsBasePeak(utteranceMetrics?.PeakRms) &&
                IsSemanticVoiceRouterActive)
            {
                var partialTrigger = new VoiceRouteTriggerContext(
                    TriggerUid: effectiveUid,
                    ItemId: normalizedItemId,
                    UtteranceMetrics: utteranceMetrics,
                    IsAuthoritativeFinal: false,
                    VoiceGeneration: capturedVoiceGen,
                    PreflightTurnEpoch: currentEpoch);
                _voiceCoordinator.IngestPartial(trimmed, effectiveUid, partialTrigger);
            }
            return;
        }

        // Post-speechStopped partial revision when Idle (e.g. `Alice -> speechStopped -> Bob`):
        // update TranscriptFeed and bump revision without premature dispatch so stale pre-stop `.run` is rejected!
        if (alreadyStopped && normalizedItemId is not null)
        {
            _ = _voiceCoordinator.UpdatePostStopPartialRevision(trimmed, normalizedItemId);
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

            _transcriptBuffer = text ?? string.Empty;
            NoteAdmittedPartialLocked(text, normalizedItemId, utteranceMetrics, identityVerified);
        }

        // Leaf observable ONLY — NEVER raises AgentSession.SnapshotChanged!
        _transcriptFeedback.ShowListeningPartial(text);

        // Single-track partial routing ONLY when semantic router is explicitly Active (Off/Shadow NEVER pre-dispatch!).
        if (IsSemanticVoiceRouterActive &&
            identityVerified &&
            IsAudiblePartial(utteranceMetrics) &&
            ScreenAccessEnabled &&
            DesktopControlEnabled)
        {
            var idlePartialTrigger = new VoiceRouteTriggerContext(
                TriggerUid: effectiveUid,
                ItemId: normalizedItemId,
                UtteranceMetrics: utteranceMetrics,
                IsAuthoritativeFinal: false,
                VoiceGeneration: capturedVoiceGen,
                PreflightTurnEpoch: currentEpoch);
            _voiceCoordinator.IngestPartial(trimmed, effectiveUid, idlePartialTrigger);
        }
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

        if (HasActiveTurn)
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
        long stopEpoch = 0;
        string effectivePartial = string.Empty;
        long stoppedVoiceGen = 0;
        long? stoppedBusyTurnEpoch = null;

        lock (_voiceStateGate)
        {
            if (!_voiceSessionActive || _voiceMuted)
            {
                if (normalizedItemId is null)
                    _cloudDecision?.Reset();
                else
                    _cloudDecision?.Stop(normalizedItemId, allowSalvage: false);
                return;
            }
            stoppedVoiceGen = _voiceSessionGeneration;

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
                    stoppedTelemetryUid = normalizedItemId;
                    shouldTransition = false;
                    currentPartial = string.Empty;
                    lock (_turnControlGate)
                    {
                        if (_activeTurn is not null &&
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
                        shouldTransition = _activeTurn is null;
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
                        _cloudDecision?.Stop(normalizedItemId, allowSalvage: false);
                }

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
            return;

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

        UpdateSnapshot(s => s with
        {
            State = AgentSessionState.Listening,
            StatusText = "正在聆听…",
            VoiceActive = true
        });

        _transcriptFeedback.ShowTranscribing(effectivePartial.Length > 0 ? effectivePartial : currentPartial);
        ArmSpeechStoppedWatchdog();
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

            if (!_awaitingVoiceUtteranceFinal || HasActiveTurn || _voiceUtteranceActive)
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
        {
            MarkUtteranceResolved(normUtt);
            _voiceCoordinator.RetireUtterance(normUtt);
        }
        if (normItem is not null && !string.Equals(normItem, normUtt, StringComparison.Ordinal))
            _voiceCoordinator.RetireUtterance(normItem);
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
                MatchesForegroundUtteranceLocked(normUtt, normItem))
            {
                matchedForeground = true;
                watchdogToCancel = DetachSpeechStoppedWatchdogLocked();
                capturedGen = _speechStoppedWatchdogGeneration;
                _awaitingVoiceUtteranceFinal = false;
                _voiceUtteranceActive = false;
                _activeUtteranceId = null;
                _activeVoiceTelemetryUtteranceId = null;
                _transcriptBuffer = string.Empty;
                activeVoice = _voiceSessionActive;
                muted = _voiceMuted;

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
            if (_voiceSessionGeneration != capturedVoiceGen || _voiceMuted || !_voiceSessionActive)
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

                // Compound urgent brake from a suppressed non-owner (e.g. "别发，改给玉林"):
                // predecessor retirement already happened atomically above; now brake active turn or reset HUD
                // strictly when this utterance still owns postDetachWatchdogGen and TurnEpoch == targetBrakeEpoch!
                if (effectiveBrakeOnly)
                {
                    if (HasActiveTurn)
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
                if (normalizedItemId is not null)
                    _voiceCoordinator.RetireUtterance(normalizedItemId);
                if (ownsForegroundWatchdog && !HasActiveTurn &&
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
            if (TurnEpoch != preflightBrakedEpoch && HasActiveTurn)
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
                if (HasActiveTurn)
                {
                    bool RevisedEntryStillValid() =>
                        EffectiveEntryStillValid() && CanRevisedBrakeFinalProceedLocked(brakedTurnEpoch);

                    bool unacted;
                    lock (_turnControlGate)
                        unacted = IsActiveTurnUnactedVoiceLocked(_activeTurn);
                    VoiceRouteDecision route = router.Route(revisedTrimmed, utteranceMetrics, unacted);
                    if (route.Kind == VoiceRouteDecisionKind.Steer)
                    {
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
                        }
                        else
                        {
                            return await SubmitTurnCoreAsync(
                                revisedTrimmed,
                                fromVoice: true,
                                ct,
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
            // Notify SingleTrackVoiceCoordinator so an unconfirmed in-flight turn owned by this UID is cancelled cleanly!
            _ = await _voiceCoordinator.IngestFinalAndAwaitRouteAsync(
                string.Empty,
                normalizedItemId,
                new VoiceRouteTriggerContext(normalizedItemId, normalizedItemId, utteranceMetrics, IsAuthoritativeFinal: true, VoiceGeneration: capturedVoiceGen, PreflightTurnEpoch: initialRouteEpoch, EntryStillValid: EffectiveEntryStillValid),
                ct: ct).ConfigureAwait(false);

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
            CancellationTokenSource? watchdogToCancel = null;
            lock (_voiceStateGate)
            {
                bool isPreemptedOlderEmpty = !HasActiveTurn &&
                                             ConsumePreemptedOlderUtteranceMatchLocked(normalizedItemId);
                if (isPreemptedOlderEmpty)
                {
                    belongsToActiveUtterance = false;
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

            if (!belongsToActiveUtterance)
                return null;

            TryCancel(watchdogToCancel);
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
        bool explicitCancel = ActiveTurnBargeInGuard.IsExplicitCancelOrStopUtterance(finalPrompt);
        bool cancelEarlier = explicitCancel;
        int discardedBuffered = 0, bufferedCount = 0;
        List<string>? retiredPredecessors = null;
        string? immutableTelemetryUid;
        CancellationTokenSource? matchedWatchdog = null;
        lock (_voiceStateGate)
        {
            if (!EffectiveEntryStillValid() || IsUtteranceResolved(normalizedItemId))
                return null;
            if (!HasActiveTurn)
            {
                if (!noiseOnly && normalizedItemId is not null && _preemptedUtteranceIds.Count != 0 &&
                    (_preemptedUtteranceIds.Contains(normalizedItemId) || MatchesForegroundUtteranceLocked(normalizedItemId, null)))
                    retiredPredecessors = [];
                isPreemptedOlderUtterance = ConsumePreemptedOlderUtteranceMatchLocked(normalizedItemId);
                snapshotUtteranceActive = _voiceUtteranceActive;
                snapshotAwaitingFinal = _awaitingVoiceUtteranceFinal;
            }
            if (normalizedItemId is not null && !MarkUtteranceResolved(normalizedItemId))
                return null;
            if (isPreemptedOlderUtterance)
            {
                immutableTelemetryUid = normalizedItemId;
                lock (_turnControlGate)
                {
                    if (!EffectiveEntryStillValid() || TurnEpoch != initialRouteEpoch)
                        return null;
                    if (cancelEarlier)
                        discardedBuffered = _unactedVoiceBuffer.ClearAndCount();
                    if (!noiseOnly && !cancelEarlier)
                    {
                        immutableTelemetryUid ??= _telemetry.AllocateUtteranceId();
                        DateTimeOffset now = _voiceClock();
                        _unactedVoiceBuffer.Record(finalPrompt, now, now, immutableTelemetryUid, allowCompoundRedirect: false);
                        bufferedCount = _unactedVoiceBuffer.Count;
                    }
                    if (!noiseOnly)
                        _hasDeferredPreemptedVoiceFragments = !_unactedVoiceBuffer.IsEmpty;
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
                    if (!noiseOnly)
                        ResolvePreemptedUtterancesLocked(retiredPredecessors);
                    _awaitingVoiceUtteranceFinal = false;
                    _voiceUtteranceActive = false;
                    _activeUtteranceId = null;
                    matchedWatchdog = DetachSpeechStoppedWatchdogLocked();
                }
                _transcriptBuffer = text;
            }
        }
        TryCancel(matchedWatchdog);
        if (retiredPredecessors is not null)
            foreach (string uid in retiredPredecessors)
                ReleaseVoiceHold(uid);
        immutableTelemetryUid ??= _telemetry.AllocateUtteranceId();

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
                _telemetry.RecordEvent("voice.fragment_deferred_while_speaking", Snapshot.TurnId, new Dictionary<string, object?>
                {
                    ["buffered_count"] = bufferedCount,
                    ["utterance_id"] = immutableTelemetryUid,
                    ["voice_utterance_active"] = snapshotUtteranceActive,
                    ["awaiting_newer_final"] = snapshotAwaitingFinal
                });
            }
            return null;
        }

        if (!EffectiveEntryStillValid())
        {
            ClearPendingVoiceAdmissionForUid(normalizedItemId ?? immutableTelemetryUid);
            ResolveActiveTurnFollowUpSpeech(normalizedItemId ?? immutableTelemetryUid);
            return null;
        }

        // 3. Idle noise-final drop (punctuation-only etc.) — preserve flushing earlier admitted deferred fragments!
        if (!HasActiveTurn && noiseOnly)
        {
            if (normalizedItemId is not null)
                ReleaseVoiceHold(normalizedItemId);
            lock (_voiceStateGate)
            {
                if (string.Equals(_activeVoiceTelemetryUtteranceId, immutableTelemetryUid, StringComparison.Ordinal))
                    _activeVoiceTelemetryUtteranceId = null;
            }
            var flushedNoise = await FlushDeferredVoiceFragmentsIfNeededAsync("noise_newer_final", expectedWatchdogGeneration: null, ct, EffectiveEntryStillValid).ConfigureAwait(false);
            if (flushedNoise is not null)
                return flushedNoise;

            ClearPrefetchedFrame();
            RestoreIdleListeningHudIfInactive();
            return null;
        }

        // 4. Active-turn far-field acoustic guard (Issue #18 + bystander privacy telemetry) BEFORE feeding SingleTrackVoiceCoordinator:
        //    only runs when an active turn is running WITHOUT a visible Confirm Gate review and NOT a pure emergency brake!
        Guid? resolvedReviewOnsetId = null;
        bool hasVisibleReview = false;
        bool activeUnacted = false;
        lock (_turnControlGate)
        {
            if (_activeTurn?.Review is { Visible: true, Invalidated: false } visibleRev)
            {
                hasVisibleReview = true;
                bool bound;
                lock (_speculativeGate)
                    bound = normalizedItemId is not null && _voiceUtteranceLedger.Contains(normalizedItemId, VoiceUtteranceFlags.ReviewBound);
                if (bound && string.Equals(visibleRev.VoiceUid, normalizedItemId, StringComparison.Ordinal))
                    resolvedReviewOnsetId = visibleRev.Prompt.Id;
            }
            else if (_activeTurn is not null)
            {
                activeUnacted = IsActiveTurnUnactedVoiceLocked(_activeTurn);
            }
        }

        if (HasActiveTurn && !hasVisibleReview)
        {
            VoiceRouteDecision acousticCheck = CreateVoiceRouter().Route(finalPrompt, utteranceMetrics, activeUnacted);
            if (acousticCheck.Kind == VoiceRouteDecisionKind.Ignore)
            {
                ClearPendingVoiceAdmissionForUid(normalizedItemId ?? immutableTelemetryUid);
                ClearPrefetchedFrame();
                LiveSpeakerHint ignoredSpeaker = ResolveLiveSpeakerHintForTelemetry(normalizedItemId ?? immutableTelemetryUid);
                var ignoreFields = VoiceTelemetryPrivacy.BuildBargeInIgnoredFields(
                    finalPrompt,
                    acousticCheck.IgnoreReason ?? "ignored",
                    utteranceMetrics,
                    ignoredSpeaker,
                    _telemetry.KeepText);
                _telemetry.RecordEvent("voice.barge_in_ignored", Snapshot.TurnId, ignoreFields);
                if (TryRevokePreflightSteeringBrake(normalizedItemId ?? immutableTelemetryUid, callerClaimedAdmission: claimedAdmissionByThisCall[0]) is { } ignoredRevoked)
                    await InterruptInternalAsync("voice_brake", discardSpeechHolds: false, expectedTurnEpoch: ignoredRevoked).ConfigureAwait(false);
                ReleaseVoiceHold(normalizedItemId ?? immutableTelemetryUid);
                if (TryConsumePreflightFinalBrake(normalizedItemId ?? immutableTelemetryUid, out long ignorePreflightEpoch, requiredEpoch: preflightTurnEpoch))
                    await InterruptInternalAsync("voice_brake", discardSpeechHolds: false, expectedTurnEpoch: ignorePreflightEpoch).ConfigureAwait(false);
                return null;
            }
        }

        // 5. Unified Single-Track RouteAndDrain Pipeline (macOS PR #190):
        //    Handles Idle (.run/.wait/.ambient/.stop), Running (.run in-flight dirty continuation / .redirect steer / .stop),
        //    and ConfirmPending (strict single-UID anti-borrowing approval/cancel/redirect) via ONE single-flight orchestrator!
        var triggerCtx = new VoiceRouteTriggerContext(
            TriggerUid: immutableTelemetryUid,
            ItemId: normalizedItemId,
            UtteranceMetrics: utteranceMetrics,
            OnsetReviewId: resolvedReviewOnsetId,
            IsAuthoritativeFinal: true,
            VoiceGeneration: capturedVoiceGen,
            PreflightTurnEpoch: preflightTurnEpoch ?? initialRouteEpoch,
            EntryStillValid: EffectiveEntryStillValid);

        return await _voiceCoordinator.IngestFinalAndAwaitRouteAsync(
            finalPrompt,
            immutableTelemetryUid,
            triggerCtx,
            activeNewerUtteranceId: null,
            ct: ct).ConfigureAwait(false);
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
        // Atomically retire & mirror Cancelled flag into leaf _speculativeGate ledger so entry guards
        // invoked under _turnControlGate (e.g. EnqueueSteering) NEVER take _voiceStateGate!
        lock (_speculativeGate)
            _voiceUtteranceLedger.Insert(id, VoiceUtteranceFlags.Resolved | VoiceUtteranceFlags.Cancelled);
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
        lock (_speculativeGate)
            _voiceUtteranceLedger.Insert(id, VoiceUtteranceFlags.Superseded);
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

    private int RetireThroughDecisionBrakeLocked(string? uid, List<string>? retired)
    {
        if (uid is null || !_preemptedUtteranceOrder.Contains(uid))
            ResolvePreemptedUtterancesLocked(retired);
        else
        {
            while (_preemptedUtteranceOrder.TryDequeue(out var prior))
            {
                bool outstanding = _preemptedUtteranceIds.Remove(prior);
                if (MarkUtteranceResolved(prior) && outstanding)
                    retired?.Add(prior);
                if (prior == uid)
                    break;
            }
        }
        return _unactedVoiceBuffer.RetainNewerFragments(_preemptedUtteranceOrder);
    }
}
