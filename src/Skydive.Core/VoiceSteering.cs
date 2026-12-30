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
/// when an interactive action encounters a blocker BEFORE any OS
/// input has been dispatched, allowing <see cref="AgentSession"/> to await commit resolution asynchronously
/// and revalidate live focus without blocking any worker thread or input lock (PR #120).
/// </summary>
public sealed class WithheldBeforeDispatchException : Exception
{
    public bool CommitRisk { get; }
    public string? Reason { get; }

    public WithheldBeforeDispatchException(string? message = null, bool commitRisk = false, string? reason = null)
        : base(message ?? "Input withheld before dispatch; recheck the execution permit and focus.")
    {
        CommitRisk = commitRisk;
        Reason = reason;
    }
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

internal enum SteeringFragment { Complete, Incomplete, Redirect }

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
    private static readonly string[] ChineseLeadIns =
    [
        "然后", "并且", "而且", "顺便", "接着", "另外", "还有", "但是", "不过", "再",
        "帮我", "给我", "改一下", "改成", "换成", "如果", "把", "先", "给"
    ];
    private static readonly string[] ChineseVerbs = ["打开", "启动", "切到", "发", "发送", "查", "找", "搜", "写", "点"];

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

    internal static SteeringFragment ClassifySteering(string text)
    {
        var words = ActiveTurnBargeInGuard.NormalizeSegments(text);
        if (words.Count == 0)
            return SteeringFragment.Complete;
        if (ActiveTurnBargeInGuard.StartsWithBrakeClause(text, words))
            return SteeringFragment.Redirect;

        if (text.EndsWith('…') || text.EndsWith("...", StringComparison.Ordinal) || EndsInLeadIn(words, words.Count))
            return SteeringFragment.Incomplete;

        if (words[^1] is "open" or "launch" or "send" or "check" or "search" or "click" or "type" or "message")
            return words.Count == 1 || EndsInLeadIn(words, words.Count - 1)
                ? SteeringFragment.Incomplete : SteeringFragment.Complete;

        string compact = string.Concat(words);
        foreach (string verb in ChineseVerbs)
        {
            if (!compact.EndsWith(verb, StringComparison.Ordinal))
                continue;
            string before = compact[..^verb.Length];
            if (before is "" or "请" or "麻烦" or "麻烦你" ||
                ChineseLeadIns.Any(prefix => before.EndsWith(prefix, StringComparison.Ordinal)))
                return SteeringFragment.Incomplete;
        }
        return SteeringFragment.Complete;
    }

    private static bool EndsInLeadIn(List<string> words, int count) =>
        words[count - 1] is "and" or "then" or "also" or "but" or "so" or "or" or "because" or "if" or
            "to" or "for" or "with" or "please" ||
        count > 1 && (words[count - 2], words[count - 1]) is ("help", "me") or ("can" or "could", "you")
            or ("give", "it") or ("tell", "him" or "her") ||
        ChineseLeadIns.Any(suffix => words[count - 1].EndsWith(suffix, StringComparison.Ordinal));
}

public readonly record struct SteeringInboxItem(
    string Id,
    string Text,
    string? AdmissionHeader = null,
    Func<string?>? EphemeralAmbientProvider = null);

/// <summary>
/// Provisional cooperative voice-steering inbox (PR #120).
/// Delivery remains tentative in <see cref="InFlight"/> until the exact matching response generation
/// commits in conversation history (<c>CompletedCleanly || IsIncomplete</c>), ensuring consecutive
/// <see cref="TerraResponsesClient"/> rollbacks preserve unacknowledged steering text.
/// </summary>
public sealed class SteeringInbox
{
    internal sealed class CoalesceWindow(double startedAt, Func<bool> stillValid)
    {
        private const int WindowMs = 650;
        public double Deadline { get; } = startedAt + WindowMs / 1000.0;
        public Func<bool> StillValid { get; } = stillValid;
        public int Count { get; set; } = 1;
        public TaskCompletionSource Ready { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task WaitAsync(double now, CancellationToken ct)
        {
            double remainingMs = Math.Clamp(Math.Ceiling((Deadline - now) * 1000), 0, WindowMs);
            try
            {
                await Ready.Task.WaitAsync(TimeSpan.FromMilliseconds(remainingMs), ct).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                Ready.TrySetResult();
            }
        }
    }

    internal CoalesceWindow? Window { get; private set; }
    private readonly List<SteeringInboxItem> _pending = [];
    private readonly List<SteeringInboxItem> _inFlight = [];
    private readonly HashSet<string> _seen = new(StringComparer.Ordinal);

    public IReadOnlyList<SteeringInboxItem> Pending => _pending;
    public IReadOnlyList<SteeringInboxItem> InFlight => _inFlight;
    public ulong? InFlightGeneration { get; private set; }
    public bool IsEmpty => _pending.Count == 0 && _inFlight.Count == 0;
    public bool HasPending => _pending.Count > 0;
    public bool HasSteered => _seen.Count > 0;

    public bool Enqueue(SteeringInboxItem item) => Enqueue(item, SteeringFragment.Complete, 0, null);

    internal bool Enqueue(SteeringInboxItem item, SteeringFragment kind, double now, Func<bool>? deferredEntryValid)
    {
        if (string.IsNullOrWhiteSpace(item.Id) || string.IsNullOrWhiteSpace(item.Text))
            return false;
        if (!_seen.Add(item.Id))
            return false;

        item = item with { Text = item.Text.Trim() };
        // Cancellation of the old response may take longer than the window. Check the
        // absolute deadline even if the turn runner hasn't started waiting yet.
        if (Window is { } previous && now >= previous.Deadline)
            previous.Ready.TrySetResult();
        if (Window is { } group && !group.Ready.Task.IsCompleted)
        {
            // Only the undelivered tail is mutable. A redirect replaces it; prior in-flight work
            // still belongs to its own response generation and can survive a model rollback.
            if (kind != SteeringFragment.Redirect)
            {
                SteeringInboxItem prev = _pending[^1];
                item = item with
                {
                    Text = PersistentVoiceClient.JoinContinuationSegments([prev.Text, item.Text]),
                    AdmissionHeader = item.AdmissionHeader ?? prev.AdmissionHeader,
                    EphemeralAmbientProvider = item.EphemeralAmbientProvider ?? prev.EphemeralAmbientProvider
                };
                group.Count++;
            }
            _pending[^1] = item;
            if (kind != SteeringFragment.Incomplete || group.Count >= 3)
                group.Ready.TrySetResult();
        }
        else
        {
            _pending.Add(item);
            if (kind == SteeringFragment.Incomplete && deferredEntryValid is not null)
                Window = new CoalesceWindow(now, deferredEntryValid);
        }
        return true;
    }

    /// <summary>
    /// Moves any pending items onto <see cref="InFlight"/> (preserving prior unacknowledged items from
    /// rolled-back continuations) and binds them to <paramref name="forGeneration"/>.
    /// </summary>
    public IReadOnlyList<SteeringInboxItem> Deliver(ulong? forGeneration = null)
    {
        Window = null;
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
    /// Rebinds the already-in-flight steering batch to <paramref name="newGeneration"/> when a rolled-back
    /// zero-action incomplete step replays the same request, without absorbing newly arrived pending items.
    /// </summary>
    public void RebindInFlightGeneration(ulong? newGeneration)
    {
        if (_inFlight.Count > 0)
            InFlightGeneration = newGeneration;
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
    // Dedicated external-only tails (5 confirmed, 3 unknown) so 24+ overlay strokes can never evict OS receipts (Codex R1 P2 #5).
    private readonly List<string> _recentExternalConfirmed = [];
    private readonly List<string> _recentExternalUnknown = [];
    private int _confirmedCount;
    private int _cancelledCount;
    private bool _hasAnyConfirmedExternal;
    private bool _hasAnyUnknownExternal;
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

    private static void AppendBoundedStringLocked(List<string> list, string value, int maxCount)
    {
        list.Add(value);
        if (list.Count > maxCount)
            list.RemoveAt(0);
    }

    public void CompleteExecutingExternalAsExecuted(string description)
    {
        lock (_gate)
        {
            string clean = Sanitize(description);
            _executingExternalAction = false;
            _executingExternalDescription = null;
            _confirmedCount++;
            _hasAnyConfirmedExternal = true;
            AppendBoundedStringLocked(_recentExternalConfirmed, clean, 5);
            AppendLocked(_confirmed, new EffectLedgerEntry(clean, true, false, EffectLedgerStatus.ConfirmedExecuted));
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
            string clean = Sanitize(description);
            _executingExternalAction = false;
            _executingExternalDescription = null;
            _hasAnyUnknownExternal = true;
            AppendBoundedStringLocked(_recentExternalUnknown, clean, 3);
            AppendLocked(_unknownOutcome, new EffectLedgerEntry(clean, true, false, EffectLedgerStatus.DispatchedOutcomeUnknown));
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
                _hasAnyUnknownExternal = true;
                AppendBoundedStringLocked(_recentExternalUnknown, _executingExternalDescription, 3);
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
    /// Used for no-replay safety guards (interrupt prewarm invalidation, steering/barge-in safety).
    /// </summary>
    public bool HasExternalSideEffect
    {
        get
        {
            lock (_gate)
            {
                return _executingExternalAction ||
                       _hasAnyConfirmedExternal ||
                       _hasAnyUnknownExternal ||
                       _confirmed.Any(static e => e.IsExternalAction) ||
                       _unknownOutcome.Any(static e => e.IsExternalAction);
            }
        }
    }

    /// <summary>
    /// True ONLY when at least one external OS action has verified confirmed execution AND zero external
    /// OS actions ended with an unknown/partial outcome (survives bounded 24-entry bucket eviction, macOS PR #185).
    /// </summary>
    public bool HasConfirmedExternalExecution
    {
        get
        {
            lock (_gate)
            {
                return _hasAnyConfirmedExternal && !_hasAnyUnknownExternal;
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
                var sections = new List<string>(2);
                if (_recentExternalConfirmed.Count > 0)
                    sections.Add($"confirmed: {string.Join(", ", _recentExternalConfirmed)}");
                if (_recentExternalUnknown.Count > 0)
                    sections.Add($"unknown outcome: {string.Join(", ", _recentExternalUnknown)}");
                return sections.Count == 0 ? null : string.Join("; ", sections);
            }
        }
    }

    public void RecordExecuted(string description, bool isExternalAction, bool isVisualAction)
    {
        lock (_gate)
        {
            string clean = Sanitize(description);
            _confirmedCount++;
            if (isExternalAction)
            {
                _hasAnyConfirmedExternal = true;
                AppendBoundedStringLocked(_recentExternalConfirmed, clean, 5);
            }
            AppendLocked(_confirmed, new EffectLedgerEntry(clean, isExternalAction, isVisualAction, EffectLedgerStatus.ConfirmedExecuted));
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
            string clean = Sanitize(description);
            if (isExternalAction)
            {
                _hasAnyUnknownExternal = true;
                AppendBoundedStringLocked(_recentExternalUnknown, clean, 3);
            }
            AppendLocked(_unknownOutcome, new EffectLedgerEntry(clean, isExternalAction, isVisualAction, EffectLedgerStatus.DispatchedOutcomeUnknown));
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

[Flags]
public enum ExecutionBlocker
{
    None = 0,
    VoiceCorrection = 1,
    PhysicalYield = 2,
    PendingApproval = 4
}

/// <summary>
/// An execution plan can yield or be revoked independently of temporary input blockers.
/// Only synchronous HID posting belongs inside the permit lock. Never gate key-up or mouse-up.
/// </summary>
public sealed partial class ExecutionPermit
{
    private enum Lifecycle
    {
        Active,
        Yielding,
        Revoked
    }

    private const ExecutionBlocker InteractiveBlockers = ExecutionBlocker.PhysicalYield | ExecutionBlocker.PendingApproval;
    private sealed record PermitScopeState(ExecutionPermit Permit, ulong? ApprovedRevision,
        LiveFocusIdentity? GuardedFocus, ActionReviewTarget? ApprovedTarget,
        PhysicalInputGate? PhysicalInput, CommandInputScope InputScope)
    {
        public bool HasPostedInput { get; set; }
    }

    private static readonly AsyncLocal<PermitScopeState?> CurrentHolder = new();

    private readonly object _lock = new();
    private Lifecycle _lifecycle;
    private ExecutionBlocker _blockers;
    private ulong _revision;
    private ulong _lastInteractiveRevision;
    private readonly List<TaskCompletionSource<bool>> _waiters = [];

    public static ExecutionPermit? Current => CurrentHolder.Value?.Permit;
    public static ulong? CurrentApprovedRevision => CurrentHolder.Value?.ApprovedRevision;
    public static LiveFocusIdentity? CurrentGuardedFocus => CurrentHolder.Value?.GuardedFocus;
    public static ActionReviewTarget? CurrentApprovedTarget => CurrentHolder.Value?.ApprovedTarget;
    public static bool HasPostedInput => CurrentHolder.Value?.HasPostedInput == true;

    /// <summary>
    /// Binds <paramref name="permit"/> (and optional session-approved <paramref name="approvedRevision"/>
    /// captured right after focus/permission revalidation) into <see cref="AsyncLocal{T}"/> so EVERY
    /// downstream HID post verifies that no relevant pause/resume cycle occurred during setup.
    /// </summary>
    public static IDisposable PushCurrent(ExecutionPermit? permit, ulong? approvedRevision = null,
        LiveFocusIdentity? guardedFocus = null, ActionReviewTarget? approvedTarget = null,
        PhysicalInputGate? physicalInput = null, CommandInputScope inputScope = CommandInputScope.Passive)
    {
        PermitScopeState? previous = CurrentHolder.Value;
        CurrentHolder.Value = permit is null ? null : new PermitScopeState(permit, approvedRevision, guardedFocus,
            approvedTarget, physicalInput, inputScope);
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

    public bool IsOpen { get { lock (_lock) return _lifecycle == Lifecycle.Active && _blockers == ExecutionBlocker.None; } }
    public bool IsHeld { get { lock (_lock) return _lifecycle == Lifecycle.Active && _blockers != ExecutionBlocker.None; } }
    public bool IsYielding { get { lock (_lock) return _lifecycle == Lifecycle.Yielding; } }
    public bool IsRevoked { get { lock (_lock) return _lifecycle == Lifecycle.Revoked; } }
    public ExecutionBlocker ActiveBlockers { get { lock (_lock) return _blockers; } }
    public ulong Revision { get { lock (_lock) return _revision; } }

    public bool BlocksDispatch(bool commit)
    {
        lock (_lock)
            return BlocksDispatchLocked(commit);
    }

    private bool BlocksDispatchLocked(bool commit) =>
        _lifecycle == Lifecycle.Revoked || (_blockers & InteractiveBlockers) != 0 ||
        (commit && (_lifecycle == Lifecycle.Yielding || (_blockers & ExecutionBlocker.VoiceCorrection) != 0));

    public void Hold() => AddBlocker(ExecutionBlocker.VoiceCorrection);
    public void Release() => RemoveBlocker(ExecutionBlocker.VoiceCorrection);
    public void YieldPlan() => ResumeWaiters(YieldPlanDetachingWaiters());
    public void Revoke() => ResumeWaiters(RevokeDetachingWaiters());

    public void AddBlocker(ExecutionBlocker blocker)
    {
        ValidateBlocker(blocker);
        lock (_lock)
        {
            if (_lifecycle == Lifecycle.Revoked || (_blockers & blocker) != 0)
                return;
            _blockers |= blocker;
            AdvanceRevisionLocked(blocker);
        }
    }

    public void RemoveBlocker(ExecutionBlocker blocker) => ResumeWaiters(RemoveBlockerDetachingWaiters(blocker));

    private static void ValidateBlocker(ExecutionBlocker blocker)
    {
        if (blocker is not (ExecutionBlocker.VoiceCorrection or ExecutionBlocker.PhysicalYield or ExecutionBlocker.PendingApproval))
            throw new ArgumentOutOfRangeException(nameof(blocker), "Change one execution blocker at a time.");
    }

    private void AdvanceRevisionLocked(ExecutionBlocker blocker, bool invalidateInteractive = false)
    {
        _revision++;
        if (invalidateInteractive || (blocker & InteractiveBlockers) != 0)
            _lastInteractiveRevision = _revision;
    }

    /// <summary>
    /// Linearized transition helpers called strictly inside <c>AgentSession._turnControlGate</c>
    /// (lock order <c>_turnControlGate -&gt; ExecutionPermit._lock</c>), returning detached waiters to be
    /// resumed OUTSIDE <c>_turnControlGate</c> via <see cref="ResumeWaiters"/> so <c>_voiceHolds</c>
    /// and permit phase can NEVER interleave out of order (PR #120 Round-1 P0 #2).
    /// </summary>
    internal List<TaskCompletionSource<bool>>? ReleaseDetachingWaiters(bool invalidateInteractive = false) =>
        RemoveBlockerDetachingWaiters(ExecutionBlocker.VoiceCorrection, invalidateInteractive);

    internal List<TaskCompletionSource<bool>>? RemoveBlockerDetachingWaiters(ExecutionBlocker blocker, bool invalidateInteractive = false)
    {
        ValidateBlocker(blocker);
        lock (_lock)
        {
            if ((_blockers & blocker) == 0 || (blocker == ExecutionBlocker.PendingApproval && _review is not null))
            {
                if (invalidateInteractive && _lifecycle == Lifecycle.Active)
                {
                    _revision++;
                    _lastInteractiveRevision = _revision;
                }
                return null;
            }
            return RemoveBlockerLocked(blocker, invalidateInteractive);
        }
    }

    private List<TaskCompletionSource<bool>>? RemoveBlockerLocked(ExecutionBlocker blocker, bool invalidateInteractive = false)
    {
        _blockers &= ~blocker;
        AdvanceRevisionLocked(blocker, invalidateInteractive);
        // Non-commit waiters may now run even when voice correction is still active.
        return DetachWaitersLocked();
    }

    internal List<TaskCompletionSource<bool>>? YieldPlanDetachingWaiters() => TransitionDetachingWaiters(Lifecycle.Yielding);
    internal List<TaskCompletionSource<bool>>? RevokeDetachingWaiters() => TransitionDetachingWaiters(Lifecycle.Revoked);

    internal static void ResumeWaiters(List<TaskCompletionSource<bool>>? waiters)
    {
        if (waiters is null)
            return;
        foreach (var waiter in waiters)
            waiter.TrySetResult(true);
    }

    private List<TaskCompletionSource<bool>>? TransitionDetachingWaiters(Lifecycle next)
    {
        lock (_lock)
        {
            if (_lifecycle == Lifecycle.Revoked || _lifecycle == next)
                return null;

            InvalidateReviewLocked();
            _lifecycle = next;
            if (next == Lifecycle.Revoked)
                _blockers = ExecutionBlocker.None;
            _revision++;
            return DetachWaitersLocked();
        }
    }

    private List<TaskCompletionSource<bool>>? DetachWaitersLocked()
    {
        if (_waiters.Count == 0)
            return null;
        var toResume = new List<TaskCompletionSource<bool>>(_waiters);
        _waiters.Clear();
        return toResume;
    }

    public Task<bool> WaitForCommitAsync(CancellationToken ct = default) => WaitForDispatchAsync(commit: true, ct);

    public async Task<bool> WaitForDispatchAsync(bool commit, CancellationToken ct = default)
    {
        while (!ct.IsCancellationRequested)
        {
            TaskCompletionSource<bool>? waiter = null;
            lock (_lock)
            {
                // A named review requires a new observation, never an automatic replay of queued input.
                if (_lifecycle != Lifecycle.Active || _review is not null)
                    return false;
                if (!BlocksDispatchLocked(commit))
                    return !ct.IsCancellationRequested;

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

    /// <summary>Each PushCurrent scope represents one command. Never retry an already posted prefix.</summary>
    public static uint PostInput(bool commit, Func<uint> post, ulong? expectedRevision = null)
    {
        uint sent = 0;
        Post(commit, () => sent = post(), expectedRevision);
        if (sent != 0 && CurrentHolder.Value is { } scope)
            scope.HasPostedInput = true;
        return sent;
    }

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

        ulong? effectiveExpected = expectedRevision ?? scope.ApprovedRevision;
        try
        {
            scope.Permit.ExecuteLocked(commit, body, effectiveExpected);
        }
        catch (Exception ex) when (scope.HasPostedInput && ex is WithheldBeforeDispatchException or VoiceSupersededInputException)
        {
            throw new PartiallyDispatchedOutcomeUnknownException("Input interrupted after part of the command was dispatched.");
        }
    }

    public void ExecuteLocked(bool commit, Action body, ulong? expectedRevision = null)
    {
        ArgumentNullException.ThrowIfNull(body);
        lock (_lock)
        {
            if (_lifecycle == Lifecycle.Revoked)
                throw new VoiceSupersededInputException();
            if (CurrentHolder.Value is { PhysicalInput: { } input } scope)
            {
                if (input.StopRequested)
                    throw new VoiceSupersededInputException("User stopped input.");
                if (input.Conflict(scope.InputScope, beforePost: true) is { } postConflict)
                {
                    string reason = input.HasPendingPresentation ? "pending_presentation" : postConflict.Reason;
                    throw new WithheldBeforeDispatchException("Physical input conflicts with this action.", commit, reason);
                }
            }
            if (CurrentApprovedTarget is { } approved &&
                (_lastReviewOutcome is not { Status: ActionReviewStatus.Approved, Mode: ActionReviewMode.HardApproval } claim ||
                 approved.Focus != claim.Focus || approved.Point != claim.Point || expectedRevision != _lastReviewChange ||
                 !(_monotonicSeconds() < claim.DeadlineSeconds)))
                throw new VoiceSupersededInputException("Approval expired or no longer matches this command.");
            if (BlocksDispatchLocked(commit))
                throw new WithheldBeforeDispatchException(commitRisk: commit);
            // A full pause/resume invalidates even non-commit setup; voice-only cycles do not.
            if (expectedRevision is { } expected && (commit ? expected != _revision : expected < _lastInteractiveRevision))
                throw new WithheldBeforeDispatchException("Execution permit changed during setup; revalidate focus.", commit);
            body();
        }
    }
}
