namespace Skydive.Core;

public enum ReviewActionKind { Pacing, Send, Delete, Submit, Payment }

public sealed record ActionReviewTarget(
    ReviewActionKind Kind, DesktopPixel Point, LiveFocusIdentity Focus, string App,
    string? ButtonLabel = null, string? ControlIdentity = null);

public sealed record ActionReviewPrompt(
    Guid Id, long TurnEpoch, ulong? ResponseGeneration, ActionReviewTarget Target, TimeSpan Duration);

public interface IActionReviewHost
{
    Task<ActionReviewTarget?> InspectAsync(WireAction action, CapturedFrame frame, DesktopPixel? anchor,
        LiveFocusIdentity focus, CancellationToken ct);
    Task<bool> ShowAsync(ActionReviewPrompt prompt, Action<Guid, bool> respond, CancellationToken ct);
    Task HideAsync(Guid id);
}

internal enum ActionReviewMode { SoftPacing, HardApproval }
internal enum ActionReviewStatus { AwaitingUser, Elapsed, Expired, Approved, Cancelled, Invalidated }

internal sealed record ActionReview(
    Guid Id, long TurnEpoch, ActionReviewMode Mode, LiveFocusIdentity Focus, DesktopPixel Point,
    double DeadlineSeconds, ActionReviewStatus Status)
{
    internal string Summary => Status switch
    {
        ActionReviewStatus.AwaitingUser when Mode == ActionReviewMode.HardApproval => "awaiting explicit user approval",
        ActionReviewStatus.AwaitingUser => "pacing countdown in progress",
        ActionReviewStatus.Elapsed => "status=elapsed (review window finished; inspect fresh screenshot before acting)",
        ActionReviewStatus.Expired => "status=expired (NOT executed; do NOT auto-retry; await fresh user instruction or confirm cancel)",
        ActionReviewStatus.Approved => "status=approved (user approved; no action executed by review)",
        ActionReviewStatus.Cancelled => "status=cancelled_by_user (NOT executed; do NOT auto-retry)",
        _ => "status=invalidated (NOT executed; target or turn changed)"
    };
}

// One tracker per execution plan. Keep review state and the input barrier under the same lock;
// a stale callback must never clear a replacement plan's blocker, even within the same turn.
public sealed partial class ExecutionPermit
{
    private readonly long _turnEpoch;
    private readonly Func<double> _monotonicSeconds;
    private ActionReview? _review;
    private ActionReview? _lastReviewOutcome;
    private Guid _reportedOutcome;
    private ulong _lastReviewChange;

    public ExecutionPermit() : this(0, static () => Environment.TickCount64 / 1000.0) { }

    internal ExecutionPermit(long turnEpoch, Func<double> monotonicSeconds)
    {
        _turnEpoch = turnEpoch;
        _monotonicSeconds = monotonicSeconds;
    }

    internal ActionReview? LatestReviewOutcome { get { lock (_lock) return _lastReviewOutcome; } }

    internal ActionReview? BeginReview(ActionReviewMode mode, LiveFocusIdentity focus, DesktopPixel point, TimeSpan duration)
    {
        if (mode is not (ActionReviewMode.SoftPacing or ActionReviewMode.HardApproval))
            throw new ArgumentOutOfRangeException(nameof(mode));
        if (duration <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(duration));
        if (!focus.IsValid)
            throw new ArgumentException("An external focus target is required.", nameof(focus));

        lock (_lock)
        {
            if (_lifecycle != Lifecycle.Active || _waiters.Count != 0 ||
                (_review is null && (_blockers & ExecutionBlocker.PendingApproval) != 0))
                return null;

            double now = _monotonicSeconds();
            double deadline = now + duration.TotalSeconds;
            if (!double.IsFinite(deadline) || deadline <= now)
                throw new InvalidOperationException("Invalid review deadline.");
            EvaluateReviewLocked(now);
            if (_review is { Status: ActionReviewStatus.AwaitingUser })
                return null;

            _blockers |= ExecutionBlocker.PendingApproval;
            AdvanceRevisionLocked(ExecutionBlocker.PendingApproval);
            _lastReviewChange = _revision;
            return _review = new ActionReview(Guid.NewGuid(), _turnEpoch, mode, focus, point,
                deadline, ActionReviewStatus.AwaitingUser);
        }
    }

    internal ActionReview? EvaluateReview()
    {
        lock (_lock)
            return _review is null ? null : EvaluateReviewLocked(_monotonicSeconds());
    }

    private ActionReview? EvaluateReviewLocked(double now)
    {
        if (_review is not { Status: ActionReviewStatus.AwaitingUser } pending ||
            (double.IsFinite(now) && now < pending.DeadlineSeconds))
            return _review;

        ActionReviewStatus status = pending.Mode == ActionReviewMode.SoftPacing && double.IsFinite(now)
            ? ActionReviewStatus.Elapsed : ActionReviewStatus.Expired;
        _lastReviewOutcome = _review = pending with { Status = status };
        return _review;
    }

    internal (string? Summary, ulong Revision) ObserveReviewForStep()
    {
        lock (_lock)
        {
            if (_lifecycle != Lifecycle.Active)
                return (null, _revision);
            ActionReview? review = _review is null ? null : EvaluateReviewLocked(_monotonicSeconds());
            if (review is null && _lastReviewOutcome is { } outcome && outcome.Id != _reportedOutcome)
                review = outcome;
            if (review is not null && review.Status != ActionReviewStatus.AwaitingUser)
                _reportedOutcome = review.Id;
            // Observing an expired or invalidated hard request cannot double as cancelling it.
            if (_review?.Status == ActionReviewStatus.Elapsed)
                ClearReviewLocked();
            return (review?.Summary, _revision);
        }
    }

    internal bool RequiresFreshReviewObservation(ulong observedRevision)
    {
        lock (_lock)
            return _review is not null || observedRevision < _lastReviewChange;
    }

    internal void EndReview(Guid id, ActionReviewStatus status)
    {
        if (status is not (ActionReviewStatus.Expired or ActionReviewStatus.Elapsed or ActionReviewStatus.Invalidated))
            throw new ArgumentOutOfRangeException(nameof(status));
        lock (_lock)
        {
            if (_review is not { } review || review.Id != id)
                return;
            if (review.Status == ActionReviewStatus.AwaitingUser)
                _lastReviewOutcome = review with { Status = status };
            ClearReviewLocked();
        }
    }

    // This consumes a review, not an authorization to inject input. There is no model approval path.
    internal bool TryResolveReview(Guid expectedId, long expectedEpoch, bool approve, LiveFocusIdentity? liveFocus = null)
    {
        lock (_lock)
        {
            if (_lifecycle != Lifecycle.Active || _review is not { } review ||
                review.Id != expectedId || review.TurnEpoch != expectedEpoch)
                return false;

            // PR #196 R1 P1#3: Explicit user cancel (UI or verified voice Final) won BEFORE HideAsync
            // MUST remain Cancelled even if HideAsync crossed the deadline (never overwrite with Elapsed!).
            if (!approve)
            {
                if (review.Status is ActionReviewStatus.AwaitingUser or ActionReviewStatus.Elapsed or ActionReviewStatus.Expired)
                    _lastReviewOutcome = review with { Status = ActionReviewStatus.Cancelled };
                ClearReviewLocked();
                return true;
            }

            review = EvaluateReviewLocked(_monotonicSeconds())!;
            if (review.Status != ActionReviewStatus.AwaitingUser)
                return false;
            if (liveFocus is not { IsValid: true } focus || !review.Focus.MatchesKeyboard(focus))
            {
                _lastReviewOutcome = _review = review with { Status = ActionReviewStatus.Invalidated };
                return false;
            }

            _lastReviewOutcome = review with { Status = ActionReviewStatus.Approved };
            ClearReviewLocked();
            return true;
        }
    }

    private void ClearReviewLocked()
    {
        _review = null;
        // Named reviews never park a waiter or run queued input on resolution.
        RemoveBlockerLocked(ExecutionBlocker.PendingApproval);
        _lastReviewChange = _revision;
    }

    private void InvalidateReviewLocked()
    {
        if (_review is null)
            return;
        if (EvaluateReviewLocked(_monotonicSeconds()) is { Status: ActionReviewStatus.AwaitingUser } pending)
            _lastReviewOutcome = pending with { Status = ActionReviewStatus.Invalidated };
        ClearReviewLocked();
    }
}
