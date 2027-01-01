using System.Diagnostics;

namespace Skydive.Core;

public sealed partial class AgentSession
{
    private readonly Dictionary<string, Guid> _speechStartReviewIdByUid = new(StringComparer.Ordinal);

    private sealed class PendingActionReview(ActionReviewPrompt prompt, WireCommand command)
    {
        public ActionReviewPrompt Prompt { get; } = prompt;
        public WireCommand Command { get; } = command;
        public TaskCompletionSource<ActionReviewStatus> Choice { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool Visible { get; set; }
        public bool Invalidated { get; set; }
        public bool ResolvedFromVoiceFinal { get; set; }
        public string? VoiceUid { get; set; }
        public long VoiceGeneration { get; set; }

        public void Respond(Guid id, bool approve)
        {
            if (id == Prompt.Id)
                Choice.TrySetResult(approve ? ActionReviewStatus.Approved : ActionReviewStatus.Cancelled);
        }

        public bool ResolveFromVoice(Guid id, ActionReviewStatus status)
        {
            if (id != Prompt.Id)
                return false;
            // PR #196 R1 P1#2: Keep Invalidated strictly for external/lifecycle invalidation so the polling
            // loop never misclassifies a verified voice correction as an external focus/lifecycle abort!
            if (Choice.TrySetResult(status))
            {
                ResolvedFromVoiceFinal = true;
                return true;
            }
            return false;
        }
    }

    private readonly record struct ReviewDecision(ActionReviewStatus? Status, ulong Revision = 0, bool FromVoiceFinal = false);

    internal ActionReviewPrompt? VisibleReviewForTesting
    {
        get { lock (_turnControlGate) return _activeTurn?.Review is { Visible: true } pending ? pending.Prompt : null; }
    }

    private void InvalidatePendingReviewAndSteering()
    {
        TaskCompletionSource<bool>? holdWaiter = null;
        lock (_turnControlGate)
        {
            InvalidateSteeringWindowLocked();
            holdWaiter = DetachContinuationHoldWaiterLocked(_activeTurn);
            if (_activeTurn?.Review is { } pending)
            {
                pending.Invalidated = true;
                pending.Choice.TrySetResult(ActionReviewStatus.Invalidated);
            }
        }
        holdWaiter?.TrySetResult(true);
    }

    private async Task<ReviewDecision> ReviewCommandAsync(
        TurnRunState turn, ExecutionPermit permit, ulong? generation, WireCommand command,
        CapturedFrame frame, DesktopPixel? anchor, LiveFocusIdentity? baseline, ulong revision,
        bool cancelInBatch, CancellationToken stepCt)
    {
        ReviewDecision blocked = new(ActionReviewStatus.Invalidated);
        if (_desktop.ReviewHost is not { } host || baseline is not { IsValid: true } focus ||
            !DesktopControlEnabled || !ScreenAccessEnabled || _desktop.HasExternalInput)
            return blocked;

        bool OwnsPlanLocked() =>
            ReferenceEquals(_activeTurn, turn) && ReferenceEquals(turn.Permit, permit) &&
            IsCurrentTurn(turn.Epoch, stepCt) && _activeResponseGeneration == generation &&
            !turn.HardRevoked && !turn.YieldRequested && !permit.IsRevoked && !permit.IsYielding;

        if (command.Action is not ConfirmAction pause)
            return default;
        if (frame.Jpeg.Length == 0 || pause.X >= frame.ImageWidth || pause.Y >= frame.ImageHeight)
            return blocked;
        ActionReviewTarget? target;
        try
        {
            target = await host.InspectAsync(command.Action, frame, anchor, focus, stepCt).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (stepCt.IsCancellationRequested)
        {
            return blocked;
        }
        if (target is null)
            return blocked;
        if (cancelInBatch)
            return new(ActionReviewStatus.Cancelled);
        if (generation is null || target.Kind != ReviewActionKind.Pacing || target.Focus != focus ||
            !FocusMatches(focus) || _desktop.HeldInputs.Count != 0)
            return blocked;

        TimeSpan duration = TimeSpan.FromMilliseconds(pause.Milliseconds);
        PendingActionReview pending;
        lock (_turnControlGate)
        {
            if (!OwnsPlanLocked() || turn.Review is not null || permit.Revision != revision || !permit.IsOpen)
                return blocked;
            var review = permit.BeginReview(ActionReviewMode.SoftPacing, focus, target.Point, duration);
            if (review is null)
                return blocked;
            pending = new PendingActionReview(new(review.Id, turn.Epoch, generation, target, duration), command);
            turn.Review = pending;
        }

        Guid id = pending.Prompt.Id;
        var status = ActionReviewStatus.Invalidated;
        bool observedInvalidation = false;
        var elapsed = Stopwatch.StartNew();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stepCt);
        deadline.CancelAfter(duration);
        try
        {
            _telemetry.RecordEvent("action_review.requested", turn.TurnId, new Dictionary<string, object?>
            {
                ["review_id"] = id, ["kind"] = target.Kind.ToString(), ["generation"] = generation
            });
            try
            {
                if (!await host.ShowAsync(pending.Prompt, pending.Respond, deadline.Token).ConfigureAwait(false))
                    return blocked;
                lock (_turnControlGate)
                    pending.Visible = true;

                // Observe drift only for the lifetime of a visible review, never while idle.
                ActionReviewStatus? observedTerminal = null;
                while (!pending.Choice.Task.IsCompleted)
                {
                    deadline.Token.ThrowIfCancellationRequested();
                    if (!FocusMatches(focus) || !DesktopControlEnabled || !ScreenAccessEnabled || _desktop.HasExternalInput)
                    {
                        observedInvalidation = true;
                        observedTerminal = ActionReviewStatus.Invalidated;
                        break;
                    }
                    lock (_turnControlGate)
                    {
                        if (pending.Choice.Task.IsCompleted)
                            break;
                        if (!OwnsPlanLocked() || pending.Invalidated)
                        {
                            observedInvalidation = true;
                            observedTerminal = ActionReviewStatus.Invalidated;
                            break;
                        }
                    }
                    if (permit.EvaluateReview() is { Status: ActionReviewStatus.Expired or ActionReviewStatus.Elapsed } terminal)
                    {
                        observedTerminal = terminal.Status;
                        break;
                    }
                    await Task.WhenAny(pending.Choice.Task, Task.Delay(50, deadline.Token)).ConfigureAwait(false);
                }

                // Never allow a racing Approved callback to overwrite an observed invalidation!
                if (observedInvalidation)
                    status = ActionReviewStatus.Invalidated;
                else if (observedTerminal is { } terminalStatus)
                    status = terminalStatus;
                else if (pending.Choice.Task.IsCompleted)
                    status = await pending.Choice.Task.ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (deadline.IsCancellationRequested)
            {
                status = observedInvalidation || stepCt.IsCancellationRequested
                    ? ActionReviewStatus.Invalidated
                    : ActionReviewStatus.Elapsed;
            }
            finally
            {
                lock (_turnControlGate)
                    pending.Visible = false;
                await host.HideAsync(id).ConfigureAwait(false);
            }

            // Unified post-hide terminal resolution: observed invalidation is irreversible; Cancelled/Invalidated
            // strictly take precedence over Elapsed (even when HideAsync crosses the deadline); Approved/Elapsed
            // must pass live physical/focus checks.
            if (observedInvalidation)
            {
                status = ActionReviewStatus.Invalidated;
            }
            else if (pending.Choice.Task.IsCompletedSuccessfully &&
                pending.Choice.Task.Result is ActionReviewStatus.Cancelled or ActionReviewStatus.Invalidated)
            {
                status = pending.Choice.Task.Result;
            }
            else if (status == ActionReviewStatus.Approved && (deadline.IsCancellationRequested || elapsed.Elapsed >= duration))
            {
                status = stepCt.IsCancellationRequested ? ActionReviewStatus.Invalidated : ActionReviewStatus.Elapsed;
            }

            if (status is ActionReviewStatus.Approved or ActionReviewStatus.Elapsed)
            {
                if (stepCt.IsCancellationRequested || !FocusMatches(focus) || _desktop.HasExternalInput ||
                    !DesktopControlEnabled || !ScreenAccessEnabled ||
                    turn.PhysicalInput?.Conflict(CommandInputScope.MouseButton | CommandInputScope.Keyboard) is not null)
                {
                    status = ActionReviewStatus.Invalidated;
                }
            }

            lock (_turnControlGate)
            {
                if (status is ActionReviewStatus.Approved or ActionReviewStatus.Elapsed &&
                    (!OwnsPlanLocked() || pending.Invalidated || !ReferenceEquals(turn.Review, pending) ||
                     !ReferenceEquals(command, pending.Command) || _focusDriftedDuringVoiceHold ||
                     permit.ActiveBlockers != ExecutionBlocker.PendingApproval))
                {
                    status = ActionReviewStatus.Invalidated;
                }

                // PR #196 R1/R2: Enforce identical live FocusMatches, non-drifted focus, active Review instance,
                // non-invalidated lifecycle flag, and voice-generation ownership on voice continuation outcomes!
                bool fromVoiceFinal = pending.ResolvedFromVoiceFinal &&
                    status is ActionReviewStatus.Cancelled or ActionReviewStatus.Invalidated &&
                    !observedInvalidation &&
                    !pending.Invalidated &&
                    ReferenceEquals(turn.Review, pending) &&
                    Volatile.Read(ref _voiceSessionGeneration) == pending.VoiceGeneration &&
                    !stepCt.IsCancellationRequested &&
                    OwnsPlanLocked() &&
                    FocusMatches(focus) &&
                    !_focusDriftedDuringVoiceHold &&
                    !_desktop.HasExternalInput &&
                    DesktopControlEnabled &&
                    ScreenAccessEnabled &&
                    turn.PhysicalInput?.Conflict(CommandInputScope.MouseButton | CommandInputScope.Keyboard) is null;
                if (status is ActionReviewStatus.Approved or ActionReviewStatus.Cancelled)
                {
                    if (!permit.TryResolveReview(id, turn.Epoch, status == ActionReviewStatus.Approved, focus))
                        status = ActionReviewStatus.Invalidated;
                }
                return new(status, permit.Revision, fromVoiceFinal);
            }
        }
        finally
        {
            lock (_turnControlGate)
            {
                permit.EndReview(id, status is ActionReviewStatus.Elapsed or ActionReviewStatus.Expired
                    ? status : ActionReviewStatus.Invalidated);
            }
            _telemetry.RecordEvent("action_review.resolved", turn.TurnId, new Dictionary<string, object?>
            {
                ["review_id"] = id, ["status"] = status.ToString(), ["duration_ms"] = elapsed.ElapsedMilliseconds
            });
        }
    }

    private void BindReviewVoiceOnset(string? uid)
    {
        if (uid is null)
            return;
        lock (_turnControlGate)
        {
            if (_activeTurn?.Review is not { Visible: true, Invalidated: false } pending)
                return;
            pending.VoiceUid = uid;
            pending.VoiceGeneration = Volatile.Read(ref _voiceSessionGeneration);
            lock (_speculativeGate)
            {
                _voiceUtteranceLedger.Insert(uid, VoiceUtteranceFlags.ReviewBound);
                if (_speechStartReviewIdByUid.Count >= 64)
                    _speechStartReviewIdByUid.Clear();
                _speechStartReviewIdByUid[uid] = pending.Prompt.Id;
            }
        }
    }

    private Guid? ConsumeSpeechStartReviewBinding(string? uid)
    {
        if (string.IsNullOrEmpty(uid))
            return null;
        lock (_speculativeGate)
        {
            if (_speechStartReviewIdByUid.Remove(uid, out Guid id))
                return id;
        }
        return null;
    }

    private void ClearSpeechStartReviewBindings()
    {
        lock (_speculativeGate)
            _speechStartReviewIdByUid.Clear();
    }

    private bool TryHandleReviewFinal(string text, string? uid, SpeechUtteranceMetrics? metrics, long epoch, long voiceGeneration)
    {
        PendingActionReview? pending;
        lock (_turnControlGate)
            pending = _activeTurn?.Review;
        bool bound;
        lock (_speculativeGate)
            bound = _voiceUtteranceLedger.Contains(uid, VoiceUtteranceFlags.ReviewBound);
        if (pending is null && !bound)
            return false;

        var segments = ActiveTurnBargeInGuard.NormalizeSegments(text);
        bool brake = ActiveTurnBargeInGuard.IsStandaloneBrake(segments);
        ActionReviewVoiceMatch voiceMatch = ActionReviewVoiceMatcher.EvaluateFinalTranscript(text);
        bool cancel = voiceMatch.Kind == ActionReviewVoiceOutcomeKind.Cancel;
        ReviewActionKind? intent = voiceMatch.ApprovedActionKind;
        if (!cancel && intent is null)
            return false; // Normal steering revokes this plan before the hold can open.

        // The UI may have won the choice race but still be hiding or rechecking its target.
        // Revoke first: releasing a speech hold must never reopen that outstanding approval.
        if (cancel)
        {
            lock (_turnControlGate)
            {
                if (_activeTurn is { } turn && turn.Epoch == epoch &&
                    Volatile.Read(ref _voiceSessionGeneration) == voiceGeneration)
                {
                    // A yielded review may still be hiding. Route brakes and corrections through
                    // the normal acoustic gate before releasing their hold, never as approvals.
                    if (turn.SteeringInbox.Window is not null && turn.Permit.IsYielding &&
                        (brake || ActiveTurnBargeInGuard.StartsWithBrakeClause(text, segments)))
                        return false;
                    if (ReferenceEquals(turn.Review, pending))
                    {
                        if (pending is not null && !pending.Choice.TrySetResult(ActionReviewStatus.Cancelled))
                            pending.Invalidated = true;
                    }
                }
            }
        }
        ReleaseVoiceHold(uid);
        if (uid is not null)
            MarkUtteranceResolved(uid);
        if (cancel || pending is null)
            return true;
        lock (_turnControlGate)
        {
            if (_activeTurn?.Epoch != epoch || !ReferenceEquals(_activeTurn.Review, pending) ||
                !pending.Visible || pending.Invalidated || Volatile.Read(ref _voiceSessionGeneration) != voiceGeneration)
                return true;
            var kind = pending.Prompt.Target.Kind;
            bool kindMatches = kind == ReviewActionKind.Pacing
                ? intent is not null
                : kind != ReviewActionKind.Payment && intent == kind;
            if (uid is not null && bound && pending.VoiceUid == uid && pending.VoiceGeneration == voiceGeneration &&
                metrics is { TranscriptRepaired: false } heard &&
                double.IsFinite(heard.PeakRms) && heard.PeakRms >= _options.VadActiveTurnMinPeakRms &&
                kindMatches)
                pending.Respond(pending.Prompt.Id, true);
        }
        return true;
    }
}
