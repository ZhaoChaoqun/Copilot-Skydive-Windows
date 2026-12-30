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
    public int PostedEvents { get; init; }
    public int DeliveredUtf16Units { get; init; }

    public PartiallyDispatchedOutcomeUnknownException(string detail, int postedEvents = 0, int deliveredUtf16Units = 0)
        : base(detail)
    {
        PostedEvents = Math.Max(0, postedEvents);
        DeliveredUtf16Units = Math.Max(0, deliveredUtf16Units);
    }
}

/// <summary>
/// Thread-safe, per-logical-command Win32 event &amp; UTF-16 delivery counter scoped via <see cref="AsyncLocal{T}"/>
/// so nested helpers (such as Search focus+clear+text) accumulate into the single logical command's receipt
/// while emergency/virtual input teardown never contaminates another command.
/// </summary>
public sealed class CommandDispatchCounter
{
    private static readonly AsyncLocal<CommandDispatchCounter?> CurrentHolder = new();
    private int _postedEvents;
    private int _deliveredUtf16Units;

    public static CommandDispatchCounter? Current => CurrentHolder.Value;

    public int PostedEvents => Volatile.Read(ref _postedEvents);
    public int DeliveredUtf16Units => Volatile.Read(ref _deliveredUtf16Units);
    public bool HasDispatchedOutput => PostedEvents > 0 || DeliveredUtf16Units > 0;

    public void AddPostedEvents(int count)
    {
        if (count > 0)
            Interlocked.Add(ref _postedEvents, count);
    }

    public void AddDeliveredUtf16Units(int count)
    {
        if (count > 0)
            Interlocked.Add(ref _deliveredUtf16Units, count);
    }

    public static IDisposable BeginScope(CommandDispatchCounter counter)
    {
        ArgumentNullException.ThrowIfNull(counter);
        CommandDispatchCounter? previous = CurrentHolder.Value;
        CurrentHolder.Value = counter;
        return new ScopeRestore(previous);
    }

    public static (CommandDispatchCounter Counter, IDisposable? Scope) EnterOrReuseScope()
    {
        if (CurrentHolder.Value is { } existing)
            return (existing, null);
        var created = new CommandDispatchCounter();
        return (created, BeginScope(created));
    }

    /// <summary>Temporarily hides any active command counter (e.g. emergency release or virtual cursor warp).</summary>
    public static IDisposable SuppressScope()
    {
        CommandDispatchCounter? previous = CurrentHolder.Value;
        CurrentHolder.Value = null;
        return new ScopeRestore(previous);
    }

    private sealed class ScopeRestore(CommandDispatchCounter? previous) : IDisposable
    {
        private bool _disposed;
        public void Dispose()
        {
            if (_disposed)
                return;
            _disposed = true;
            CurrentHolder.Value = previous;
        }
    }
}

/// <summary>Original-Skydive-aligned 4-state command execution status (macOS PR #189).</summary>
public enum CommandExecutionStatus
{
    Succeeded,
    Failed,
    Skipped,
    Interrupted
}

/// <summary>
/// Per-command execution receipt tracking exact dispatched OS events and delivered UTF-16 units
/// across the 4 canonical execution states (macOS PR #189).
/// </summary>
public sealed record CommandReceipt
{
    public string CommandId { get; }
    public string Kind { get; }
    public CommandExecutionStatus Status { get; }
    public int PostedEvents { get; }
    public int DeliveredUtf16Units { get; }
    public string? Detail { get; }
    public bool IsExternalAction { get; }
    public bool IsVisualAction { get; }

    public CommandReceipt(
        string commandId,
        string kind,
        CommandExecutionStatus status,
        int postedEvents = 0,
        int deliveredUtf16Units = 0,
        string? detail = null,
        bool isExternalAction = true,
        bool isVisualAction = false)
    {
        CommandId = commandId ?? string.Empty;
        Kind = kind ?? string.Empty;
        Status = status;
        PostedEvents = Math.Max(0, postedEvents);
        DeliveredUtf16Units = Math.Max(0, deliveredUtf16Units);
        Detail = detail;
        IsExternalAction = isExternalAction;
        IsVisualAction = isVisualAction;
    }

    public bool HasDispatchedOutput => PostedEvents > 0 || DeliveredUtf16Units > 0;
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
    public string? Acknowledge(ulong? forGeneration = null) =>
        Acknowledge(forGeneration, out _);

    public string? Acknowledge(ulong? forGeneration, out string? lastUtteranceId)
    {
        lastUtteranceId = null;
        if (_inFlight.Count == 0)
            return null;
        if (InFlightGeneration is { } expected)
        {
            if (forGeneration is not { } actual || actual != expected)
                return null;
        }

        string joined = string.Join("\n", _inFlight.Select(static i => i.Text));
        for (int i = _inFlight.Count - 1; i >= 0; i--)
        {
            if (!string.IsNullOrEmpty(_inFlight[i].Id))
            {
                lastUtteranceId = _inFlight[i].Id;
                break;
            }
        }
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
    public const string ContinuationLedgerNote =
        "Earlier commands may already have taken effect. Use this picture to decide what to do next.";
    public const string InterruptedHonestNote =
        "Earlier commands may already have taken effect. Use this picture to decide what to do next. Do not repeat those actions blindly.";

    private readonly object _gate = new();
    private readonly int _maxEntriesPerBucket;
    private readonly List<CommandReceipt> _receipts = [];
    private int _nextCommandSequence = 1;
    // Dedicated external-only tails (5 confirmed, 3 unknown) so 24+ overlay strokes can never evict OS receipts (Codex R1 P2 #5).
    private readonly List<string> _recentExternalConfirmed = [];
    private readonly List<string> _recentExternalUnknown = [];
    private int _confirmedCount;
    private int _cancelledCount;
    private long _revision;
    private bool _hasAnyConfirmedExternal;
    private bool _hasAnyUnknownExternal;
    private bool _hasAnyDispatchedInterrupted;
    private bool _executingExternalAction;
    private string? _executingExternalDescription;
    private string? _executingCommandId;
    private CommandDispatchCounter? _executingCounter;
    private readonly HashSet<string> _settledInterruptedCommandIds = new(StringComparer.Ordinal);
    private readonly Queue<string> _settledInterruptedOrder = new();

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
                {
                    _executingExternalDescription = null;
                    _executingCommandId = null;
                    _executingCounter = null;
                }
            }
        }
    }

    public string BeginExecutingExternalAction(string description, CommandDispatchCounter? counter = null, string? existingCommandId = null)
    {
        lock (_gate)
        {
            string cmdId;
            if (!string.IsNullOrWhiteSpace(existingCommandId))
            {
                cmdId = existingCommandId.Trim();
                // Keep sequence ahead if a pre-dispatch EndExecutingExternalAction rewound this ID!
                if (string.Equals(cmdId, $"#{_nextCommandSequence}", StringComparison.Ordinal))
                    _nextCommandSequence++;
            }
            else
            {
                cmdId = $"#{_nextCommandSequence++}";
            }
            _executingExternalAction = true;
            _executingExternalDescription = Sanitize(description);
            _executingCommandId = cmdId;
            _executingCounter = counter;
            return cmdId;
        }
    }

    private void TrackSettledInterruptedCommandIdLocked(string? cmdId)
    {
        if (string.IsNullOrWhiteSpace(cmdId))
            return;
        if (_settledInterruptedCommandIds.Add(cmdId))
        {
            _settledInterruptedOrder.Enqueue(cmdId);
            while (_settledInterruptedOrder.Count > 64)
                _settledInterruptedCommandIds.Remove(_settledInterruptedOrder.Dequeue());
        }
    }

    private static void AppendBoundedStringLocked(List<string> list, string value, int maxCount)
    {
        list.Add(value);
        if (list.Count > maxCount)
            list.RemoveAt(0);
    }

    /// <summary>
    /// Settles the active external command as <see cref="CommandExecutionStatus.Succeeded"/>.
    /// Returns <see langword="false"/> if the command was ALREADY settled as <see cref="CommandExecutionStatus.Interrupted"/>
    /// (monotonically merging any late ungated UP event counts while preserving <see cref="CommandExecutionStatus.Interrupted"/>).
    /// </summary>
    public bool CompleteExecutingExternalAsExecuted(
        string description,
        int postedEvents = 0,
        int deliveredUtf16Units = 0,
        string? detail = null,
        string? expectedCommandId = null)
    {
        lock (_gate)
        {
            bool matchesActive = expectedCommandId is null ||
                                 string.Equals(_executingCommandId, expectedCommandId, StringComparison.Ordinal);
            int effPosted = Math.Max(Math.Max(0, postedEvents), matchesActive ? (_executingCounter?.PostedEvents ?? 0) : 0);
            int effUnits = Math.Max(Math.Max(0, deliveredUtf16Units), matchesActive ? (_executingCounter?.DeliveredUtf16Units ?? 0) : 0);

            // Single-settlement per logical command ID (Codex R1 P1#3 + P2#4): if an interrupt already settled
            // this command as Interrupted, merge any late ungated UP counts monotonically while keeping Interrupted!
            if (expectedCommandId is not null && _settledInterruptedCommandIds.Contains(expectedCommandId))
            {
                MergeInterruptedCountsLocked(expectedCommandId, effPosted, effUnits);
                return false;
            }
            string? cmdId = expectedCommandId ?? _executingCommandId;
            if (matchesActive)
            {
                _executingExternalAction = false;
                _executingExternalDescription = null;
                _executingCommandId = null;
                _executingCounter = null;
            }
            RecordReceiptLocked(cmdId, description, CommandExecutionStatus.Succeeded, effPosted, effUnits, detail,
                isExternalAction: true, isVisualAction: false);
            return true;
        }
    }

    public bool CompleteExecutingExternalAsFailed(
        string description,
        string? detail = null,
        string? expectedCommandId = null,
        int postedEvents = 0,
        int deliveredUtf16Units = 0)
    {
        lock (_gate)
        {
            bool matchesActive = expectedCommandId is null ||
                                 string.Equals(_executingCommandId, expectedCommandId, StringComparison.Ordinal);
            // Snapshot counter BEFORE clearing _executingCounter, and ONLY when expectedCommandId matches
            // the currently executing command so a late failure for command A can NEVER steal command B's counter!
            int effPosted = Math.Max(Math.Max(0, postedEvents), matchesActive ? (_executingCounter?.PostedEvents ?? 0) : 0);
            int effUnits = Math.Max(Math.Max(0, deliveredUtf16Units), matchesActive ? (_executingCounter?.DeliveredUtf16Units ?? 0) : 0);
            if (expectedCommandId is not null && _settledInterruptedCommandIds.Contains(expectedCommandId))
            {
                MergeInterruptedCountsLocked(expectedCommandId, effPosted, effUnits);
                return false;
            }
            string? cmdId = expectedCommandId ?? _executingCommandId;
            if (matchesActive)
            {
                _executingExternalAction = false;
                _executingExternalDescription = null;
                _executingCommandId = null;
                _executingCounter = null;
            }
            CommandReceipt? settled = RecordReceiptLocked(cmdId, description, CommandExecutionStatus.Failed, effPosted, effUnits, detail,
                isExternalAction: true, isVisualAction: false);
            if (settled is { Status: CommandExecutionStatus.Interrupted })
                TrackSettledInterruptedCommandIdLocked(settled.CommandId);
            return true;
        }
    }

    public void CompleteExecutingExternalAsUnknown(
        string description,
        int postedEvents = 0,
        int deliveredUtf16Units = 0,
        string? detail = null,
        string? expectedCommandId = null)
    {
        lock (_gate)
        {
            bool matchesActive = expectedCommandId is null ||
                                 string.Equals(_executingCommandId, expectedCommandId, StringComparison.Ordinal);
            int effPosted = Math.Max(Math.Max(0, postedEvents), matchesActive ? (_executingCounter?.PostedEvents ?? 0) : 0);
            int effUnits = Math.Max(Math.Max(0, deliveredUtf16Units), matchesActive ? (_executingCounter?.DeliveredUtf16Units ?? 0) : 0);
            if (expectedCommandId is not null && _settledInterruptedCommandIds.Contains(expectedCommandId))
            {
                MergeInterruptedCountsLocked(expectedCommandId, effPosted, effUnits);
                return;
            }
            string? cmdId = expectedCommandId ?? _executingCommandId;
            if (matchesActive)
            {
                _executingExternalAction = false;
                _executingExternalDescription = null;
                _executingCommandId = null;
                _executingCounter = null;
            }
            CommandReceipt? settled = RecordReceiptLocked(cmdId, description, CommandExecutionStatus.Interrupted, effPosted, effUnits, detail,
                isExternalAction: true, isVisualAction: false);
            TrackSettledInterruptedCommandIdLocked(settled?.CommandId ?? cmdId);
        }
    }

    public void EndExecutingExternalAction()
    {
        lock (_gate)
        {
            // Codex R1 P2#6: If yielding/retrying BEFORE any receipt was recorded for this reserved ID,
            // rewind the unused sequence number so subsequent receipts never skip #1!
            if (_executingCommandId is not null &&
                _nextCommandSequence > 1 &&
                string.Equals(_executingCommandId, $"#{_nextCommandSequence - 1}", StringComparison.Ordinal))
            {
                _nextCommandSequence--;
            }
            _executingExternalAction = false;
            _executingExternalDescription = null;
            _executingCommandId = null;
            _executingCounter = null;
        }
    }

    private void MergeInterruptedCountsLocked(string commandId, int postedEvents, int deliveredUtf16Units)
    {
        for (int i = _receipts.Count - 1; i >= 0; i--)
        {
            CommandReceipt existing = _receipts[i];
            if (existing.Status == CommandExecutionStatus.Interrupted &&
                string.Equals(existing.CommandId, commandId, StringComparison.Ordinal))
            {
                int mergedPosted = Math.Max(existing.PostedEvents, postedEvents);
                int mergedUnits = Math.Max(existing.DeliveredUtf16Units, deliveredUtf16Units);
                if (mergedPosted != existing.PostedEvents || mergedUnits != existing.DeliveredUtf16Units)
                {
                    var updated = new CommandReceipt(
                        existing.CommandId,
                        existing.Kind,
                        CommandExecutionStatus.Interrupted,
                        mergedPosted,
                        mergedUnits,
                        existing.Detail,
                        existing.IsExternalAction,
                        existing.IsVisualAction);
                    _receipts[i] = updated;
                    _revision++;
                    if (updated.HasDispatchedOutput)
                        _hasAnyDispatchedInterrupted = true;
                }
                return;
            }
        }
        if (postedEvents > 0 || deliveredUtf16Units > 0)
            _hasAnyDispatchedInterrupted = true;
    }

    public void ConvertExecutingExternalToUnknownIfActive(
        int postedEvents = 0,
        int deliveredUtf16Units = 0,
        string? detail = null)
    {
        lock (_gate)
        {
            if (_executingExternalAction && !string.IsNullOrEmpty(_executingExternalDescription))
            {
                int effPosted = Math.Max(postedEvents, _executingCounter?.PostedEvents ?? 0);
                int effUnits = Math.Max(deliveredUtf16Units, _executingCounter?.DeliveredUtf16Units ?? 0);
                string desc = _executingExternalDescription;
                string? cmdId = _executingCommandId;
                _executingExternalAction = false;
                _executingExternalDescription = null;
                _executingCommandId = null;
                _executingCounter = null;
                CommandReceipt? settled = RecordReceiptLocked(cmdId, desc, CommandExecutionStatus.Interrupted, effPosted, effUnits, detail,
                    isExternalAction: true, isVisualAction: false);
                TrackSettledInterruptedCommandIdLocked(settled?.CommandId ?? cmdId);
                return;
            }
            _executingExternalAction = false;
            _executingExternalDescription = null;
            _executingCommandId = null;
            _executingCounter = null;
        }
    }

    public int ConfirmedCount { get { lock (_gate) return _confirmedCount; } }
    public int CancelledCount { get { lock (_gate) return _cancelledCount; } }
    public long Revision { get { lock (_gate) return _revision; } }

    public IReadOnlyList<CommandReceipt> Receipts { get { lock (_gate) return _receipts.ToArray(); } }

    public bool IsEmpty
    {
        get
        {
            lock (_gate)
                return _receipts.Count == 0 && _confirmedCount == 0 && _cancelledCount == 0;
        }
    }

    /// <summary>
    /// True if any external OS action is currently executing, confirmed succeeded, or interrupted/unknown.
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
                       _receipts.Any(static r => r.IsExternalAction &&
                           (r.Status == CommandExecutionStatus.Succeeded ||
                            (r.Status == CommandExecutionStatus.Interrupted && r.HasDispatchedOutput)));
            }
        }
    }

    /// <summary>
    /// True ONLY when at least one external OS action has verified confirmed execution AND zero external
    /// OS actions ended with an unknown/partial outcome (survives bounded 24-entry bucket eviction, macOS PR #185/#189).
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

    public IReadOnlyList<EffectLedgerEntry> ConfirmedEntries => ProjectEntries(CommandExecutionStatus.Succeeded, EffectLedgerStatus.ConfirmedExecuted);
    public IReadOnlyList<EffectLedgerEntry> UnknownOutcomeEntries => ProjectEntries(CommandExecutionStatus.Interrupted, EffectLedgerStatus.DispatchedOutcomeUnknown);
    public IReadOnlyList<EffectLedgerEntry> FailedEntries => ProjectEntries(CommandExecutionStatus.Failed, EffectLedgerStatus.Failed);
    public IReadOnlyList<EffectLedgerEntry> CancelledEntries => ProjectEntries(CommandExecutionStatus.Skipped, EffectLedgerStatus.CancelledUnexecuted);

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

    public CommandReceipt? RecordReceipt(
        string kind,
        CommandExecutionStatus status,
        int postedEvents = 0,
        int deliveredUtf16Units = 0,
        string? detail = null,
        bool isExternalAction = true,
        bool isVisualAction = false,
        string? commandId = null)
    {
        lock (_gate)
        {
            return RecordReceiptLocked(commandId, kind, status, postedEvents, deliveredUtf16Units, detail, isExternalAction, isVisualAction);
        }
    }

    public void Record(CommandReceipt receipt)
    {
        ArgumentNullException.ThrowIfNull(receipt);
        lock (_gate)
        {
            _ = RecordReceiptLocked(receipt.CommandId, receipt.Kind, receipt.Status, receipt.PostedEvents,
                receipt.DeliveredUtf16Units, receipt.Detail, receipt.IsExternalAction, receipt.IsVisualAction);
        }
    }

    public void RecordExecuted(
        string description,
        bool isExternalAction,
        bool isVisualAction,
        int postedEvents = 0,
        int deliveredUtf16Units = 0,
        string? detail = null)
    {
        lock (_gate)
        {
            _ = RecordReceiptLocked(null, description, CommandExecutionStatus.Succeeded, postedEvents, deliveredUtf16Units,
                detail, isExternalAction, isVisualAction);
        }
    }

    public void RecordFailed(string description, bool isExternalAction, bool isVisualAction, string? detail = null)
    {
        lock (_gate)
        {
            _ = RecordReceiptLocked(null, description, CommandExecutionStatus.Failed, 0, 0, detail, isExternalAction, isVisualAction);
        }
    }

    public void RecordCancelled(string description, bool isExternalAction, bool isVisualAction, string? detail = null)
    {
        lock (_gate)
        {
            _ = RecordReceiptLocked(null, description, CommandExecutionStatus.Skipped, 0, 0, detail, isExternalAction, isVisualAction);
        }
    }

    public void RecordDispatchedOutcomeUnknown(
        string description,
        bool isExternalAction,
        bool isVisualAction,
        int postedEvents = 0,
        int deliveredUtf16Units = 0,
        string? detail = null)
    {
        lock (_gate)
        {
            _ = RecordReceiptLocked(null, description, CommandExecutionStatus.Interrupted, postedEvents, deliveredUtf16Units,
                detail, isExternalAction, isVisualAction);
        }
    }

    /// <summary>
    /// Crisp chronological renderer formatting per-command 4-state receipts and appending
    /// <see cref="InterruptedHonestNote"/> whenever any interrupted receipt dispatched OS events or UTF-16 units.
    /// </summary>
    public string RenderCommandReceiptsSummary()
    {
        lock (_gate)
        {
            if (_receipts.Count == 0)
                return string.Empty;
            var lines = new List<string>(_receipts.Count + 1);
            bool anyDispatchedInterrupted = _hasAnyDispatchedInterrupted;
            foreach (var r in _receipts)
            {
                lines.Add(FormatReceiptLine(r));
                if (r.Status == CommandExecutionStatus.Interrupted && r.HasDispatchedOutput)
                    anyDispatchedInterrupted = true;
            }
            if (anyDispatchedInterrupted)
                lines.Add(InterruptedHonestNote);
            return string.Join("\n", lines);
        }
    }

    /// <summary>
    /// Production Tier-2 <c>[EffectLedger]</c> block rendered on continuation, post-stop, and post-redirect
    /// turns so the planner always sees exact 4-state receipts and honest continuation guidance.
    /// </summary>
    public string? RenderTier2CommandLedgerBlock()
    {
        string body = RenderCommandReceiptsSummary();
        if (body.Length == 0)
            return null;
        if (body.Contains(ContinuationLedgerNote, StringComparison.Ordinal))
            return $"[EffectLedger]\n{body}";
        return $"[EffectLedger]\n{body}\n{ContinuationLedgerNote}";
    }

    public string BuildSummary()
    {
        lock (_gate)
        {
            var confirmed = TakeLastKindsLocked(CommandExecutionStatus.Succeeded, 8);
            var unknown = TakeLastKindsLocked(CommandExecutionStatus.Interrupted, 6);
            var failed = TakeLastKindsLocked(CommandExecutionStatus.Failed, 6);
            var cancelled = TakeLastKindsLocked(CommandExecutionStatus.Skipped, 6);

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

    private List<string> TakeLastKindsLocked(CommandExecutionStatus status, int max)
    {
        var matching = new List<string>();
        for (int i = 0; i < _receipts.Count; i++)
        {
            if (_receipts[i].Status == status)
                matching.Add(_receipts[i].Kind);
        }
        if (matching.Count <= max)
            return matching;
        return matching.GetRange(matching.Count - max, max);
    }

    private static string FormatReceiptLine(CommandReceipt r)
    {
        var meta = new List<string>(3);
        if (r.PostedEvents > 0)
            meta.Add($"{r.PostedEvents} {(r.PostedEvents == 1 ? "event" : "events")}");
        if (r.DeliveredUtf16Units > 0)
            meta.Add($"delivered {r.DeliveredUtf16Units} utf16 {(r.DeliveredUtf16Units == 1 ? "unit" : "units")}");
        if (!string.IsNullOrEmpty(r.Detail))
            meta.Add(r.Detail);
        string suffix = meta.Count == 0 ? string.Empty : $" ({string.Join(", ", meta)})";
        string statusText = r.Status switch
        {
            CommandExecutionStatus.Succeeded => "succeeded",
            CommandExecutionStatus.Failed => "failed",
            CommandExecutionStatus.Skipped => "skipped",
            CommandExecutionStatus.Interrupted => "interrupted",
            _ => "failed"
        };
        return $"{r.CommandId} {r.Kind} -> {statusText}{suffix}";
    }

    private IReadOnlyList<EffectLedgerEntry> ProjectEntries(CommandExecutionStatus status, EffectLedgerStatus legacyStatus)
    {
        lock (_gate)
        {
            var list = new List<EffectLedgerEntry>();
            foreach (var r in _receipts)
            {
                if (r.Status == status)
                    list.Add(new EffectLedgerEntry(r.Kind, r.IsExternalAction, r.IsVisualAction, legacyStatus));
            }
            return list;
        }
    }

    private CommandReceipt? RecordReceiptLocked(
        string? commandId,
        string kind,
        CommandExecutionStatus status,
        int postedEvents,
        int deliveredUtf16Units,
        string? detail,
        bool isExternalAction,
        bool isVisualAction)
    {
        string cleanKind = Sanitize(kind);
        if (cleanKind.Length == 0)
            return null;

        string? cleanId = string.IsNullOrWhiteSpace(commandId) ? null : commandId.Trim();
        string resolvedId;
        if (cleanId is not null)
        {
            resolvedId = cleanId;
            // Codex R2 P2#2: Always advance _nextCommandSequence past any explicit "#N" receipt ID
            // so a pre-dispatch rewind + explicit Failed settlement can never produce a duplicate #1!
            if (cleanId.Length > 1 && cleanId[0] == '#' &&
                int.TryParse(cleanId[1..], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out int seq) &&
                seq >= _nextCommandSequence)
            {
                _nextCommandSequence = seq + 1;
            }
        }
        else
        {
            resolvedId = $"#{_nextCommandSequence++}";
        }
        string? cleanDetail = SanitizeDetail(detail);
        int clampedPosted = Math.Max(0, postedEvents);
        int clampedUnits = Math.Max(0, deliveredUtf16Units);

        // 4-state invariant (#190): a failed command that already dispatched OS events or UTF-16 text
        // MUST normalize to Interrupted so partial external side effects can never bypass no-replay guards.
        CommandExecutionStatus normalizedStatus =
            status == CommandExecutionStatus.Failed && (clampedPosted > 0 || clampedUnits > 0)
                ? CommandExecutionStatus.Interrupted
                : status;

        var receipt = new CommandReceipt(
            resolvedId,
            cleanKind,
            normalizedStatus,
            clampedPosted,
            clampedUnits,
            cleanDetail,
            isExternalAction,
            isVisualAction);

        switch (normalizedStatus)
        {
            case CommandExecutionStatus.Succeeded:
                _confirmedCount++;
                if (isExternalAction)
                {
                    _hasAnyConfirmedExternal = true;
                    AppendBoundedStringLocked(_recentExternalConfirmed, cleanKind, 5);
                }
                break;
            case CommandExecutionStatus.Skipped:
                _cancelledCount++;
                break;
            case CommandExecutionStatus.Interrupted:
                if (isExternalAction)
                {
                    _hasAnyUnknownExternal = true;
                    AppendBoundedStringLocked(_recentExternalUnknown, cleanKind, 3);
                }
                if (receipt.HasDispatchedOutput)
                    _hasAnyDispatchedInterrupted = true;
                break;
        }

        _receipts.Add(receipt);
        _revision++;
        int statusCount = 0;
        for (int i = 0; i < _receipts.Count; i++)
        {
            if (_receipts[i].Status == normalizedStatus)
                statusCount++;
        }
        if (statusCount > _maxEntriesPerBucket)
        {
            int oldestIdx = _receipts.FindIndex(r => r.Status == normalizedStatus);
            if (oldestIdx >= 0)
                _receipts.RemoveAt(oldestIdx);
        }
        return receipt;
    }

    private static string Sanitize(string? description)
    {
        if (string.IsNullOrWhiteSpace(description))
            return string.Empty;
        string trimmed = description.Trim();
        return trimmed.Length <= 120 ? trimmed : trimmed[..120];
    }

    private static string? SanitizeDetail(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return null;
        string trimmed = raw.Trim().Replace('\r', ' ').Replace('\n', ' ');
        return trimmed.Length > 160 ? trimmed[..160] : trimmed;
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
