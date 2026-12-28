using System.Text;

namespace Skydive.Core;

/// <summary>
/// Classifies why a started voice utterance terminated without producing a final transcript so
/// <see cref="AgentSession"/> releases a commit barrier ONLY on confirmed benign local discards
/// and fails closed on ASR/transport failures (aligned 1:1 with macOS PR #120).
/// </summary>
public enum SpeechDiscardReason
{
    ShortBurst,
    FarField,
    Cleared,
    CommitFailed,
    ServerError,
    Disconnected
}

public static class SpeechDiscardReasonExtensions
{
    public static bool AllowsCommitRelease(this SpeechDiscardReason reason) => reason switch
    {
        SpeechDiscardReason.ShortBurst or
        SpeechDiscardReason.FarField or
        SpeechDiscardReason.Cleared => true,
        SpeechDiscardReason.CommitFailed or
        SpeechDiscardReason.ServerError or
        SpeechDiscardReason.Disconnected => false,
        _ => false
    };

    public static string ToWireReason(this SpeechDiscardReason reason) => reason switch
    {
        SpeechDiscardReason.ShortBurst => "short_burst",
        SpeechDiscardReason.FarField => "far_field",
        SpeechDiscardReason.Cleared => "cleared",
        SpeechDiscardReason.CommitFailed => "commit_failed",
        SpeechDiscardReason.ServerError => "server_error",
        SpeechDiscardReason.Disconnected => "disconnected",
        _ => "unknown"
    };
}

/// <summary>
/// Thrown atomically from <see cref="ExecutionPermit.Post"/> / <see cref="ExecutionPermit.CheckDispatch"/>
/// when a commit-risk desktop action encounters a <c>Held</c> or <c>Yielding</c> permit BEFORE any OS
/// input has been dispatched, allowing <see cref="AgentSession"/> to await commit resolution asynchronously
/// and revalidate live focus without blocking any worker thread or input lock (PR #120).
/// </summary>
public sealed class WithheldBeforeDispatchException : Exception
{
    public WithheldBeforeDispatchException(string? message = null)
        : base(message ?? "Input withheld before dispatch while spoken correction is being resolved.") { }
}

/// <summary>
/// Thrown when a multi-step desktop action (multi-click, repeated keypress, multi-chunk text, or chord)
/// is interrupted AFTER at least one OS input event was already dispatched, forbidding blind full-command
/// retry and recording an explicit <see cref="EffectLedgerStatus.DispatchedOutcomeUnknown"/> receipt (PR #120).
/// </summary>
public sealed class PartiallyDispatchedOutcomeUnknownException : Exception
{
    public PartiallyDispatchedOutcomeUnknownException(string detail)
        : base(detail) { }
}

/// <summary>
/// Thrown from <see cref="ExecutionPermit.Post"/> / <see cref="ExecutionPermit.CheckDispatch"/> when the
/// active permit has already been <c>Revoked</c> by an urgent voice brake or hard interrupt (PR #120).
/// </summary>
public sealed class VoiceSupersededInputException : Exception
{
    public VoiceSupersededInputException(string? message = null)
        : base(message ?? "Voice input superseded this operation.") { }
}

public enum VoiceRouteDecisionKind
{
    Ignore,
    Brake,
    Merge,
    Steer
}

public readonly record struct VoiceRouteDecision(VoiceRouteDecisionKind Kind, string? IgnoreReason = null)
{
    public static VoiceRouteDecision Ignore(string reason) => new(VoiceRouteDecisionKind.Ignore, reason);
    public static VoiceRouteDecision Brake => new(VoiceRouteDecisionKind.Brake);
    public static VoiceRouteDecision Merge => new(VoiceRouteDecisionKind.Merge);
    public static VoiceRouteDecision Steer => new(VoiceRouteDecisionKind.Steer);
}

/// <summary>
/// Local acoustic admission and explicit control router for active desktop turns (PR #120).
/// The next normal model round — never a second classifier — resolves the meaning of an accepted follow-up.
/// </summary>
public sealed class VoiceRouter
{
    public ActiveTurnBargeInGuard Policy { get; }

    public VoiceRouter(ActiveTurnBargeInGuard policy)
    {
        Policy = policy ?? throw new ArgumentNullException(nameof(policy));
    }

    public VoiceRouteDecision Route(string? text, SpeechUtteranceMetrics? metrics, bool unacted)
    {
        List<string> segments = ActiveTurnBargeInGuard.NormalizeSegments(text);
        bool brake = ActiveTurnBargeInGuard.IsStandaloneBrake(segments);
        ActiveTurnBargeInDecision guard = Policy.Evaluate(segments, metrics?.PeakRms, isBrake: brake);
        if (!guard.ShouldAllow)
            return VoiceRouteDecision.Ignore(guard.Reason);
        if (brake)
            return VoiceRouteDecision.Brake;
        return unacted ? VoiceRouteDecision.Merge : VoiceRouteDecision.Steer;
    }

    /// <summary>
    /// A partial hypothesis may ONLY revoke active work on a standalone brake passing the base RMS floor;
    /// a matching revised Final can still supply a replacement goal.
    /// </summary>
    public bool ShouldBrakePartial(string? text, SpeechUtteranceMetrics? metrics)
    {
        if (!Policy.AllowsBasePeak(metrics?.PeakRms))
            return false;
        return ActiveTurnBargeInGuard.IsStandaloneBrake(ActiveTurnBargeInGuard.NormalizeSegments(text));
    }
}

public readonly record struct SteeringInboxItem(string Id, string Text);

/// <summary>
/// Provisional cooperative voice-steering inbox (PR #120).
/// Delivery remains tentative in <see cref="InFlight"/> until the exact matching response generation
/// commits in conversation history (<c>CompletedCleanly || IsIncomplete</c>), ensuring consecutive
/// <see cref="TerraResponsesClient"/> rollbacks preserve unacknowledged steering text.
/// </summary>
public sealed class SteeringInbox
{
    private readonly List<SteeringInboxItem> _pending = [];
    private readonly List<SteeringInboxItem> _inFlight = [];
    private readonly HashSet<string> _seen = new(StringComparer.Ordinal);

    public IReadOnlyList<SteeringInboxItem> Pending => _pending;
    public IReadOnlyList<SteeringInboxItem> InFlight => _inFlight;
    public ulong? InFlightGeneration { get; private set; }
    public bool IsEmpty => _pending.Count == 0 && _inFlight.Count == 0;
    public bool HasPending => _pending.Count > 0;
    public bool HasSteered => _seen.Count > 0;

    public bool Enqueue(SteeringInboxItem item)
    {
        if (string.IsNullOrWhiteSpace(item.Id) || string.IsNullOrWhiteSpace(item.Text))
            return false;
        string trimmedText = item.Text.Trim();
        if (!_seen.Add(item.Id))
            return false;
        _pending.Add(new SteeringInboxItem(item.Id, trimmedText));
        return true;
    }

    /// <summary>
    /// Moves any pending items onto <see cref="InFlight"/> (preserving prior unacknowledged items from
    /// rolled-back continuations) and binds them to <paramref name="forGeneration"/>.
    /// </summary>
    public IReadOnlyList<SteeringInboxItem> Deliver(ulong? forGeneration = null)
    {
        if (_pending.Count > 0)
        {
            _inFlight.AddRange(_pending);
            _pending.Clear();
        }
        if (_inFlight.Count == 0)
            return [];
        InFlightGeneration = forGeneration;
        return _inFlight.ToArray();
    }

    /// <summary>
    /// Acknowledges <see cref="InFlight"/> steering strictly when <paramref name="forGeneration"/>
    /// matches <see cref="InFlightGeneration"/> (rejecting untagged <c>null</c> acks when versioned).
    /// </summary>
    public string? Acknowledge(ulong? forGeneration = null)
    {
        if (_inFlight.Count == 0)
            return null;
        if (InFlightGeneration is { } expected)
        {
            if (forGeneration is not { } actual || actual != expected)
                return null;
        }

        string joined = string.Join("\n", _inFlight.Select(static i => i.Text));
        _inFlight.Clear();
        InFlightGeneration = null;
        return joined;
    }
}

public enum EffectLedgerStatus
{
    ConfirmedExecuted,
    Failed,
    CancelledUnexecuted,
    DispatchedOutcomeUnknown
}

public sealed record EffectLedgerEntry(
    string Description,
    bool IsExternalAction,
    bool IsVisualAction,
    EffectLedgerStatus Status);

/// <summary>
/// Structured per-turn action receipt ledger with 4 isolated bounded buckets (PR #120).
/// Confirmed executions and uncertain dispatches are stored independently from cancelled/unexecuted
/// commands so cancelled tails can never evict confirmed or unknown-outcome receipts.
/// </summary>
public sealed class EffectLedger
{
    public const int DefaultMaxEntriesPerBucket = 24;

    private readonly object _gate = new();
    private readonly int _maxEntriesPerBucket;
    private readonly List<EffectLedgerEntry> _confirmed = [];
    private readonly List<EffectLedgerEntry> _unknownOutcome = [];
    private readonly List<EffectLedgerEntry> _failed = [];
    private readonly List<EffectLedgerEntry> _cancelled = [];
    private int _confirmedCount;
    private int _cancelledCount;
    private bool _executingExternalAction;
    private string? _executingExternalDescription;

    public EffectLedger(int maxEntriesPerBucket = DefaultMaxEntriesPerBucket)
    {
        _maxEntriesPerBucket = Math.Max(1, maxEntriesPerBucket);
    }

    public bool ExecutingExternalAction
    {
        get { lock (_gate) return _executingExternalAction; }
        set
        {
            lock (_gate)
            {
                _executingExternalAction = value;
                if (!value)
                    _executingExternalDescription = null;
            }
        }
    }

    public void BeginExecutingExternalAction(string description)
    {
        lock (_gate)
        {
            _executingExternalAction = true;
            _executingExternalDescription = Sanitize(description);
        }
    }

    public void CompleteExecutingExternalAsExecuted(string description)
    {
        lock (_gate)
        {
            _executingExternalAction = false;
            _executingExternalDescription = null;
            _confirmedCount++;
            AppendLocked(_confirmed, new EffectLedgerEntry(Sanitize(description), true, false, EffectLedgerStatus.ConfirmedExecuted));
        }
    }

    public void CompleteExecutingExternalAsFailed(string description)
    {
        lock (_gate)
        {
            _executingExternalAction = false;
            _executingExternalDescription = null;
            AppendLocked(_failed, new EffectLedgerEntry(Sanitize(description), true, false, EffectLedgerStatus.Failed));
        }
    }

    public void CompleteExecutingExternalAsUnknown(string description)
    {
        lock (_gate)
        {
            _executingExternalAction = false;
            _executingExternalDescription = null;
            AppendLocked(_unknownOutcome, new EffectLedgerEntry(Sanitize(description), true, false, EffectLedgerStatus.DispatchedOutcomeUnknown));
        }
    }

    public void EndExecutingExternalAction()
    {
        lock (_gate)
        {
            _executingExternalAction = false;
            _executingExternalDescription = null;
        }
    }

    public void ConvertExecutingExternalToUnknownIfActive()
    {
        lock (_gate)
        {
            if (_executingExternalAction && !string.IsNullOrEmpty(_executingExternalDescription))
            {
                AppendLocked(_unknownOutcome, new EffectLedgerEntry(
                    _executingExternalDescription,
                    IsExternalAction: true,
                    IsVisualAction: false,
                    EffectLedgerStatus.DispatchedOutcomeUnknown));
            }
            _executingExternalAction = false;
            _executingExternalDescription = null;
        }
    }

    public int ConfirmedCount { get { lock (_gate) return _confirmedCount; } }
    public int CancelledCount { get { lock (_gate) return _cancelledCount; } }

    public bool IsEmpty
    {
        get
        {
            lock (_gate)
            {
                return _confirmed.Count == 0 &&
                       _unknownOutcome.Count == 0 &&
                       _failed.Count == 0 &&
                       _cancelled.Count == 0 &&
                       _confirmedCount == 0 &&
                       _cancelledCount == 0;
            }
        }
    }

    /// <summary>
    /// True if any external OS action is currently executing, confirmed executed, or dispatched with unknown outcome.
    /// </summary>
    public bool HasExternalSideEffect
    {
        get
        {
            lock (_gate)
            {
                return _executingExternalAction ||
                       _confirmed.Any(static e => e.IsExternalAction) ||
                       _unknownOutcome.Any(static e => e.IsExternalAction);
            }
        }
    }

    public IReadOnlyList<EffectLedgerEntry> ConfirmedEntries { get { lock (_gate) return _confirmed.ToArray(); } }
    public IReadOnlyList<EffectLedgerEntry> UnknownOutcomeEntries { get { lock (_gate) return _unknownOutcome.ToArray(); } }
    public IReadOnlyList<EffectLedgerEntry> FailedEntries { get { lock (_gate) return _failed.ToArray(); } }
    public IReadOnlyList<EffectLedgerEntry> CancelledEntries { get { lock (_gate) return _cancelled.ToArray(); } }

    public string? InterruptedExternalSummary
    {
        get
        {
            lock (_gate)
            {
                var parts = new List<string>(8);
                var extConfirmed = _confirmed.Where(static e => e.IsExternalAction).Select(static e => e.Description).ToList();
                int startC = Math.Max(0, extConfirmed.Count - 5);
                for (int i = startC; i < extConfirmed.Count; i++)
                    parts.Add(extConfirmed[i]);

                int startU = Math.Max(0, _unknownOutcome.Count - 3);
                for (int i = startU; i < _unknownOutcome.Count; i++)
                    parts.Add($"unknown outcome: {_unknownOutcome[i].Description}");

                return parts.Count == 0 ? null : string.Join(", ", parts);
            }
        }
    }

    public void RecordExecuted(string description, bool isExternalAction, bool isVisualAction)
    {
        lock (_gate)
        {
            _confirmedCount++;
            AppendLocked(_confirmed, new EffectLedgerEntry(Sanitize(description), isExternalAction, isVisualAction, EffectLedgerStatus.ConfirmedExecuted));
        }
    }

    public void RecordFailed(string description, bool isExternalAction, bool isVisualAction)
    {
        lock (_gate)
        {
            AppendLocked(_failed, new EffectLedgerEntry(Sanitize(description), isExternalAction, isVisualAction, EffectLedgerStatus.Failed));
        }
    }

    public void RecordCancelled(string description, bool isExternalAction, bool isVisualAction)
    {
        lock (_gate)
        {
            _cancelledCount++;
            AppendLocked(_cancelled, new EffectLedgerEntry(Sanitize(description), isExternalAction, isVisualAction, EffectLedgerStatus.CancelledUnexecuted));
        }
    }

    public void RecordDispatchedOutcomeUnknown(string description, bool isExternalAction, bool isVisualAction)
    {
        lock (_gate)
        {
            AppendLocked(_unknownOutcome, new EffectLedgerEntry(Sanitize(description), isExternalAction, isVisualAction, EffectLedgerStatus.DispatchedOutcomeUnknown));
        }
    }

    public string BuildSummary()
    {
        lock (_gate)
        {
            var confirmed = TakeLastDescriptions(_confirmed, 8);
            var unknown = TakeLastDescriptions(_unknownOutcome, 6);
            var failed = TakeLastDescriptions(_failed, 6);
            var cancelled = TakeLastDescriptions(_cancelled, 6);

            var parts = new List<string>(4)
            {
                $"Confirmed executed ({_confirmedCount}): {(confirmed.Count == 0 ? "none" : string.Join("; ", confirmed))}"
            };

            if (unknown.Count > 0)
                parts.Add($"Dispatched outcome unknown (inspect fresh screen before acting): {string.Join("; ", unknown)}");

            if (failed.Count > 0)
                parts.Add($"Failed: {string.Join("; ", failed)}");

            if (_cancelledCount > 0)
            {
                string detail = cancelled.Count == 0 ? string.Empty : $" ({string.Join("; ", cancelled)})";
                parts.Add($"Cancelled/unexecuted: {_cancelledCount}{detail}");
            }
            else
            {
                parts.Add("Cancelled/unexecuted: 0");
            }

            return "[EffectLedger] " + string.Join(". ", parts) + ". Only confirmed effects are evidence of execution.";
        }
    }

    private static List<string> TakeLastDescriptions(List<EffectLedgerEntry> bucket, int max)
    {
        int start = Math.Max(0, bucket.Count - max);
        var result = new List<string>(bucket.Count - start);
        for (int i = start; i < bucket.Count; i++)
            result.Add(bucket[i].Description);
        return result;
    }

    private static string Sanitize(string? description)
    {
        if (string.IsNullOrWhiteSpace(description))
            return string.Empty;
        string trimmed = description.Trim();
        return trimmed.Length <= 120 ? trimmed : trimmed[..120];
    }

    private void AppendLocked(List<EffectLedgerEntry> bucket, EffectLedgerEntry entry)
    {
        if (string.IsNullOrEmpty(entry.Description))
            return;
        bucket.Add(entry);
        if (bucket.Count > _maxEntriesPerBucket)
            bucket.RemoveRange(0, bucket.Count - _maxEntriesPerBucket);
    }
}

/// <summary>
/// Atomic execution permit scoped per step/plan via <see cref="AsyncLocal{T}"/> (aligned 1:1 with macOS PR #120).
/// Guarantees mutual exclusion between <see cref="Revoke"/>/<see cref="Hold"/> and synchronous HID posting
/// (<c>SendInput</c>) without ever blocking any thread inside the permit lock: a late <c>Held</c> or <c>Yielding</c>
/// state throws <see cref="WithheldBeforeDispatchException"/> immediately so the async runner suspends cleanly
/// via <see cref="WaitForCommitAsync"/> and revalidates live focus before retrying.
/// Key-up, mouse-up, and <c>ReleaseAllHeldInputsAsync</c> MUST NEVER be gated by this permit.
/// </summary>
public sealed class ExecutionPermit
{
    private enum Phase
    {
        Open,
        Held,
        Yielding,
        Revoked
    }

    private readonly record struct PermitScopeState(ExecutionPermit Permit, ulong? ApprovedRevision);

    private static readonly AsyncLocal<PermitScopeState?> CurrentHolder = new();

    private readonly object _lock = new();
    private Phase _phase = Phase.Open;
    private ulong _revision;
    private readonly List<TaskCompletionSource<bool>> _waiters = [];

    public static ExecutionPermit? Current => CurrentHolder.Value?.Permit;
    public static ulong? CurrentApprovedRevision => CurrentHolder.Value?.ApprovedRevision;

    /// <summary>
    /// Binds <paramref name="permit"/> (and optional session-approved <paramref name="approvedRevision"/>
    /// captured right after focus/permission revalidation) into <see cref="AsyncLocal{T}"/> so EVERY
    /// downstream commit-risk HID DOWN verifies no <c>Held -&gt; Open</c> cycle occurred during UIA/warp setup
    /// (PR #120 Round-2 P1).
    /// </summary>
    public static IDisposable PushCurrent(ExecutionPermit? permit, ulong? approvedRevision = null)
    {
        PermitScopeState? previous = CurrentHolder.Value;
        CurrentHolder.Value = permit is null ? null : new PermitScopeState(permit, approvedRevision);
        return new ScopeReset(previous);
    }

    private sealed class ScopeReset(PermitScopeState? previous) : IDisposable
    {
        private bool _disposed;
        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            CurrentHolder.Value = previous;
        }
    }

    public bool IsOpen { get { lock (_lock) return _phase == Phase.Open; } }
    public bool IsHeld { get { lock (_lock) return _phase == Phase.Held; } }
    public bool IsYielding { get { lock (_lock) return _phase == Phase.Yielding; } }
    public bool IsRevoked { get { lock (_lock) return _phase == Phase.Revoked; } }
    public ulong Revision { get { lock (_lock) return _revision; } }

    public void Hold()
    {
        lock (_lock)
        {
            if (_phase == Phase.Open)
            {
                _phase = Phase.Held;
                _revision++;
            }
        }
    }

    public void Release() => ResumeWaiters(TransitionDetachingWaiters(Phase.Open));
    public void YieldPlan() => ResumeWaiters(TransitionDetachingWaiters(Phase.Yielding));
    public void Revoke() => ResumeWaiters(TransitionDetachingWaiters(Phase.Revoked));

    /// <summary>
    /// Linearized transition helpers called strictly inside <c>AgentSession._turnControlGate</c>
    /// (lock order <c>_turnControlGate -&gt; ExecutionPermit._lock</c>), returning detached waiters to be
    /// resumed OUTSIDE <c>_turnControlGate</c> via <see cref="ResumeWaiters"/> so <c>_voiceHolds</c>
    /// and permit phase can NEVER interleave out of order (PR #120 Round-1 P0 #2).
    /// </summary>
    internal List<TaskCompletionSource<bool>>? ReleaseDetachingWaiters() => TransitionDetachingWaiters(Phase.Open);
    internal List<TaskCompletionSource<bool>>? YieldPlanDetachingWaiters() => TransitionDetachingWaiters(Phase.Yielding);
    internal List<TaskCompletionSource<bool>>? RevokeDetachingWaiters() => TransitionDetachingWaiters(Phase.Revoked);

    internal static void ResumeWaiters(List<TaskCompletionSource<bool>>? waiters)
    {
        if (waiters is null)
            return;
        foreach (var waiter in waiters)
            waiter.TrySetResult(true);
    }

    private List<TaskCompletionSource<bool>>? TransitionDetachingWaiters(Phase next)
    {
        lock (_lock)
        {
            if (_phase == Phase.Revoked)
                return null;
            if (next == Phase.Open && _phase != Phase.Held)
                return null;
            if (_phase == next)
                return null;

            _phase = next;
            _revision++;
            if (_waiters.Count == 0)
                return null;

            var toResume = new List<TaskCompletionSource<bool>>(_waiters);
            _waiters.Clear();
            return toResume;
        }
    }

    /// <summary>
    /// Asynchronously suspends while <see cref="IsHeld"/> is true, waking immediately on
    /// <see cref="Release"/>, <see cref="YieldPlan"/>, <see cref="Revoke"/>, or <paramref name="ct"/> cancellation.
    /// Returns <see langword="true"/> strictly when the permit returned to <see cref="IsOpen"/> without cancellation.
    /// </summary>
    public async Task<bool> WaitForCommitAsync(CancellationToken ct = default)
    {
        while (!ct.IsCancellationRequested)
        {
            TaskCompletionSource<bool>? waiter = null;
            lock (_lock)
            {
                if (_phase == Phase.Open)
                    return !ct.IsCancellationRequested;
                if (_phase != Phase.Held)
                    return false;

                waiter = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                _waiters.Add(waiter);
            }

            using CancellationTokenRegistration reg = ct.Register(() =>
            {
                lock (_lock)
                    _waiters.Remove(waiter);
                waiter.TrySetCanceled(ct);
            });

            try
            {
                await waiter.Task.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return false;
            }
        }

        return false;
    }

    /// <summary>Pre-flight non-blocking permit verification before cursor warp or multi-step setup.</summary>
    public static void CheckDispatch(bool commit) => Post(commit, static () => { });

    /// <summary>
    /// Executes synchronous HID dispatch <paramref name="body"/> strictly under the current permit lock
    /// (never pacing sleeps, UIA, or waits). If <see cref="Current"/> is <c>null</c>, runs unconditionally.
    /// When <paramref name="expectedRevision"/> is supplied on a commit-risk dispatch and the permit revision
    /// changed (e.g. a <c>Held -&gt; Open</c> cycle with possible focus drift occurred mid-operation), throws
    /// <see cref="WithheldBeforeDispatchException"/> so the caller revalidates live focus (or marks Unknown
    /// if a prefix was already dispatched) (PR #120 Round-1 P1 #8).
    /// </summary>
    public static void Post(bool commit, Action body, ulong? expectedRevision = null)
    {
        ArgumentNullException.ThrowIfNull(body);
        PermitScopeState? scope = CurrentHolder.Value;
        if (scope is null)
        {
            body();
            return;
        }

        ulong? effectiveExpected = expectedRevision ?? scope.Value.ApprovedRevision;
        scope.Value.Permit.ExecuteLocked(commit, body, effectiveExpected);
    }

    public void ExecuteLocked(bool commit, Action body, ulong? expectedRevision = null)
    {
        ArgumentNullException.ThrowIfNull(body);
        lock (_lock)
        {
            switch (_phase)
            {
                case Phase.Open:
                    if (commit && expectedRevision is { } expected && _revision != expected)
                        throw new WithheldBeforeDispatchException("ExecutionPermit revision changed during multi-step operation; focus must be revalidated.");
                    body();
                    break;
                case Phase.Held:
                case Phase.Yielding:
                    if (commit)
                        throw new WithheldBeforeDispatchException();
                    body();
                    break;
                case Phase.Revoked:
                    throw new VoiceSupersededInputException();
            }
        }
    }
}
