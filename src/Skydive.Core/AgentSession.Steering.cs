namespace Skydive.Core;

public sealed partial class AgentSession
{
    private const int MaxPendingPartialBrakes = 8;

    private readonly record struct PendingPartialBrake(string? Uid, string? ItemId, long BrakingEpoch);

    // Unified pending active-turn barge-in registry (guarded under _turnControlGate) (macOS PR #150 / #146):
    // every active-turn speech onset/stop is tracked here for Double-Escape/interrupt/stop resolution and
    // #170 continuation-boundary speech coalescing, while HoldTimer (and ExecutionPermit.Hold / focus baseline)
    // is populated ONLY when _options.VoiceHoldEnabled == true!
    private sealed class PendingBargeInEntry(
        long voiceGeneration,
        long turnEpoch,
        ulong? promotionTaskId,
        bool recordFollowUpSpeech,
        CancellationTokenSource? holdTimer)
    {
        public long VoiceGeneration { get; set; } = voiceGeneration;
        public long TurnEpoch { get; set; } = turnEpoch;
        public ulong? PromotionTaskId { get; set; } = promotionTaskId;
        public bool RecordFollowUpSpeech { get; set; } = recordFollowUpSpeech;
        public CancellationTokenSource? HoldTimer { get; set; } = holdTimer;
        public bool HasActiveHold => HoldTimer is not null;
    }

    private readonly Dictionary<string, PendingBargeInEntry> _pendingBargeIns = new(StringComparer.Ordinal);
    private int _activeVoiceHoldCount;
    private LiveFocusIdentity? _holdFocusBaseline;
    private bool _focusDriftedDuringVoiceHold;

    // Partial-brake correlation state (guarded under _voiceStateGate).
    private readonly List<PendingPartialBrake> _pendingPartialBrakes = [];
    private bool _hasAnonymousPartialBrake;
    private long _anonymousPartialBrakeEpoch;

    internal VoiceRouter CreateVoiceRouter() =>
        new(new ActiveTurnBargeInGuard(_options.VadMinUtterancePeakRms, _options.VadActiveTurnMinPeakRms));

    internal int ActiveVoiceHoldCount { get { lock (_turnControlGate) return _activeVoiceHoldCount; } }
    internal int PendingBargeInCountForTesting { get { lock (_turnControlGate) return _pendingBargeIns.Count; } }
    internal bool FocusDriftedDuringVoiceHoldForTesting { get { lock (_turnControlGate) return _focusDriftedDuringVoiceHold; } }
    internal EffectLedger? ActiveEffectLedgerForTesting { get { lock (_turnControlGate) return _activeTurn?.EffectLedger; } }
    internal SteeringInbox? ActiveSteeringInboxForTesting { get { lock (_turnControlGate) return _activeTurn?.SteeringInbox; } }
    internal ExecutionPermit? ActiveExecutionPermitForTesting { get { lock (_turnControlGate) return _activeTurn?.Permit; } }
    internal bool IsHoldingContinuationForActiveSpeechForTesting { get { lock (_turnControlGate) return _activeTurn?.ContinuationSpeechHoldWaiter is not null; } }
    internal double? ContinuationSpeechHoldTimeoutMsForTesting { get; set; }

    private static TaskCompletionSource<bool>? DetachContinuationHoldWaiterLocked(
        TurnRunState? turn,
        bool clearFollowUpUids = false)
    {
        if (turn is null)
            return null;
        if (clearFollowUpUids)
            turn.ActiveFollowUpSpeechUids.Clear();
        var waiter = turn.ContinuationSpeechHoldWaiter;
        turn.ContinuationSpeechHoldWaiter = null;
        return waiter;
    }

    private void ResolveActiveTurnFollowUpSpeech(string? uid, long? expectedTurnEpoch = null)
    {
        string? cleanUid = string.IsNullOrWhiteSpace(uid) ? null : uid.Trim();
        TaskCompletionSource<bool>? waiterToWake = null;
        lock (_turnControlGate)
        {
            if (_activeTurn is { } turn && (expectedTurnEpoch is null || turn.Epoch == expectedTurnEpoch.Value))
            {
                if (cleanUid is not null)
                    turn.ActiveFollowUpSpeechUids.Remove(cleanUid);
                if (turn.ActiveFollowUpSpeechUids.Count == 0 && turn.ContinuationSpeechHoldWaiter is { } w)
                {
                    turn.ContinuationSpeechHoldWaiter = null;
                    waiterToWake = w;
                }
            }
        }
        waiterToWake?.TrySetResult(true);
    }

    private void WakeContinuationSpeechHoldWaiter(bool clearFollowUpUids = false)
    {
        TaskCompletionSource<bool>? waiterToWake;
        lock (_turnControlGate)
            waiterToWake = DetachContinuationHoldWaiterLocked(_activeTurn, clearFollowUpUids);
        waiterToWake?.TrySetResult(true);
    }

    /// <summary>
    /// Bounded continuation-boundary hold when the user is actively speaking a follow-up utterance right as a
    /// foreground app switch, Windows Search launch, or short opening-round prep step finishes (macOS PR #170 + #173):
    /// coalesces arriving Finals into ONE steering round with ONE fresh screenshot instead of wasting a round.
    /// </summary>
    private async Task WaitForActiveFollowUpSpeechBeforeContinuationAsync(
        TurnRunState currentTurn,
        int completedModelTurns,
        IReadOnlyList<WireCommand> executedCommands,
        int executedExternalOsActionCount,
        bool foregroundAppSwitched,
        bool abortedBatchOnError,
        bool hasErrorDiagnostics,
        long expectedScreenAccessRevision,
        CancellationToken stepCt,
        CancellationToken turnCt)
    {
        double timeoutMs = ContinuationSpeechHoldTimeoutMsForTesting ?? _options.ContinuationSpeechHoldMs;
        if (!double.IsFinite(timeoutMs) || timeoutMs <= 0.0)
            return;

        bool voiceActive;
        bool voiceMuted;
        long capturedVoiceGen;
        lock (_voiceStateGate)
        {
            voiceActive = _voiceSessionActive;
            voiceMuted = _voiceMuted;
            capturedVoiceGen = _voiceSessionGeneration;
        }
        if (!voiceActive || voiceMuted)
            return;

        if (!AdaptiveWaitController.IsEligibleForSpeechCoalesceContinuationHold(
                completedModelTurns,
                executedCommands,
                _wire,
                _desktop.HeldInputs,
                foregroundAppSwitched,
                abortedBatchOnError,
                hasErrorDiagnostics,
                executedExternalOsActionCount))
        {
            return;
        }

        string[] initialUids;
        lock (_turnControlGate)
        {
            if (!ReferenceEquals(_activeTurn, currentTurn) ||
                !IsCurrentTurn(currentTurn.Epoch, turnCt) ||
                stepCt.IsCancellationRequested ||
                currentTurn.HardRevoked ||
                currentTurn.Permit.IsRevoked ||
                !currentTurn.AcceptingSteering ||
                currentTurn.YieldRequested ||
                currentTurn.SteeringInbox.HasPending ||
                currentTurn.PhysicalYield is not null ||
                currentTurn.PhysicalInput?.Current?.Scope is PhysicalInputScope.Click or PhysicalInputScope.Keyboard ||
                Volatile.Read(ref _voiceSessionGeneration) != capturedVoiceGen ||
                !IsScreenAccessStillValid(expectedScreenAccessRevision) ||
                currentTurn.ActiveFollowUpSpeechUids.Count == 0)
            {
                return;
            }
            initialUids = currentTurn.ActiveFollowUpSpeechUids.OrderBy(static u => u, StringComparer.Ordinal).ToArray();
        }

        double holdStartedAt = _monotonicNowProvider();
        double deadline = holdStartedAt + (timeoutMs / 1000.0);
        _telemetry.RecordEvent("continuation.speech_coalesce_hold_started", currentTurn.TurnId, new Dictionary<string, object?>
        {
            ["utterance_ids"] = initialUids,
            ["timeout_ms"] = (int)Math.Round(timeoutMs),
            ["foreground_app_switched"] = foregroundAppSwitched,
            ["completed_turns"] = completedModelTurns
        });

        string outcome = "resolved_without_steering";
        while (true)
        {
            TaskCompletionSource<bool>? waiter = null;
            TaskCompletionSource<bool>? prevWaiter = null;
            double remainingSec;

            lock (_turnControlGate)
            {
                if (!ReferenceEquals(_activeTurn, currentTurn) ||
                    !IsCurrentTurn(currentTurn.Epoch, turnCt) ||
                    currentTurn.HardRevoked ||
                    currentTurn.Permit.IsRevoked ||
                    IsVoiceMutedNow ||
                    Volatile.Read(ref _voiceSessionGeneration) != capturedVoiceGen ||
                    !IsScreenAccessStillValid(expectedScreenAccessRevision))
                {
                    outcome = currentTurn.YieldRequested || currentTurn.SteeringInbox.HasPending
                        ? "coalesced_into_steering"
                        : "cancelled";
                    break;
                }
                if (currentTurn.YieldRequested || currentTurn.SteeringInbox.HasPending)
                {
                    outcome = "coalesced_into_steering";
                    break;
                }
                if (currentTurn.PhysicalYield is not null)
                {
                    outcome = "physical_yield";
                    break;
                }
                if (currentTurn.PhysicalInput?.Current?.Scope is PhysicalInputScope.Click or PhysicalInputScope.Keyboard)
                {
                    outcome = "physical_input";
                    break;
                }
                if (currentTurn.ActiveFollowUpSpeechUids.Count == 0)
                {
                    outcome = "resolved_without_steering";
                    break;
                }

                double now = _monotonicNowProvider();
                remainingSec = deadline - now;
                if (remainingSec <= 0.001)
                {
                    foreach (string timedOutUid in currentTurn.ActiveFollowUpSpeechUids)
                        currentTurn.TimedOutFollowUpSpeechUids.Add(timedOutUid);
                    currentTurn.ActiveFollowUpSpeechUids.Clear();
                    currentTurn.ContinuationSpeechHoldWaiter = null;
                    outcome = "timeout";
                    break;
                }

                waiter = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                prevWaiter = currentTurn.ContinuationSpeechHoldWaiter;
                currentTurn.ContinuationSpeechHoldWaiter = waiter;
            }

            prevWaiter?.TrySetResult(true);
            if (waiter is null)
                break;

            using var waitCts = CancellationTokenSource.CreateLinkedTokenSource(stepCt, turnCt);
            waitCts.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(remainingSec, 0.005, 60.0)));
            try
            {
                await waiter.Task.WaitAsync(waitCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Timeout, steering stepCt cancel, or turn cancel — loop re-evaluates exact outcome under lock!
            }
            finally
            {
                lock (_turnControlGate)
                {
                    if (ReferenceEquals(currentTurn.ContinuationSpeechHoldWaiter, waiter))
                        currentTurn.ContinuationSpeechHoldWaiter = null;
                }
            }
        }

        double waitedMs = Math.Max(0.0, (_monotonicNowProvider() - holdStartedAt) * 1000.0);
        _telemetry.RecordEvent("continuation.speech_coalesce_hold_ended", currentTurn.TurnId, new Dictionary<string, object?>
        {
            ["outcome"] = outcome,
            ["waited_ms"] = (int)Math.Round(waitedMs),
            ["foreground_app_switched"] = foregroundAppSwitched
        });
    }

    private LiveFocusIdentity? TryCaptureLiveFocusSnapshot(bool keyboard = false)
    {
        bool captured = keyboard ? _desktop.TryCaptureKeyboardFocus(out var live) : _desktop.TryCaptureLiveFocus(out live);
        return captured ? live : null;
    }

    private LiveFocusIdentity? TryCaptureHoldFocusBaseline() =>
        TryCaptureLiveFocusSnapshot(keyboard: true) ?? TryCaptureLiveFocusSnapshot(keyboard: false);

    private bool FocusMatches(LiveFocusIdentity baseline)
    {
        return TryCaptureLiveFocusSnapshot(baseline.KeyboardControl.HasValue) is { } current &&
               baseline.MatchesKeyboard(current);
    }

    private bool HasVoiceHoldLocked(string? uid) =>
        !string.IsNullOrEmpty(uid) &&
        _pendingBargeIns.TryGetValue(uid, out var entry) &&
        entry.HasActiveHold;

    private bool HasPendingBargeInLocked(string? uid) =>
        !string.IsNullOrEmpty(uid) && _pendingBargeIns.ContainsKey(uid);

    private bool HasPendingBargeInForCurrentTurnOrHoldLocked(string? uid) =>
        !string.IsNullOrEmpty(uid) &&
        _pendingBargeIns.TryGetValue(uid, out var entry) &&
        (entry.HasActiveHold || entry.TurnEpoch == TurnEpoch);

    private bool HasAnyVoiceHoldsLocked() => _activeVoiceHoldCount > 0;

    private bool HasVoiceHold(string? uid)
    {
        if (string.IsNullOrEmpty(uid))
            return false;
        lock (_turnControlGate)
            return HasVoiceHoldLocked(uid);
    }

    private bool HasAnyVoiceHolds()
    {
        lock (_turnControlGate)
            return _activeVoiceHoldCount > 0;
    }

    private bool RemovePendingBargeInLocked(string cleanUid, out CancellationTokenSource? timer)
    {
        if (_pendingBargeIns.Remove(cleanUid, out var entry))
        {
            timer = entry.HoldTimer;
            if (timer is not null && _activeVoiceHoldCount > 0)
                _activeVoiceHoldCount--;
            return true;
        }
        timer = null;
        return false;
    }

    private void UpsertPendingBargeInLocked(
        string cleanUid,
        long voiceGeneration,
        long turnEpoch,
        ulong? promotionTaskId,
        bool recordFollowUpSpeech,
        CancellationTokenSource? newTimer,
        out CancellationTokenSource? previousTimer)
    {
        if (_pendingBargeIns.TryGetValue(cleanUid, out var existing))
        {
            previousTimer = existing.HoldTimer;
            if (previousTimer is null && newTimer is not null)
                _activeVoiceHoldCount++;
            else if (previousTimer is not null && newTimer is null && _activeVoiceHoldCount > 0)
                _activeVoiceHoldCount--;
            existing.VoiceGeneration = voiceGeneration;
            existing.TurnEpoch = turnEpoch;
            existing.PromotionTaskId = promotionTaskId;
            existing.RecordFollowUpSpeech = existing.RecordFollowUpSpeech || recordFollowUpSpeech;
            existing.HoldTimer = newTimer;
        }
        else
        {
            previousTimer = null;
            if (newTimer is not null)
                _activeVoiceHoldCount++;
            _pendingBargeIns[cleanUid] = new PendingBargeInEntry(
                voiceGeneration, turnEpoch, promotionTaskId, recordFollowUpSpeech, newTimer);
        }
    }

    internal void HoldVoiceCommit(
        string uid,
        double timeoutSeconds,
        bool requireVoiceSessionActive = false,
        long? expectedVoiceGeneration = null,
        long? expectedTurnEpoch = null,
        bool recordFollowUpSpeech = false)
    {
        if (string.IsNullOrWhiteSpace(uid))
            return;
        string cleanUid = uid.Trim();
        double effectiveTimeout = double.IsFinite(timeoutSeconds) && timeoutSeconds > 0.0
            ? Math.Max(0.01, timeoutSeconds)
            : 35.0;

        bool enableCommitHold = _options.VoiceHoldEnabled;
        CancellationTokenSource? previousTimer = null;
        CancellationTokenSource? timerCts = enableCommitHold ? new CancellationTokenSource() : null;
        CancellationToken timerToken = timerCts?.Token ?? CancellationToken.None;

        // PR #120 + PR #150 (#146) + PR #170:
        // Linearize voice-session active + generation + turn-epoch + resolved + PTT onset + _pendingBargeIns +
        // ActiveFollowUpSpeechUids + optional ExecutionPermit.Hold() strictly under a SINGLE
        // `_voiceStateGate -> _turnControlGate -> _speculativeGate` critical section.
        // When VoiceHoldEnabled == false (default), ZERO timer/CTS/focus-baseline/Permit.Hold is created!
        bool acquired = false;
        if (requireVoiceSessionActive)
        {
            lock (_voiceStateGate)
            {
                if (_voiceSessionActive && !_voiceMuted &&
                    (expectedVoiceGeneration is null || _voiceSessionGeneration == expectedVoiceGeneration.Value))
                {
                    long voiceGen = _voiceSessionGeneration;
                    lock (_turnControlGate)
                    {
                        bool epochMatches = expectedTurnEpoch is null ||
                            (TurnEpoch == expectedTurnEpoch.Value && (_activeTurn is not null || IsPromotingSpeculative));
                        if (!_disposed && epochMatches)
                        {
                            lock (_speculativeGate)
                            {
                                if (!_voiceUtteranceLedger.Contains(cleanUid, VoiceUtteranceFlags.Resolved))
                                {
                                    ulong? currentPromoId = (_activeTurn is null && _isPromotingSpeculative)
                                        ? _speculativePromotionTaskId
                                        : null;
                                    UpsertPendingBargeInLocked(
                                        cleanUid, voiceGen, TurnEpoch, currentPromoId, recordFollowUpSpeech, timerCts,
                                        out previousTimer);
                                    if (enableCommitHold)
                                        _holdFocusBaseline ??= TryCaptureHoldFocusBaseline();
                                    if (_activeTurn is { } turn)
                                    {
                                        if (enableCommitHold)
                                            turn.Permit.Hold();
                                        if (recordFollowUpSpeech &&
                                            !turn.HardRevoked &&
                                            !turn.Permit.IsRevoked &&
                                            turn.AcceptingSteering &&
                                            !string.Equals(cleanUid, turn.InitialVoiceUtteranceId, StringComparison.Ordinal) &&
                                            !turn.TimedOutFollowUpSpeechUids.Contains(cleanUid) &&
                                            (!_options.PushToTalkEnabled ||
                                             (_voiceUtteranceLedger.Onset(cleanUid) is { Held: true } onset && OwnsOnsetLocked(onset))))
                                        {
                                            turn.ActiveFollowUpSpeechUids.Add(cleanUid);
                                        }
                                    }
                                    acquired = true;
                                }
                            }
                        }
                    }
                }
            }
        }
        else
        {
            long voiceGen = Volatile.Read(ref _voiceSessionGeneration);
            lock (_turnControlGate)
            {
                if (!_disposed)
                {
                    UpsertPendingBargeInLocked(
                        cleanUid, voiceGen, TurnEpoch, promotionTaskId: null, recordFollowUpSpeech, timerCts,
                        out previousTimer);
                    if (enableCommitHold)
                    {
                        _holdFocusBaseline ??= TryCaptureHoldFocusBaseline();
                        _activeTurn?.Permit.Hold();
                    }
                    acquired = true;
                }
            }
        }

        if (!acquired)
        {
            timerCts?.Dispose();
            return;
        }

        TryCancel(previousTimer);

        if (timerCts is null)
            return;

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(effectiveTimeout), timerToken).ConfigureAwait(false);
                if (timerToken.IsCancellationRequested || _disposed)
                    return;

                // Atomically verify ReferenceEquals(entry.HoldTimer, timerCts) INSIDE FailClosedHoldSyncAndScheduleInterrupt's
                // _turnControlGate -> _speculativeGate critical section BEFORE marking Resolved or revoking the turn!
                FailClosedHoldSyncAndScheduleInterrupt(
                    cleanUid,
                    "commit_barrier_timeout",
                    clearAllHolds: false,
                    expectedTimer: timerCts,
                    emitTimeoutTelemetry: true);
            }
            catch (OperationCanceledException)
            {
                // Expected when Final, benign discard, or newer timer supersedes this hold.
            }
            finally
            {
                lock (_turnControlGate)
                {
                    if (_pendingBargeIns.TryGetValue(cleanUid, out var cur) && ReferenceEquals(cur.HoldTimer, timerCts))
                        RemovePendingBargeInLocked(cleanUid, out _);
                }
                timerCts.Dispose();
            }
        }, CancellationToken.None);
    }

    private bool MarkUtteranceResolved(string? uid)
    {
        if (string.IsNullOrWhiteSpace(uid))
            return false;
        string clean = uid.Trim();
        lock (_speculativeGate)
            return _voiceUtteranceLedger.Insert(clean, VoiceUtteranceFlags.Resolved);
    }

    private bool IsUtteranceResolved(string? uid)
    {
        if (string.IsNullOrWhiteSpace(uid))
            return false;
        lock (_speculativeGate)
            return _voiceUtteranceLedger.Contains(uid.Trim(), VoiceUtteranceFlags.Resolved);
    }

    /// <summary>
    /// Atomically removes a pending barge-in UID that has NO active commit hold (never releasing an active
    /// <see cref="ExecutionPermit"/> hold!) and wakes any #170 continuation speech hold waiter if empty.
    /// </summary>
    private void RetirePendingBargeInWithoutHold(string? uid)
    {
        if (string.IsNullOrWhiteSpace(uid))
            return;
        string cleanUid = uid.Trim();
        TaskCompletionSource<bool>? holdWaiterToWake = null;

        lock (_turnControlGate)
        {
            if (_pendingBargeIns.TryGetValue(cleanUid, out var entry) && !entry.HasActiveHold)
                _pendingBargeIns.Remove(cleanUid);

            if (_activeTurn is { } turn)
            {
                turn.ActiveFollowUpSpeechUids.Remove(cleanUid);
                if (turn.ActiveFollowUpSpeechUids.Count == 0)
                    holdWaiterToWake = DetachContinuationHoldWaiterLocked(turn);
            }
        }

        holdWaiterToWake?.TrySetResult(true);
    }

    /// <summary>
    /// Synchronously claims the failed utterance hold(s) and revokes the owning turn's <see cref="ExecutionPermit"/>
    /// inside a SINGLE atomic <c>_turnControlGate -&gt; _speculativeGate</c> critical section so a newer turn can
    /// NEVER inherit a hold that an older async callback later silently deletes (PR #120 + PR #150).
    /// When <c>clearAllHolds == true</c> and NO real commit hold is active (<c>VoiceHoldEnabled == false</c>),
    /// atomically retires all pending barge-in UIDs and wakes continuation hold WITHOUT revoking a running turn!
    /// </summary>
    internal void FailClosedHoldSyncAndScheduleInterrupt(
        string? uid,
        string reason,
        bool clearAllHolds = false,
        CancellationTokenSource? expectedTimer = null,
        bool emitTimeoutTelemetry = false)
    {
        string? cleanUid = string.IsNullOrWhiteSpace(uid) ? null : uid.Trim();

        List<CancellationTokenSource>? timersToCancel = null;
        List<TaskCompletionSource<bool>>? waitersToResume = null;
        TaskCompletionSource<bool>? holdWaiterToWake = null;
        CancellationTokenSource? stepCtsToCancel = null;
        CancellationTokenSource? promoCtsToCancel = null;
        CancellationTokenSource? semanticCtsToCancel = null;
        int remainingHolds = 0;
        bool shouldInterrupt = false;
        bool emittedFailClosed = false;
        long? capturedEpoch = null;

        lock (_turnControlGate)
        {
            lock (_speculativeGate)
            {
                // When triggered by a hold timer, verify exact timer identity BEFORE marking Resolved or removing
                // so a superseded timer can NEVER resolve or revoke a refreshed hold for the same UID!
                if (expectedTimer is not null)
                {
                    if (cleanUid is null ||
                        !_pendingBargeIns.TryGetValue(cleanUid, out var activeEntry) ||
                        !ReferenceEquals(activeEntry.HoldTimer, expectedTimer))
                    {
                        goto ExitLock;
                    }
                }

                if (cleanUid is not null)
                    _voiceUtteranceLedger.Insert(cleanUid, VoiceUtteranceFlags.Resolved);

                if (clearAllHolds)
                {
                    bool hadRealHolds = _activeVoiceHoldCount > 0;
                    if (_pendingBargeIns.Count > 0)
                    {
                        foreach (var (heldUid, entry) in _pendingBargeIns)
                        {
                            _voiceUtteranceLedger.Insert(heldUid, VoiceUtteranceFlags.Resolved);
                            if (entry.HoldTimer is { } cts)
                                (timersToCancel ??= []).Add(cts);
                        }
                        _pendingBargeIns.Clear();
                        _activeVoiceHoldCount = 0;
                    }

                    if (!hadRealHolds)
                    {
                        // PR #150: Without an active commit hold, voice transport faults retire all pending
                        // barge-in UIDs and wake continuation hold while PRESERVING the active desktop turn!
                        holdWaiterToWake = DetachContinuationHoldWaiterLocked(_activeTurn, clearFollowUpUids: true);
                        _holdFocusBaseline = null;
                        if (_activeTurn is null)
                            _focusDriftedDuringVoiceHold = false;
                        goto ExitLock;
                    }
                }
                else if (cleanUid is not null)
                {
                    if (!RemovePendingBargeInLocked(cleanUid, out var singleTimer))
                    {
                        if (_activeTurn is { } t)
                        {
                            t.ActiveFollowUpSpeechUids.Remove(cleanUid);
                            if (t.ActiveFollowUpSpeechUids.Count == 0)
                                holdWaiterToWake = DetachContinuationHoldWaiterLocked(t);
                        }
                        goto ExitLock;
                    }
                    if (singleTimer is null)
                    {
                        // Pending barge-in without an active commit hold: retired atomically, never revoke turn!
                        if (_activeTurn is { } t)
                        {
                            t.ActiveFollowUpSpeechUids.Remove(cleanUid);
                            if (t.ActiveFollowUpSpeechUids.Count == 0)
                                holdWaiterToWake = DetachContinuationHoldWaiterLocked(t);
                        }
                        goto ExitLock;
                    }
                    timersToCancel = [singleTimer];
                }
                else if (_activeVoiceHoldCount == 0)
                {
                    holdWaiterToWake = DetachContinuationHoldWaiterLocked(_activeTurn, clearFollowUpUids: true);
                    goto ExitLock;
                }

                // Real commit barrier failed closed: synchronously HardRevoke active turn & cancel promotion/semantic verify!
                emittedFailClosed = true;
                bool wasPromoting = InvalidateSpeculativePromotionDetachingCts(out promoCtsToCancel, out semanticCtsToCancel);
                if (_activeTurn is not null)
                {
                    _activeTurn.HardRevoked = true;
                    _activeTurn.AcceptingSteering = false;
                    waitersToResume = _activeTurn.Permit.RevokeDetachingWaiters();
                    holdWaiterToWake = DetachContinuationHoldWaiterLocked(_activeTurn, clearFollowUpUids: true);
                    stepCtsToCancel = _activeTurn.StepCts;
                    capturedEpoch = _activeTurn.Epoch;
                    shouldInterrupt = true;
                }
                else if (wasPromoting)
                {
                    capturedEpoch = TurnEpoch;
                    shouldInterrupt = true;
                }
                else
                {
                    shouldInterrupt = false;
                }

                remainingHolds = _activeVoiceHoldCount;
                if (!shouldInterrupt && remainingHolds == 0)
                {
                    _holdFocusBaseline = null;
                    _focusDriftedDuringVoiceHold = false;
                }
            }
            ExitLock:;
        }

        ExecutionPermit.ResumeWaiters(waitersToResume);
        holdWaiterToWake?.TrySetResult(true);
        TryCancel(promoCtsToCancel);
        TryCancel(semanticCtsToCancel);
        TryCancel(stepCtsToCancel);
        if (timersToCancel is not null)
        {
            foreach (var cts in timersToCancel)
                TryCancel(cts);
        }

        if (!emittedFailClosed)
            return;

        if (emitTimeoutTelemetry && cleanUid is not null)
        {
            _telemetry.RecordEvent("voice.commit_barrier_timeout", Snapshot.TurnId, new Dictionary<string, object?>
            {
                ["utterance_id"] = cleanUid
            });
        }

        _telemetry.RecordEvent("voice.commit_barrier_fail_closed", Snapshot.TurnId, new Dictionary<string, object?>
        {
            ["reason"] = reason,
            ["utterance_id"] = cleanUid ?? string.Empty,
            ["remaining_holds"] = remainingHolds
        });

        if (shouldInterrupt)
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    await InterruptInternalAsync(
                        $"commit_barrier_{reason}",
                        discardSpeechHolds: clearAllHolds,
                        expectedTurnEpoch: capturedEpoch).ConfigureAwait(false);
                }
                catch { }
            });
        }
    }

    /// <summary>
    /// Synchronously revokes the active turn's commit permit and clears ALL pending voice holds when the
    /// voice transport faults (PR #120 Round-2 P1: prevents orphaned hold timers from wedging/killing newer turns).
    /// </summary>
    public void OnVoiceFaulted(string? reason = null)
    {
        InvalidateVoiceSessionGeneration(markSessionInactive: true);
        ClearAllPartialBrakes(markResolved: true);
        WakeContinuationSpeechHoldWaiter(clearFollowUpUids: true);
        FailClosedHoldSyncAndScheduleInterrupt(null, string.IsNullOrWhiteSpace(reason) ? "voice_faulted" : "voice_faulted", clearAllHolds: true);
    }

    /// <summary>
    /// Synchronously revokes the active turn's <see cref="ExecutionPermit"/> and removes ONLY
    /// <paramref name="brakingUid"/>'s hold under a single <c>_turnControlGate</c> critical section —
    /// NEVER calling <c>Release()</c> on the revoked permit (PR #120 Round-1 P0 #1).
    /// Returns the captured turn epoch to scope asynchronous teardown.
    /// </summary>
    internal long? RevokePermitAndDetachBrakingHold(string? brakingUid, Func<bool>? entryStillValid = null, long? expectedTurnEpoch = null)
    {
        string? cleanUid = string.IsNullOrWhiteSpace(brakingUid) ? null : brakingUid.Trim();
        CancellationTokenSource? timerToCancel = null;
        CancellationTokenSource? stepCtsToCancel = null;
        CancellationTokenSource? promoCtsToCancel = null;
        CancellationTokenSource? semanticCtsToCancel = null;
        List<TaskCompletionSource<bool>>? waitersToResume = null;
        TaskCompletionSource<bool>? brakeHoldWaiter = null;
        long? capturedEpoch;

        lock (_turnControlGate)
        {
            // PR #129 R3/R4 P1 #1: Re-verify BOTH voice generation AND frozen expectedTurnEpoch inside _turnControlGate
            // so a stale Final (even within the same voice session after double-Esc!) can NEVER brake a replacement turn!
            if ((entryStillValid is not null && !entryStillValid()) ||
                (expectedTurnEpoch is { } reqEpoch && TurnEpoch != reqEpoch))
            {
                return null;
            }

            _ = InvalidateSpeculativePromotionDetachingCts(out promoCtsToCancel, out semanticCtsToCancel);
            if (_activeTurn is not null)
            {
                _activeTurn.HardRevoked = true;
                _activeTurn.AcceptingSteering = false;
                waitersToResume = _activeTurn.Permit.RevokeDetachingWaiters();
                brakeHoldWaiter = DetachContinuationHoldWaiterLocked(_activeTurn, clearFollowUpUids: true);
                stepCtsToCancel = _activeTurn.StepCts;
                capturedEpoch = _activeTurn.Epoch;
                // P1 #5: Synchronously register the revoked turn's source EffectLedger BEFORE StepCts unwinds
                // so late OS receipts are NEVER lost if the turn exits before InterruptInternalAsync runs!
                _lateReceiptRouter.MigrateTargets(LateReceiptTarget.ActiveEffectLedger, LateReceiptTarget.RetainedPostStopLedger);
                _lateReceiptRouter.RegisterEpoch(_activeTurn.Epoch, LateReceiptTarget.RetainedPostStopLedger, _activeTurn.EffectLedger);
            }
            else
            {
                capturedEpoch = TurnEpoch;
            }
            if (cleanUid is not null)
                RemovePendingBargeInLocked(cleanUid, out timerToCancel);
        }

        ExecutionPermit.ResumeWaiters(waitersToResume);
        brakeHoldWaiter?.TrySetResult(true);
        TryCancel(promoCtsToCancel);
        TryCancel(semanticCtsToCancel);
        TryCancel(stepCtsToCancel);
        TryCancel(timerToCancel);
        return capturedEpoch;
    }

    internal void ReleaseVoiceHold(string? uid, bool wakeContinuationHold = true)
    {
        if (string.IsNullOrWhiteSpace(uid))
            return;
        string cleanUid = uid.Trim();

        CancellationTokenSource? timerToCancel = null;
        List<TaskCompletionSource<bool>>? waitersToResume = null;
        TaskCompletionSource<bool>? holdWaiterToWake = null;

        lock (_turnControlGate)
        {
            if (wakeContinuationHold && _activeTurn is { } activeForFollowUp)
            {
                activeForFollowUp.ActiveFollowUpSpeechUids.Remove(cleanUid);
                if (activeForFollowUp.ActiveFollowUpSpeechUids.Count == 0)
                    holdWaiterToWake = DetachContinuationHoldWaiterLocked(activeForFollowUp);
            }

            if (RemovePendingBargeInLocked(cleanUid, out timerToCancel) &&
                timerToCancel is not null &&
                _activeVoiceHoldCount == 0)
            {
                bool focusDrifted = false;
                if (_holdFocusBaseline is { } baseline)
                {
                    if (!FocusMatches(baseline))
                    {
                        _focusDriftedDuringVoiceHold = true;
                        focusDrifted = true;
                    }
                    _holdFocusBaseline = null;
                }
                waitersToResume = _activeTurn?.Permit.ReleaseDetachingWaiters(invalidateInteractive: focusDrifted);
            }
        }

        TryCancel(timerToCancel);
        ExecutionPermit.ResumeWaiters(waitersToResume);
        holdWaiterToWake?.TrySetResult(true);
    }

    internal void ReleaseVoiceHolds(bool discard)
    {
        List<CancellationTokenSource>? timersToCancel = null;
        List<TaskCompletionSource<bool>>? waitersToResume = null;
        TaskCompletionSource<bool>? holdWaiterToWake = null;

        // Atomic terminal cleanup under _turnControlGate -> _speculativeGate: no release gap between
        // removing pending barge-ins / holds and marking them Resolved in _voiceUtteranceLedger!
        lock (_turnControlGate)
        {
            bool hasActive = _activeTurn is not null;
            bool focusDrifted = false;
            if (hasActive && _holdFocusBaseline is { } baseline && !FocusMatches(baseline))
            {
                _focusDriftedDuringVoiceHold = true;
                focusDrifted = true;
            }

            if (_pendingBargeIns.Count > 0)
            {
                if (discard)
                {
                    lock (_speculativeGate)
                    {
                        foreach (var (uid, entry) in _pendingBargeIns)
                        {
                            _voiceUtteranceLedger.Insert(uid, VoiceUtteranceFlags.Resolved);
                            if (entry.HoldTimer is { } cts)
                                (timersToCancel ??= []).Add(cts);
                        }
                    }
                }
                else
                {
                    foreach (var (_, entry) in _pendingBargeIns)
                    {
                        if (entry.HoldTimer is { } cts)
                            (timersToCancel ??= []).Add(cts);
                    }
                }
                _pendingBargeIns.Clear();
                _activeVoiceHoldCount = 0;
            }

            _holdFocusBaseline = null;
            // PR #120 Round-2: Preserve _focusDriftedDuringVoiceHold while a turn is active
            // (e.g. mute toggled after focus drift during sleep/hold) so queued Enter cannot fire into wrong window!
            if (!hasActive)
                _focusDriftedDuringVoiceHold = false;

            waitersToResume = _activeTurn?.Permit.ReleaseDetachingWaiters(invalidateInteractive: focusDrifted);
            holdWaiterToWake = DetachContinuationHoldWaiterLocked(_activeTurn, clearFollowUpUids: true);
        }

        if (timersToCancel is not null)
        {
            foreach (var cts in timersToCancel)
                TryCancel(cts);
        }

        ExecutionPermit.ResumeWaiters(waitersToResume);
        holdWaiterToWake?.TrySetResult(true);
    }

    private void ClearAllPartialBrakes(bool markResolved)
    {
        List<PendingPartialBrake>? existing = null;
        lock (_voiceStateGate)
        {
            if (_pendingPartialBrakes.Count > 0)
            {
                existing = new List<PendingPartialBrake>(_pendingPartialBrakes);
                _pendingPartialBrakes.Clear();
            }
            List<string>? preflightUids = markResolved && (_preflightFinalBrakes.Count > 0 || _preflightSteeringHoldEpochs.Count > 0)
                ? [.. _preflightFinalBrakes.Keys, .. _preflightSteeringHoldEpochs.Keys]
                : null;
            _hasAnonymousPartialBrake = false;
            _preflightFinalBrakes.Clear();
            _preflightFinalBrakeOrder.Clear();
            _anonymousPreflightFinalBrakeEpoch = null;
            _preflightSteeringHoldEpochs.Clear();
            _preflightSteeringHoldOrder.Clear();
            if (markResolved && existing is not null)
            {
                foreach (var brake in existing)
                {
                    if (!string.IsNullOrEmpty(brake.ItemId))
                        RecordStoppedOrSupersededUtteranceIdLocked(brake.ItemId);
                }
            }
            if (markResolved && preflightUids is not null)
            {
                foreach (string uid in preflightUids)
                {
                    RecordStoppedOrSupersededUtteranceIdLocked(uid);
                    MarkUtteranceResolved(uid);
                }
            }
        }

        if (markResolved && existing is not null)
        {
            lock (_speculativeGate)
            {
                foreach (var brake in existing)
                {
                    if (!string.IsNullOrEmpty(brake.Uid))
                        _voiceUtteranceLedger.Insert(brake.Uid, VoiceUtteranceFlags.Resolved);
                }
            }
        }
    }

    private void RecordPartialBrake(string? uid, string? itemId, long brakingEpoch)
    {
        string? normUid = string.IsNullOrWhiteSpace(uid) ? null : uid.Trim();
        string? normItem = string.IsNullOrWhiteSpace(itemId) ? null : itemId.Trim();

        lock (_voiceStateGate)
        {
            if (normUid is not null || normItem is not null)
            {
                _pendingPartialBrakes.RemoveAll(existing =>
                    (normUid is not null && string.Equals(existing.Uid, normUid, StringComparison.Ordinal)) ||
                    (normItem is not null && string.Equals(existing.ItemId, normItem, StringComparison.Ordinal)));
                _pendingPartialBrakes.Add(new PendingPartialBrake(normUid, normItem, brakingEpoch));
                if (_pendingPartialBrakes.Count > MaxPendingPartialBrakes)
                    _pendingPartialBrakes.RemoveRange(0, _pendingPartialBrakes.Count - MaxPendingPartialBrakes);
            }
            else
            {
                _hasAnonymousPartialBrake = true;
                _anonymousPartialBrakeEpoch = brakingEpoch;
            }
        }
    }

    private bool MatchPartialBrake(string? uid, string? itemId, bool consume) =>
        MatchPartialBrake(uid, itemId, consume, out _);

    private bool MatchPartialBrake(string? uid, string? itemId, bool consume, out long brakingEpoch)
    {
        string? normUid = string.IsNullOrWhiteSpace(uid) ? null : uid.Trim();
        string? normItem = string.IsNullOrWhiteSpace(itemId) ? null : itemId.Trim();
        brakingEpoch = 0;

        lock (_voiceStateGate)
        {
            // PR #120 + PR #129 R6 P1 #2: Require positive ID correlation whenever an ID is present and return the
            // exact BrakingEpoch recorded when turn A was braked (never re-sampling a replacement turn B's epoch!).
            if (normUid is not null)
            {
                int idx = _pendingPartialBrakes.FindIndex(b => string.Equals(b.Uid, normUid, StringComparison.Ordinal));
                if (idx < 0)
                    return false;
                brakingEpoch = _pendingPartialBrakes[idx].BrakingEpoch;
                if (consume)
                    _pendingPartialBrakes.RemoveAt(idx);
                return true;
            }

            if (normItem is not null)
            {
                int idx = _pendingPartialBrakes.FindIndex(b => string.Equals(b.ItemId, normItem, StringComparison.Ordinal));
                if (idx < 0)
                    return false;
                brakingEpoch = _pendingPartialBrakes[idx].BrakingEpoch;
                if (consume)
                    _pendingPartialBrakes.RemoveAt(idx);
                return true;
            }

            if (!_hasAnonymousPartialBrake)
                return false;
            brakingEpoch = _anonymousPartialBrakeEpoch;
            if (consume)
                _hasAnonymousPartialBrake = false;
            return true;
        }
    }

    private readonly Dictionary<string, (long BrakingEpoch, bool PttPreAuthorized)> _preflightFinalBrakes = new(StringComparer.Ordinal);
    private readonly Queue<string> _preflightFinalBrakeOrder = new();
    private long? _anonymousPreflightFinalBrakeEpoch;
    private readonly Dictionary<string, long> _preflightSteeringHoldEpochs = new(StringComparer.Ordinal);
    private readonly Queue<string> _preflightSteeringHoldOrder = new();

    internal bool TryConsumePreflightSteeringHold(string? uid, out long heldEpoch)
    {
        if (string.IsNullOrWhiteSpace(uid))
        {
            heldEpoch = 0;
            return false;
        }
        lock (_voiceStateGate)
            return _preflightSteeringHoldEpochs.Remove(uid.Trim(), out heldEpoch);
    }

    private void RecordPreflightSteeringHoldLocked(string uid, long epoch)
    {
        if (!_preflightSteeringHoldEpochs.ContainsKey(uid))
        {
            _preflightSteeringHoldOrder.Enqueue(uid);
            while (_preflightSteeringHoldOrder.Count > 32)
                _preflightSteeringHoldEpochs.Remove(_preflightSteeringHoldOrder.Dequeue());
        }
        _preflightSteeringHoldEpochs[uid] = epoch;
    }

    internal bool TryPeekPreflightFinalBrake(string? uid, out long brakedEpoch, long? requiredEpoch = null)
    {
        lock (_voiceStateGate)
        {
            if (!string.IsNullOrWhiteSpace(uid))
            {
                if (_preflightFinalBrakes.TryGetValue(uid.Trim(), out var named) &&
                    (requiredEpoch is null || named.BrakingEpoch == requiredEpoch.Value))
                {
                    brakedEpoch = named.BrakingEpoch;
                    return true;
                }
                brakedEpoch = 0;
                return false;
            }
            if (_anonymousPreflightFinalBrakeEpoch is { } anon &&
                (requiredEpoch is null || anon == requiredEpoch.Value))
            {
                brakedEpoch = anon;
                return true;
            }
            brakedEpoch = 0;
            return false;
        }
    }

    internal bool HasPttPreAuthorizedPreflightBrake(string? uid, long? requiredEpoch = null)
    {
        if (string.IsNullOrWhiteSpace(uid))
            return false;
        lock (_voiceStateGate)
            return _preflightFinalBrakes.TryGetValue(uid.Trim(), out var entry) &&
                   entry.PttPreAuthorized &&
                   (requiredEpoch is null || entry.BrakingEpoch == requiredEpoch.Value);
    }

    internal bool HasPreflightFinalBrake(string? uid) => TryPeekPreflightFinalBrake(uid, out _);

    private bool HasPreflightFinalBrakeLocked(string? uid)
    {
        if (!string.IsNullOrWhiteSpace(uid))
            return _preflightFinalBrakes.ContainsKey(uid.Trim());
        return _anonymousPreflightFinalBrakeEpoch.HasValue;
    }

    private void RecordPreflightFinalBrakeLocked(string? uid, long brakedEpoch, bool pttPreAuthorized)
    {
        if (!string.IsNullOrWhiteSpace(uid))
        {
            string key = uid.Trim();
            if (!_preflightFinalBrakes.ContainsKey(key))
            {
                _preflightFinalBrakeOrder.Enqueue(key);
                while (_preflightFinalBrakeOrder.Count > 32)
                    _preflightFinalBrakes.Remove(_preflightFinalBrakeOrder.Dequeue());
            }
            _preflightFinalBrakes[key] = (brakedEpoch, pttPreAuthorized);
        }
        else
        {
            _anonymousPreflightFinalBrakeEpoch = brakedEpoch;
        }
    }

    internal bool TryConsumePreflightFinalBrake(string? uid, out long brakedEpoch, long? requiredEpoch = null)
    {
        lock (_voiceStateGate)
        {
            if (!string.IsNullOrWhiteSpace(uid))
            {
                string key = uid.Trim();
                if (_preflightFinalBrakes.TryGetValue(key, out var named) &&
                    (requiredEpoch is null || named.BrakingEpoch == requiredEpoch.Value))
                {
                    _preflightFinalBrakes.Remove(key);
                    brakedEpoch = named.BrakingEpoch;
                    return true;
                }
                brakedEpoch = 0;
                return false;
            }
            if (_anonymousPreflightFinalBrakeEpoch is { } anon &&
                (requiredEpoch is null || anon == requiredEpoch.Value))
            {
                _anonymousPreflightFinalBrakeEpoch = null;
                brakedEpoch = anon;
                return true;
            }
            brakedEpoch = 0;
            return false;
        }
    }

    /// <summary>
    /// Unified 0 ms synchronous emergency-brake preflight shared across streaming partials,
    /// Host <c>CompletedTranscriptReceived</c> (BEFORE <c>Task.Run</c>), and <c>HandleVoiceFinalTranscriptAsync</c>
    /// (BEFORE awaiting 40 ms voice admission). Synchronously revokes <see cref="ExecutionPermit"/> and
    /// sets <c>HardRevoked</c> for BOTH standalone pure brakes (<see cref="VoiceBrakeIntentKind.BrakeOnly"/>)
    /// and compound stop+redirect utterances (<see cref="VoiceBrakeIntentKind.BrakeAndSteer"/>) so queued
    /// Enter/Send actions can NEVER slip out during async routing/admission, while strictly ignoring
    /// explicit hold phrases (<c>"wait"</c>, <c>"hold on"</c>, <c>"等一下"</c>), object-taking tasks
    /// (<c>"cancel my meeting"</c>), low-RMS noise, muted sessions, visible ActionReviews (already gated),
    /// and unheld PTT speech (macOS PR #190 P0).
    /// </summary>
    public bool TryPreflightSyncBrakeRevoke(
        string? text,
        SpeechUtteranceMetrics? metrics,
        string? uid,
        string? itemId = null,
        Func<bool>? entryStillValid = null,
        long? expectedTurnEpoch = null,
        bool isPartial = false)
    {
        string trimmed = (text ?? string.Empty).Trim();
        if (trimmed.Length == 0)
            return false;

        var router = CreateVoiceRouter();
        if (!router.Policy.AllowsBasePeak(metrics?.PeakRms))
            return false;

        if (LlamaGemmaDecisionClient.IsExplicitHoldPhrase(trimmed))
            return false;

        VoiceBrakeIntent brakeIntent = VoiceBrakeClassifier.ClassifyBrakeIntent(trimmed);
        if (brakeIntent.Kind == VoiceBrakeIntentKind.None)
            return false;

        string? normUid = string.IsNullOrWhiteSpace(uid) ? null : uid.Trim();
        string? normItem = string.IsNullOrWhiteSpace(itemId) ? null : itemId.Trim();
        string? keyUid = normUid ?? normItem;

        // P0 #1 + P1 #3 + P1 #5: Perform ALL eligibility checks (voice active, mute, resolved/cancelled, PTT,
        // entryStillValid, expectedTurnEpoch, visible review, active turn/promotion) AND synchronous hard revocation
        // + source-ledger registration inside ONE atomic lock hierarchy: _voiceStateGate -> _turnControlGate -> _speculativeGate!
        CancellationTokenSource? timerToCancel = null;
        CancellationTokenSource? stepCtsToCancel = null;
        CancellationTokenSource? promoCtsToCancel = null;
        CancellationTokenSource? semanticCtsToCancel = null;
        List<TaskCompletionSource<bool>>? waitersToResume = null;
        TaskCompletionSource<bool>? brakeHoldWaiter = null;
        long? brakingEpoch = null;

        lock (_voiceStateGate)
        {
            if (_disposed || !_voiceSessionActive || _voiceMuted)
                return false;
            if (normUid is not null && (IsUtteranceResolved(normUid) || _cancelledUtteranceIds.Contains(normUid)))
                return false;
            if (HasPreflightFinalBrakeLocked(keyUid))
                return false;
            bool alreadyPartialBraked = (normUid is null && normItem is null)
                ? _hasAnonymousPartialBrake
                : _pendingPartialBrakes.Any(b =>
                    (normUid is not null && string.Equals(b.Uid, normUid, StringComparison.Ordinal)) ||
                    (normItem is not null && string.Equals(b.ItemId, normItem, StringComparison.Ordinal)));
            if (alreadyPartialBraked)
                return false;
            if (entryStillValid is not null && !entryStillValid())
                return false;

            bool pttPreAuthorized = false;
            lock (_turnControlGate)
            {
                if (expectedTurnEpoch is { } reqEpoch && TurnEpoch != reqEpoch)
                    return false;

                bool hasActive;
                bool pttOk;
                lock (_speculativeGate)
                {
                    hasActive = _activeTurn is not null || _isPromotingSpeculative;
                    if (!hasActive)
                        return false;
                    // P1 #3: Reuse complete OwnsOnsetLocked verification so stale held onsets from an older turn
                    // can never revoke a newer promotion or replacement turn!
                    pttOk = !_options.PushToTalkEnabled ||
                            (normUid is not null && _voiceUtteranceLedger.Onset(normUid) is { Held: true } onset && OwnsOnsetLocked(onset));
                    pttPreAuthorized = _options.PushToTalkEnabled && pttOk;
                }
                if (!pttOk)
                    return false;

                // Visible HardApproval Review already blocks execution (let Confirm Gate handle voice cancel/approve).
                if (_activeTurn?.Review is { Visible: true, Invalidated: false })
                    return false;

                // P0 #1 + P1 #1: NEVER exempt isPartial == true or anonymous Finals. For a named authoritative Final (!isPartial)
                // on an active un-expired yielding steering window, synchronously arm a bounded fail-closed hold timer for keyUid
                // AND record _preflightSteeringHoldEpochs so: (a) if the window expires during admission, nextPermit starts Held
                // (0 Enter/Send leakage); (b) if desktop fails/Final never arrives, timeout fails closed cleanly; and (c) if
                // Final takes Ignore / non-Steer exit, it hard-revokes BEFORE releasing the hold!
                if (!isPartial &&
                    keyUid is not null &&
                    brakeIntent.Kind == VoiceBrakeIntentKind.BrakeAndSteer &&
                    _activeTurn is { Permit.IsYielding: true, SteeringInbox.Window: { } steerWindow } &&
                    !steerWindow.Ready.Task.IsCompleted)
                {
                    CancellationTokenSource? spawnedHoldTimer = null;
                    lock (_speculativeGate)
                    {
                        if (!_pendingBargeIns.TryGetValue(keyUid, out PendingBargeInEntry? existingHold) || existingHold.HoldTimer is null)
                        {
                            spawnedHoldTimer = new CancellationTokenSource();
                            _pendingBargeIns[keyUid] = new PendingBargeInEntry(
                                Volatile.Read(ref _voiceSessionGeneration),
                                _activeTurn.Epoch,
                                promotionTaskId: null,
                                recordFollowUpSpeech: existingHold?.RecordFollowUpSpeech ?? false,
                                holdTimer: spawnedHoldTimer);
                            _activeVoiceHoldCount++;
                            _holdFocusBaseline ??= TryCaptureHoldFocusBaseline();
                        }
                    }
                    RecordPreflightSteeringHoldLocked(keyUid, _activeTurn.Epoch);
                    if (spawnedHoldTimer is not null)
                    {
                        CancellationToken timerToken = spawnedHoldTimer.Token;
                        string capturedUid = keyUid;
                        _ = Task.Run(async () =>
                        {
                            try
                            {
                                await Task.Delay(TimeSpan.FromSeconds(5.0), timerToken).ConfigureAwait(false);
                                if (timerToken.IsCancellationRequested || _disposed)
                                    return;
                                _ = TryConsumePreflightSteeringHold(capturedUid, out _);
                                FailClosedHoldSyncAndScheduleInterrupt(
                                    capturedUid,
                                    "preflight_steering_hold_timeout",
                                    clearAllHolds: false,
                                    expectedTimer: spawnedHoldTimer,
                                    emitTimeoutTelemetry: true);
                            }
                            catch (OperationCanceledException)
                            {
                            }
                            finally
                            {
                                lock (_turnControlGate)
                                {
                                    if (_pendingBargeIns.TryGetValue(capturedUid, out var cur) && ReferenceEquals(cur.HoldTimer, spawnedHoldTimer))
                                        RemovePendingBargeInLocked(capturedUid, out _);
                                }
                                try { spawnedHoldTimer.Dispose(); } catch { }
                            }
                        }, CancellationToken.None);
                    }
                    return false;
                }

                _ = InvalidateSpeculativePromotionDetachingCts(out promoCtsToCancel, out semanticCtsToCancel);
                if (_activeTurn is not null)
                {
                    _activeTurn.HardRevoked = true;
                    _activeTurn.AcceptingSteering = false;
                    waitersToResume = _activeTurn.Permit.RevokeDetachingWaiters();
                    brakeHoldWaiter = DetachContinuationHoldWaiterLocked(_activeTurn, clearFollowUpUids: true);
                    stepCtsToCancel = _activeTurn.StepCts;
                    brakingEpoch = _activeTurn.Epoch;
                    _lateReceiptRouter.MigrateTargets(LateReceiptTarget.ActiveEffectLedger, LateReceiptTarget.RetainedPostStopLedger);
                    _lateReceiptRouter.RegisterEpoch(_activeTurn.Epoch, LateReceiptTarget.RetainedPostStopLedger, _activeTurn.EffectLedger);
                }
                else
                {
                    brakingEpoch = TurnEpoch;
                }

                if (normUid is not null)
                    RemovePendingBargeInLocked(normUid, out timerToCancel);
            }

            if (isPartial)
            {
                if (normUid is not null || normItem is not null)
                {
                    _pendingPartialBrakes.Add(new PendingPartialBrake(normUid, normItem, brakingEpoch.Value));
                    if (_pendingPartialBrakes.Count > 16)
                        _pendingPartialBrakes.RemoveAt(0);
                }
                else
                {
                    _hasAnonymousPartialBrake = true;
                    _anonymousPartialBrakeEpoch = brakingEpoch.Value;
                }
            }
            else
            {
                RecordPreflightFinalBrakeLocked(keyUid, brakingEpoch.Value, pttPreAuthorized);
            }
        }

        // Release waiters and cancel CTS strictly OUTSIDE all locks!
        ExecutionPermit.ResumeWaiters(waitersToResume);
        brakeHoldWaiter?.TrySetResult(true);
        TryCancel(promoCtsToCancel);
        TryCancel(semanticCtsToCancel);
        TryCancel(stepCtsToCancel);
        TryCancel(timerToCancel);

        if (isPartial)
        {
            _telemetry.RecordEvent("voice.partial_brake", Snapshot.TurnId, new Dictionary<string, object?>
            {
                ["utterance_id"] = normUid ?? string.Empty,
                ["item_id"] = normItem ?? string.Empty,
                ["brake_kind"] = brakeIntent.Kind == VoiceBrakeIntentKind.BrakeAndSteer ? "brake_and_steer" : "brake_only",
                ["text_len"] = trimmed.Length
            });

            long capturedPartialEpoch = brakingEpoch.Value;
            _ = Task.Run(async () =>
            {
                try
                {
                    await InterruptInternalAsync(
                        "voice_partial_brake",
                        discardSpeechHolds: false,
                        expectedTurnEpoch: capturedPartialEpoch,
                        preserveAnonymousPartialBrake: true).ConfigureAwait(false);
                }
                catch
                {
                    // Never allow unobserved task exceptions from async fast-brake cleanup.
                }
            });
        }

        return true;
    }

    private void CheckPartialBrake(string? text, SpeechUtteranceMetrics? metrics, string? uid, string? itemId)
    {
        _ = TryPreflightSyncBrakeRevoke(text, metrics, uid, itemId, entryStillValid: null, expectedTurnEpoch: null, isPartial: true);
    }

    private void InvalidateSteeringWindowLocked()
    {
        if (_activeTurn is not { SteeringInbox.Window: { } window } turn)
            return;
        // The old plan has already yielded. Neither replay it nor send an empty continuation.
        turn.AcceptingSteering = false;
        turn.InterruptReason ??= "voice.steering_invalidated";
        window.Ready.TrySetResult();
    }

    private bool CanDeliverSteeringLocked(TurnRunState turn, CancellationToken ct) =>
        ReferenceEquals(_activeTurn, turn) && IsCurrentTurn(turn.Epoch, ct) &&
        turn.AcceptingSteering && !turn.HardRevoked && turn.Permit.IsYielding &&
        (turn.SteeringInbox.Window is not { } window || (!IsVoiceMutedNow && window.StillValid()));

    /// <summary>
    /// Enqueues cooperative voice steering onto the active turn, yielding ONLY the current step's
    /// model stream / sleep / unexecuted command tail while keeping the turn, epoch, and EffectLedger alive (PR #120).
    /// Returns <see langword="true"/> if accepted onto an active turn (returns <see langword="false"/> if the turn
    /// is absent or already entered its terminal/budget-summary closure so caller submits a clean new turn).
    /// </summary>
    internal bool EnqueueSteering(string text, string uid, Func<bool>? entryStillValid = null,
        long? expectedTurnEpoch = null, JevMode mode = JevMode.Off,
        string? voiceAdmissionHeader = null, Func<string?>? ephemeralAmbientProvider = null)
    {
        string trimmed = (text ?? string.Empty).Trim();
        string cleanUid = string.IsNullOrWhiteSpace(uid) ? _telemetry.AllocateUtteranceId() : uid.Trim();
        if (trimmed.Length == 0)
            return false;

        // Classify strictly on pure raw user text BEFORE attaching any [Voice admission] metadata!
        var fragment = mode == JevMode.Off ? SteeringFragment.Complete : VoiceRouter.ClassifySteering(trimmed);
        List<TaskCompletionSource<bool>>? yieldWaiters = null;
        TaskCompletionSource<bool>? continuationHoldWaiter = null;
        CancellationTokenSource? stepCtsToCancel = null;
        Guid? promotedToCancel = null;
        int queueDepth = 0;
        bool alreadyYielding = false;
        bool clearDesktopInk = false;
        bool waiting;

        lock (_turnControlGate)
        {
            // PR #129 R3/R4 P1 #1: Re-verify BOTH voice generation AND frozen expectedTurnEpoch inside _turnControlGate
            // so a stale Final (even within the same voice session after double-Esc!) can NEVER steer a replacement turn!
            if ((entryStillValid is not null && !entryStillValid()) ||
                (expectedTurnEpoch is { } reqEpoch && TurnEpoch != reqEpoch))
            {
                return false;
            }

            TurnRunState? active = _activeTurn;
            if (active is null || !active.AcceptingSteering || active.HardRevoked || active.Permit.IsRevoked)
                return false;

            alreadyYielding = active.YieldRequested;
            // Start a window only with the yield that owns it. A handoff already taking its
            // fresh picture cannot safely acquire a new delay behind the runner's back.
            if (!active.SteeringInbox.Enqueue(
                    new SteeringInboxItem(cleanUid, trimmed, voiceAdmissionHeader, ephemeralAmbientProvider),
                    fragment,
                    _monotonicNowProvider(),
                    mode == JevMode.Active && !alreadyYielding ? entryStillValid : null))
                return true; // Duplicate UID already enqueued

            queueDepth = active.SteeringInbox.Pending.Count;
            waiting = active.SteeringInbox.Window is { Ready.Task.IsCompleted: false };
            active.ActiveFollowUpSpeechUids.Remove(cleanUid);
            continuationHoldWaiter = DetachContinuationHoldWaiterLocked(active);
            if (!alreadyYielding)
            {
                active.YieldRequested = true;
                active.YieldingResponseGeneration ??= _activeResponseGeneration;
                _activeResponseGeneration = null;
                yieldWaiters = active.Permit.YieldPlanDetachingWaiters();
                stepCtsToCancel = active.StepCts;
                promotedToCancel = _activePromotedSpeculativeId;
                _activePromotedSpeculativeId = null;
                _activePromotedSpeculativeHasFrame = false;
                clearDesktopInk = active.EffectLedger.ConfirmedCount == 0 && active.VisualProgress.Count == 0;
            }
        }

        if (mode != JevMode.Off)
        {
            var fields = new Dictionary<string, object?>
            {
                ["decision"] = fragment == SteeringFragment.Redirect ? "brake_and_steer" : "steer_coalesce",
                ["mode"] = mode == JevMode.Active ? "active" : "shadow",
                ["utterance_id"] = cleanUid,
                ["active_turn"] = true,
                ["would_hold"] = fragment == SteeringFragment.Incomplete,
                ["should_flush"] = mode == JevMode.Shadow ? fragment != SteeringFragment.Incomplete : !waiting
            };
            _telemetry.RecordEvent("voice.jev_shadow_eval", Snapshot.TurnId, fields);
            _telemetry.RecordEvent("voice.jev_decision", Snapshot.TurnId, fields);
        }
        _telemetry.RecordEvent("voice.steering_enqueued", Snapshot.TurnId, new Dictionary<string, object?>
        {
            ["utterance_id"] = cleanUid,
            ["queue_depth"] = queueDepth
        });

        if (!alreadyYielding)
        {
            if (clearDesktopInk)
                _overlayProjector.ClearDesktopInkTextsSafe();
            ExecutionPermit.ResumeWaiters(yieldWaiters);
            TryCancel(stepCtsToCancel);
            if (promotedToCancel is { } promId)
                _ = _model.CancelPromotedSpeculativeResponseAsync(promId);
        }
        continuationHoldWaiter?.TrySetResult(true);

        return true;
    }

    private void AcknowledgeSteering(TurnRunState turn, ulong? responseGeneration)
    {
        // Codex R3 P1 #2: Verify active turn ownership & update _activeTurnUserPrompt atomically inside
        // canonical `_turnControlGate -> _memoryGate` so a superseded turn can NEVER poison a newer turn's prompt!
        lock (_turnControlGate)
        {
            if (!ReferenceEquals(_activeTurn, turn) || turn.HardRevoked)
                return;

            string? delivered;
            // PR #120 Round-2: Require positive generation match whenever yieldingResponseGeneration
            // or SteeringInbox.InFlightGeneration is versioned (never let untagged null ack versioned steering!).
            if (responseGeneration is { } gen)
            {
                if (turn.YieldingResponseGeneration == gen)
                    turn.YieldingResponseGeneration = null;
                delivered = turn.SteeringInbox.Acknowledge(forGeneration: gen);
            }
            else if (turn.YieldingResponseGeneration is null && turn.SteeringInbox.InFlightGeneration is null)
            {
                delivered = turn.SteeringInbox.Acknowledge(forGeneration: null);
            }
            else
            {
                delivered = null;
            }

            if (!string.IsNullOrEmpty(delivered))
            {
                lock (_memoryGate)
                    _activeTurnUserPrompt = delivered;
            }
        }
    }

    private bool IsActiveTurnUnactedVoiceLocked(TurnRunState? active)
    {
        if (active is null)
            return false;
        if (!string.Equals(_activeTurnInputSource, "voice", StringComparison.Ordinal))
            return false;
        if (active.EffectLedger.HasExternalSideEffect || active.EffectLedger.ConfirmedCount > 0)
            return false;
        if (active.ExecutingNonSleepCommand)
            return false;
        if (active.SteeringInbox.HasSteered)
            return false;

        lock (_visualProgressGate)
        {
            if (active.VisualProgress.Count > 0)
                return false;
        }
        lock (_memoryGate)
        {
            if (_activeTurnPatchSummariesCount > 0 ||
                _activeTurnAppliedLongTermMemoryPatch ||
                _activeTurnAppliedAnyVfsPatch)
            {
                return false;
            }
        }
        return true;
    }

    private static bool IsInteractiveInput(WireAction action, bool virtualOnly) =>
        !virtualOnly && action is not (ReleaseAction or ListWindowsAction or ReadClipboardAction);

    private async Task<(bool Allowed, ulong ApprovedRevision, bool VoiceHoldKeyboardDrift)> MayDispatchCommandAsync(
        WireCommand cmd,
        TurnRunState currentTurn,
        ExecutionPermit permit,
        ulong observedRevision,
        LiveFocusIdentity? preSettleFocus,
        CancellationToken stepCt,
        CancellationToken turnCt,
        WithheldBeforeDispatchException? retry = null,
        bool virtualOnly = false,
        ulong? postedPrefixRevision = null,
        bool enforceKeyboardVoiceDrift = false)
    {
        if (!IsCurrentTurn(currentTurn.Epoch, turnCt) || stepCt.IsCancellationRequested)
            return (false, 0, false);

        bool interactive = IsInteractiveInput(cmd.Action, virtualOnly);
        bool commit = interactive && (retry?.CommitRisk == true ||
            VoiceCommitRisk.RequiresBarrier(cmd.Action, _desktop.HeldInputs, _desktop.ActiveAppName));
        bool revalidateFocus = retry is not null;
        LiveFocusIdentity? baseline = preSettleFocus;
        while (true)
        {
            bool drifted;
            lock (_turnControlGate)
            {
                if (!ReferenceEquals(currentTurn, _activeTurn) || !ReferenceEquals(permit, currentTurn.Permit) ||
                    !IsCurrentTurn(currentTurn.Epoch, turnCt) || stepCt.IsCancellationRequested ||
                    currentTurn.HardRevoked || currentTurn.YieldRequested || currentTurn.SteeringInbox.HasPending ||
                    permit.IsYielding || permit.IsRevoked)
                    return (false, 0, false);

                // Read the revision before testing the gate, so even a complete block/unblock
                // cycle during the remaining setup is detected at the final HID post.
                ulong revision = permit.Revision;
                if (!interactive)
                    return (true, revision, false);
                if (permit.RequiresFreshReviewObservation(observedRevision))
                {
                    currentTurn.InterruptReason = "input.review_required";
                    return (false, 0, false);
                }
                if (postedPrefixRevision is { } prefix && (prefix != revision || permit.BlocksDispatch(commit)))
                    return (false, 0, false);
                if (!commit && enforceKeyboardVoiceDrift)
                {
                    // PR #165 R3 P1 #4: Verify both prior drift flag AND live active voice-hold baseline
                    // atomically under _turnControlGate right when issuing the dispatch revision!
                    bool keyboardDrifted = _focusDriftedDuringVoiceHold ||
                        (_holdFocusBaseline is { } holdBase && !FocusMatches(holdBase)) ||
                        (preSettleFocus is { } preFocus && !FocusMatches(preFocus));
                    if (keyboardDrifted)
                    {
                        _focusDriftedDuringVoiceHold = false;
                        return (false, 0, true);
                    }
                }
                if (commit)
                    baseline ??= _holdFocusBaseline;
                drifted = (commit && _focusDriftedDuringVoiceHold) ||
                          (revalidateFocus && (baseline is not { } focus || !FocusMatches(focus)));
                if (commit)
                    _focusDriftedDuringVoiceHold = false;
                if (!drifted && !permit.BlocksDispatch(commit))
                    return (true, revision, false);
            }
            if (drifted)
            {
                AbortForFocusChangedDuringSpeech(currentTurn, cmd);
                return (false, 0, false);
            }

            if (permit.BlocksDispatch(commit: false) && _desktop.HeldInputs.Count != 0)
            {
                currentTurn.InterruptReason = "input.blocked_with_held_inputs";
                return (false, 0, false);
            }
            if (!await permit.WaitForDispatchAsync(commit, stepCt).ConfigureAwait(false))
                return (false, 0, false);
            revalidateFocus = true;
        }
    }

    private void AbortForFocusChangedDuringSpeech(TurnRunState currentTurn, WireCommand cmd)
    {
        currentTurn.InterruptReason ??= "focus_changed_during_voice_hold";
        _telemetry.RecordEvent("voice.commit_barrier_focus_drifted", currentTurn.TurnId, new Dictionary<string, object?>
        {
            ["tool"] = cmd.ToolName,
            ["raw_line"] = cmd.RawLine
        });
        currentTurn.Permit.Revoke();
        TryCancel(currentTurn.Cts);
    }

    private static void RecordCancelledCommands(EffectLedger ledger, IReadOnlyList<WireCommand> commands, int startIndex)
    {
        for (int idx = startIndex; idx < commands.Count; idx++)
        {
            WireCommand skipped = commands[idx];
            if (skipped.Action is ProseNarrationAction or SayAction or DoneAction)
                continue;
            bool isExt = SessionCaptureCoordinator.IsExternalOsAction(skipped.Action);
            bool isVis = IsVisualOverlayCommand(skipped.Action);
            ledger.RecordCancelled(
                SessionCaptureCoordinator.FormatCompactExternalActionDescription(skipped.Action),
                isExternalAction: isExt,
                isVisualAction: isVis);
        }
    }

    private static bool IsVisualOverlayCommand(WireAction action) => action is
        HighlightAction or ShowCardAction or LabelAction or DrawShapeAction or
        PlatterAction or CanvasAction or MoveShapesAction or ScaleShapesAction or
        PasteShapesAction or EraserAction or ClearOverlayAction or ClearCardsAction or ClearHighlightsAction;

    /// <summary>
    /// Handles terminal <c>.speechDiscarded(reason)</c> from <see cref="PersistentVoiceClient.SpeechDiscarded"/> (PR #120):
    /// releases a held commit barrier ONLY on confirmed benign local discards (<c>ShortBurst</c>, <c>FarField</c>, <c>Cleared</c>)
    /// and fails closed on ASR/transport failures (<c>CommitFailed</c>, <c>ServerError</c>, <c>Disconnected</c>).
    /// </summary>
    public void OnVoiceSpeechDiscarded(string? utteranceId, SpeechDiscardReason reason)
    {
        string? incomingUid = string.IsNullOrWhiteSpace(utteranceId) ? null : utteranceId.Trim();
        _cloudDecision?.Reset(incomingUid);
        string? resolvedUid;
        bool matchesForeground;
        bool activeVoice;
        bool muted;
        ulong capturedGen = 0;
        CancellationTokenSource? watchdogToCancel = null;

        lock (_voiceStateGate)
        {
            resolvedUid = incomingUid ?? _activeVoiceTelemetryUtteranceId;
            AbandonFailedDecisionChainLocked(resolvedUid);
            matchesForeground = resolvedUid is not null &&
                                string.Equals(resolvedUid, _activeVoiceTelemetryUtteranceId, StringComparison.Ordinal);
            activeVoice = _voiceSessionActive;
            muted = _voiceMuted;
        }

        _ = MatchPartialBrake(incomingUid, itemId: null, consume: true);
        if (resolvedUid is not null)
            MarkUtteranceResolved(resolvedUid);

        if (reason.AllowsCommitRelease())
        {
            if (resolvedUid is not null)
                ReleaseVoiceHold(resolvedUid);
        }
        else if (resolvedUid is not null && HasVoiceHold(resolvedUid))
        {
            FailClosedHoldSyncAndScheduleInterrupt(resolvedUid, $"speech_discarded_{reason.ToWireReason()}");
        }
        else if (resolvedUid is null && HasAnyVoiceHolds())
        {
            FailClosedHoldSyncAndScheduleInterrupt(null, $"speech_discarded_{reason.ToWireReason()}");
        }
        else if (resolvedUid is not null)
        {
            RetirePendingBargeInWithoutHold(resolvedUid);
        }

        if (!matchesForeground)
            return;

        bool wasIdle;
        CancellationTokenSource? discardedPrefetchCts = null;
        CancellationTokenSource? discardedVisualCts = null;
        lock (_voiceStateGate)
        {
            if (!string.Equals(_activeVoiceTelemetryUtteranceId, resolvedUid, StringComparison.Ordinal))
                return;
            _activeVoiceTelemetryUtteranceId = null;
            _voiceUtteranceActive = false;
            wasIdle = !HasActiveTurn && !IsPromotingSpeculative;
            if (wasIdle)
            {
                watchdogToCancel = DetachSpeechStoppedWatchdogLocked();
                capturedGen = _speechStoppedWatchdogGeneration;
                // PR #168 R4 P2: Atomically advance onset/visual revisions and detach CTS inside
                // _voiceStateGate -> _prefetchGate (same lock order as OnVoiceSpeechStarted) so neither
                // a queued same-onset PreFetchVoiceFrameAsync nor a newer onset can race past discard!
                _captureCoordinator.DetachPrewarmedFrames(
                    preserveVisualWarmup: reason is SpeechDiscardReason.ShortBurst or SpeechDiscardReason.FarField,
                    out discardedPrefetchCts,
                    out discardedVisualCts);
                _awaitingVoiceUtteranceFinal = false;
                _activeUtteranceId = null;
                _transcriptBuffer = string.Empty;
            }
            activeVoice = _voiceSessionActive;
            muted = _voiceMuted;
        }

        if (!wasIdle)
            return;

        TryCancel(watchdogToCancel);
        DiscardPendingSpeculative(reason: "cancelled");
        SessionCaptureCoordinator.CancelDetachedPrefetch(discardedPrefetchCts);
        SessionCaptureCoordinator.CancelDetachedPrefetch(discardedVisualCts);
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
                        "newer_speech_discarded",
                        expectedWatchdogGeneration: capturedGen,
                        expectedVoiceSessionGeneration: capturedVoiceGen).ConfigureAwait(false);
                }
                catch { }
            });
        }
    }
}
