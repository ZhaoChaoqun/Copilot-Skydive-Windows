using System.Diagnostics;

namespace Skydive.Core;

public sealed partial class AgentSession
{
    private sealed class PendingActionReview(ActionReviewPrompt prompt, WireCommand command)
    {
        public ActionReviewPrompt Prompt { get; } = prompt;
        public WireCommand Command { get; } = command;
        public TaskCompletionSource<ActionReviewStatus> Choice { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool Visible { get; set; }
        public bool Invalidated { get; set; }
        public string? VoiceUid { get; set; }
        public long VoiceGeneration { get; set; }

        public void Respond(Guid id, bool approve)
        {
            if (id == Prompt.Id)
                Choice.TrySetResult(approve ? ActionReviewStatus.Approved : ActionReviewStatus.Cancelled);
        }
    }

    private readonly record struct ReviewDecision(ActionReviewStatus? Status, ActionReviewTarget? Target = null, ulong Revision = 0);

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
            _activeTurn?.Permit.InvalidateApprovedDispatch();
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

        bool pacing = command.Action is ConfirmAction;
        if (command.Action is ConfirmAction at &&
            (frame.Jpeg.Length == 0 || at.X >= frame.ImageWidth || at.Y >= frame.ImageHeight))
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
            return pacing ? blocked : default;
        if (cancelInBatch)
            return new(ActionReviewStatus.Cancelled);
        if (generation is null || pacing != (target.Kind == ReviewActionKind.Pacing) || target.Focus != focus ||
            (command.Action is ClickAction && string.IsNullOrWhiteSpace(target.ControlIdentity)) ||
            !FocusMatches(focus) || _desktop.HeldInputs.Count != 0 ||
            command.Action is HoldAction or PressKeysAction { Repeat: > 1 })
            return blocked;

        TimeSpan duration = command.Action is ConfirmAction pause
            ? TimeSpan.FromMilliseconds(pause.Milliseconds) : TimeSpan.FromSeconds(15);
        PendingActionReview pending;
        lock (_turnControlGate)
        {
            if (!OwnsPlanLocked() || turn.Review is not null || permit.Revision != revision || !permit.IsOpen)
                return blocked;
            var mode = pacing ? ActionReviewMode.SoftPacing : ActionReviewMode.HardApproval;
            var review = permit.BeginReview(mode, focus, target.Point, duration);
            if (review is null)
                return blocked;
            pending = new PendingActionReview(new(review.Id, turn.Epoch, generation, target, duration), command);
            turn.Review = pending;
        }

        Guid id = pending.Prompt.Id;
        var status = ActionReviewStatus.Invalidated;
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
                while (!pending.Choice.Task.IsCompleted)
                {
                    deadline.Token.ThrowIfCancellationRequested();
                    if (!FocusMatches(focus) || !DesktopControlEnabled || !ScreenAccessEnabled || _desktop.HasExternalInput)
                        return blocked;
                    lock (_turnControlGate)
                        if (!OwnsPlanLocked() || pending.Invalidated)
                            return blocked;
                    if (permit.EvaluateReview() is { Status: ActionReviewStatus.Expired or ActionReviewStatus.Elapsed } terminal)
                    {
                        status = terminal.Status;
                        return new(status);
                    }
                    await Task.WhenAny(pending.Choice.Task, Task.Delay(50, deadline.Token)).ConfigureAwait(false);
                }
                status = await pending.Choice.Task.ConfigureAwait(false);
            }
            finally
            {
                lock (_turnControlGate)
                    pending.Visible = false;
                await host.HideAsync(id).ConfigureAwait(false);
            }

            if (status == ActionReviewStatus.Approved && !pacing &&
                await host.InspectAsync(command.Action, frame, anchor, focus, deadline.Token).ConfigureAwait(false) != target)
                status = ActionReviewStatus.Invalidated;

            if (deadline.IsCancellationRequested || elapsed.Elapsed >= duration)
                status = stepCt.IsCancellationRequested ? ActionReviewStatus.Invalidated :
                    pacing ? ActionReviewStatus.Elapsed : ActionReviewStatus.Expired;

            if (!FocusMatches(focus) || _desktop.HasExternalInput || !DesktopControlEnabled || !ScreenAccessEnabled ||
                turn.PhysicalInput?.Conflict(PhysicalInputGate.Classify(command.Action)) is not null)
                status = ActionReviewStatus.Invalidated;
            lock (_turnControlGate)
            {
                if (!OwnsPlanLocked() || pending.Invalidated || !ReferenceEquals(turn.Review, pending) ||
                    !ReferenceEquals(command, pending.Command) || _focusDriftedDuringVoiceHold ||
                    permit.ActiveBlockers != ExecutionBlocker.PendingApproval)
                    status = ActionReviewStatus.Invalidated;

                if (status is ActionReviewStatus.Approved or ActionReviewStatus.Cancelled)
                {
                    if (!permit.TryResolveReview(id, turn.Epoch, status == ActionReviewStatus.Approved, focus))
                        status = ActionReviewStatus.Invalidated;
                }
                return new(status, status == ActionReviewStatus.Approved && !pacing ? target : null, permit.Revision);
            }
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested)
        {
            status = stepCt.IsCancellationRequested ? ActionReviewStatus.Invalidated :
                pacing ? ActionReviewStatus.Elapsed : ActionReviewStatus.Expired;
            return new(status);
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
                _voiceUtteranceLedger.Insert(uid, VoiceUtteranceFlags.ReviewBound);
        }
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
        string compact = string.Concat(segments);
        bool brake = ActiveTurnBargeInGuard.IsStandaloneBrake(segments);
        bool cancel = brake ||
            compact.Contains("不要", StringComparison.Ordinal) || compact.Contains("别发", StringComparison.Ordinal) ||
            compact.Contains("取消", StringComparison.Ordinal) || compact.Contains("算了", StringComparison.Ordinal) ||
            segments.Any(word => word is "not" or "dont" or "cancel" or "stop" or "never" or "no");
        string phrase = segments.Any(s => s.Any(char.IsAsciiLetter)) ? string.Join(' ', segments) : compact;
        ReviewActionKind? intent = phrase switch
        {
            "确认发送" or "确认发" or "发送吧" or "发吧" or "同意发送" or "confirm send" or "send it" or "yes send it" => ReviewActionKind.Send,
            "确认删除" or "删除吧" or "同意删除" or "confirm delete" or "delete it" or "yes delete it" => ReviewActionKind.Delete,
            "确认提交" or "confirm submit" => ReviewActionKind.Submit,
            "确认" or "确认执行" or "批准" or "同意执行" or "approve" or "confirm" or "go ahead" or "yes confirm" => ReviewActionKind.Pacing,
            _ => null
        };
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
                        turn.Permit.InvalidateApprovedDispatch();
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
            if (uid is not null && bound && pending.VoiceUid == uid && pending.VoiceGeneration == voiceGeneration &&
                metrics is { TranscriptRepaired: false } heard &&
                double.IsFinite(heard.PeakRms) && heard.PeakRms >= _options.VadActiveTurnMinPeakRms &&
                kind != ReviewActionKind.Payment && intent == kind)
                pending.Respond(pending.Prompt.Id, true);
        }
        return true;
    }
}
