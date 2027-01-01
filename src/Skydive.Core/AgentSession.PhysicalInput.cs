using System.Text.Json;

namespace Skydive.Core;

public sealed partial class AgentSession
{
    private void OnPhysicalInput(TurnRunState turn, PhysicalInputGate input)
    {
        if (input.StopRequested)
        {
            if (turn.Epoch == TurnEpoch && !turn.Permit.IsRevoked)
                _ = InterruptScopedAsync("double_escape", turn.Epoch);
            return;
        }
        TryYieldToPhysicalInput(turn, dismissIdleCursor: true);
    }

    private bool TryYieldToPhysicalInput(TurnRunState turn, CommandInputScope demand = CommandInputScope.Passive,
        bool dismissIdleCursor = false)
    {
        if (turn.PhysicalInput is not { } input)
            return false;

        var held = PhysicalInputGate.HeldScope(_desktop.HeldInputs);
        if (dismissIdleCursor && input.Current is null && held == CommandInputScope.Passive)
            return false; // Leading modifiers of an app shortcut are checked at dispatch, not while planning.
        List<TaskCompletionSource<bool>>? waiters = null;
        TaskCompletionSource<bool>? holdWaiter = null;
        CancellationTokenSource? toCancel = null;
        Guid? promoted = null;
        long? dismiss = null;
        PhysicalYieldFence? conflict;
        lock (_turnControlGate)
        {
            if (!ReferenceEquals(_activeTurn, turn) || turn.Epoch != TurnEpoch || !turn.AcceptingSteering ||
                turn.HardRevoked || turn.Permit.IsRevoked || turn.Cts.IsCancellationRequested)
                return false;
            if (turn.PhysicalYield is not null)
                return true;

            var reviewDemand = turn.Review is not null || turn.Permit.ActiveBlockers.HasFlag(ExecutionBlocker.PendingApproval)
                ? CommandInputScope.MouseButton | CommandInputScope.Keyboard
                : CommandInputScope.Passive;
            conflict = input.Conflict(demand | turn.InputDemand | held | reviewDemand);
            if (conflict is null)
            {
                if (dismissIdleCursor && input.Current?.Scope is PhysicalInputScope.Pointer or PhysicalInputScope.Click)
                    dismiss = _desktop.CursorSession?.SuspendForUserInput(turn.Epoch);
                if (input.Current?.Scope is PhysicalInputScope.Click or PhysicalInputScope.Keyboard)
                    holdWaiter = DetachContinuationHoldWaiterLocked(turn);
            }
            else
            {
                turn.PhysicalYield = conflict;
                turn.InputDemand = CommandInputScope.Passive;
                holdWaiter = DetachContinuationHoldWaiterLocked(turn);
                if (turn.Review is not null || turn.Permit.ActiveBlockers.HasFlag(ExecutionBlocker.PendingApproval))
                {
                    // External activity during local approval invalidates the request. A fresh picture
                    // must not turn a cancelled or expired review into a new execution opportunity.
                    turn.HardRevoked = true;
                    turn.AcceptingSteering = false;
                    turn.InterruptReason = "review.invalidated";
                    waiters = turn.Permit.RevokeDetachingWaiters();
                    toCancel = turn.Cts;
                }
                else
                {
                    turn.Permit.AddBlocker(ExecutionBlocker.PhysicalYield);
                    waiters = turn.Permit.YieldPlanDetachingWaiters();
                    if (!turn.YieldRequested)
                    {
                        turn.YieldRequested = true;
                        turn.YieldingResponseGeneration ??= _activeResponseGeneration;
                        _activeResponseGeneration = null;
                        toCancel = turn.StepCts;
                    }
                }
                dismiss = _desktop.CursorSession?.SuspendForUserInput(turn.Epoch);
                // The turn runner joins this release before recapture or before admitting a replacement.
                turn.PhysicalRelease = Task.Run(SafeReleaseAllHeldInputsAsync);
            }
        }
        if (dismiss is { } epoch)
            _overlay.DismissCursorsForEpoch(epoch);
        if (conflict is null)
        {
            holdWaiter?.TrySetResult(true);
            return false;
        }

        ExecutionPermit.ResumeWaiters(waiters);
        holdWaiter?.TrySetResult(true);
        TryCancel(toCancel);
        if (promoted is { } id)
            _ = _model.CancelPromotedSpeculativeResponseAsync(id);
        _telemetry.RecordEvent("input.physical_yield", turn.TurnId, new Dictionary<string, object?>
        {
            ["scope"] = conflict.Scope.ToString().ToLowerInvariant(),
            ["revision"] = conflict.Revision,
            ["reason"] = conflict.Reason ?? string.Empty
        });
        return true;
    }

    private void CheckHandoffAccess(TurnRunState turn, PhysicalInputGate input, CancellationToken ct, long? expectedScreenAccessRevision = null)
    {
        ct.ThrowIfCancellationRequested();
        if (!IsCurrentTurn(turn.Epoch, ct) || IsTurnHardRevoked(turn))
            throw new OperationCanceledException(ct);
        bool screenOk = expectedScreenAccessRevision is { } rev ? IsScreenAccessStillValid(rev) : ScreenAccessEnabled;
        if (!screenOk || !DesktopControlEnabled ||
            !ReferenceEquals(input, _desktop.PhysicalInput) || _desktop.HasExternalInput || _desktop.HeldInputs.Count != 0)
            throw new AssistantException("无法核对用户接管后的桌面状态，操作已停止。");
    }

    private bool StageInputPicture(TurnRunState turn, ModelTurnRequest request, ulong? generation,
        PhysicalYieldFence? handoff, CapturedFrame? activeFrame, double? nextLivePictureTime, CancellationToken ct)
    {
        if (turn.PhysicalInput is not { } input)
            return true;
        if (handoff is not null)
        {
            CheckHandoffAccess(turn, input, ct);
            if (generation is null || !request.IsContinuation || request.Images.Count != 1 ||
                !ReferenceEquals(request.Images[0].Jpeg, activeFrame?.Jpeg))
                throw new AssistantException("无法将接管后的新画面绑定到下一轮请求，操作已停止。");
        }
        else if (generation is null || nextLivePictureTime is null || request.Images.Count == 0)
        {
            return true;
        }

        lock (_turnControlGate)
        {
            if (!ReferenceEquals(turn, _activeTurn) || turn.HardRevoked || turn.YieldRequested ||
                _activeResponseGeneration != generation || ct.IsCancellationRequested)
                return false;
            if (handoff is not null)
                return input.TryStagePicture(handoff.Revision, activeFrame?.CapturedAtMonotonic, generation.Value);

            // A non-competing turn can retire a fence only with its actual outbound live frame.
            if (input.Current is { } seen)
                input.TryStagePicture(seen.Revision, nextLivePictureTime, generation.Value);
            return true;
        }
    }

    private async Task<(CapturedFrame Frame, PhysicalYieldFence Fence, long ScreenAccessRevision)> CaptureForHandoffAsync(
        TurnRunState turn, PhysicalInputGate input, CancellationToken ct)
    {
        UpdateSnapshotIf(() => IsCurrentTurn(turn.Epoch, ct), s => s with
        {
            State = AgentSessionState.Executing,
            StatusText = "Paused · Waiting for you",
            HeldInputs = _desktop.HeldInputs.ToArray()
        });

        int attempts = 0;
        while (true)
        {
            CheckHandoffAccess(turn, input, ct);
            var fence = input.Current ?? throw new AssistantException("用户输入状态已失效，操作已停止。");
            int wait = input.WaitMilliseconds();
            if (wait > 0)
            {
                await Task.Delay(wait, ct).ConfigureAwait(false);
                // WH_*_LL runs before async key state is updated. Never reconcile a just-arrived DOWN.
                if (input.Current?.Revision == fence.Revision)
                    _desktop.ReconcilePhysicalHolds();
                continue;
            }

            if (!TryReadScreenAccessRevision(out long captureAccessRev))
                throw new AssistantException("无法核对用户接管后的桌面状态，操作已停止。");
            CapturedFrame? frame = null;
            try
            {
                frame = await _desktop.CaptureAfterInputAsync(ct).ConfigureAwait(false);
            }
            catch (HandoffCaptureUnavailableException ex)
            {
                _telemetry.RecordEvent("input.handoff_capture_unavailable", turn.TurnId, new Dictionary<string, object?>
                {
                    ["reason"] = ex.Message, ["revision"] = fence.Revision
                });
            }
            CheckHandoffAccess(turn, input, ct, captureAccessRev);
            if (frame is { Jpeg.Length: > 0, ImageWidth: > 0, ImageHeight: > 0, IsZoomed: false } &&
                input.IsFreshPicture(fence.Revision, frame.CapturedAtMonotonic))
                return (frame, fence, captureAccessRev);

            // Further human activity is not a capture-provider failure.
            if (input.Current?.Revision == fence.Revision && ++attempts >= 24)
                throw new AssistantException("无法获取用户操作后的新画面，已安全暂停。");
            await Task.Delay(25, ct).ConfigureAwait(false);
        }
    }

    private string HandoffNotice(TurnRunState turn, PhysicalYieldFence fence, double? capturedAt, bool includesVoice,
        string? uncommittedRequest)
    {
        string goal;
        lock (_memoryGate)
            goal = _activeTurnUserPrompt ?? string.Empty;
        string goalText = uncommittedRequest is not null
            ? $"Original user request:\n{uncommittedRequest}"
            : $"Active goal (context only): \"{SkydiveWireProtocol.SanitizeGoalContext(goal, maxLength: 320)}\"";
        // [EffectLedger] is rendered once in the unified Tier-2 TurnHeader (no duplicate injection here).
        return $"[User input interruption] NACK user-input scope={fence.Scope.ToString().ToLowerInvariant()} revision={fence.Revision} " +
            FormattableString.Invariant($"since={fence.Since:F6} latest={fence.PictureRequiredAfter:F6} picture={capturedAt:F6}\n") +
            goalText + "\n" +
            "The user took control. The previous plan was stopped and all held input released. Re-evaluate the attached fresh screen. " +
            "Do not replay the previous sequence, repeat a submission, or assume an unknown effect succeeded. " +
            "If the user finished the task, stop.";
    }
}
