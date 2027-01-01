using System.Diagnostics;

namespace Skydive.Core;

/// <summary>
/// Thread-safe turn-epoch coordinator allowing off-thread sleeps (adaptive sleep, inter-command settle,
/// post-action settle, launcher focus polling) to wake immediately (&lt; 5ms) whenever the turn epoch advances
/// (aligned 1:1 with macOS PR #41 `TurnEpochCoordinator`).
/// </summary>
public sealed class TurnEpochCoordinator
{
    private readonly object _gate = new();
    private long _epoch;
    private long _nextWaiterId;
    private readonly Dictionary<long, Action> _waiters = [];

    public long CurrentEpoch
    {
        get
        {
            lock (_gate)
                return _epoch;
        }
    }

    public long Advance()
    {
        long nextEpoch;
        Action[] callbacks;
        lock (_gate)
        {
            nextEpoch = ++_epoch;
            callbacks = _waiters.Count > 0 ? _waiters.Values.ToArray() : [];
            _waiters.Clear();
        }

        foreach (var cancel in callbacks)
        {
            try { cancel(); } catch { }
        }
        return nextEpoch;
    }

    public long? RegisterCancelHandler(long expectedEpoch, Action onCancel)
    {
        ArgumentNullException.ThrowIfNull(onCancel);
        lock (_gate)
        {
            if (_epoch != expectedEpoch)
                return null;
            long id = ++_nextWaiterId;
            _waiters[id] = onCancel;
            return id;
        }
    }

    public void UnregisterCancelHandler(long id)
    {
        lock (_gate)
            _waiters.Remove(id);
    }
}

/// <summary>
/// Pure, app-agnostic early-exit detector for long `sleep` durations (&gt;= 500ms)
/// using foreground PID transitions and 32x20 luma thumbnail diffs (global MAD + 4x4 block max-MAD)
/// with sequence-aware duplicate-frame protection and pre-latch local-quiet gating
/// (aligned 1:1 with macOS PR #41 + PR #47 + PR #170 `EarlyExitWaitDetector`).
/// </summary>
public struct EarlyExitWaitDetector
{
    public const double ActivationThresholdMs = 500.0;
    public const double PollIntervalMs = 88.0;
    public const double MinFloorMs = 200.0;
    public const double LocalMinFloorMs = 240.0;
    public const double SameSequenceQuietIntervalMs = 84.0;
    public const double MacroJumpThreshold = 8.0;
    public const double LocalJumpThreshold = 6.0;
    public const double SettleThreshold = 2.2;
    public const double LocalSettleThreshold = 2.5;
    public const double SteadyMotionCeiling = 18.0;
    public const double NoSwitchSteadyMotionCeiling = 14.0;

    private readonly int? _baselinePid;
    private byte[]? _baselineThumb;
    private byte[]? _previousThumb;
    private long? _lastSequence;
    private nint? _lastDisplayHandle;
    private double _lastVisualSampleElapsedMs;
    private double? _appSwitchElapsedMs;
    private double? _macroJumpElapsedMs;
    private double? _localJumpElapsedMs;
    private int _consecutiveQuietFrames;
    private int _consecutiveLocalQuietFrames;
    private int _consecutiveSteadyFrames;

    public string? LastExitTrigger { get; private set; }

    public EarlyExitWaitDetector(
        int? baselinePid,
        byte[]? baselineThumb,
        long? initialSequence = null,
        nint? initialDisplayHandle = null)
    {
        _baselinePid = baselinePid;
        _baselineThumb = baselineThumb;
        _previousThumb = baselineThumb;
        _lastSequence = initialSequence;
        _lastDisplayHandle = initialDisplayHandle;
        _lastVisualSampleElapsedMs = 0.0;
        _appSwitchElapsedMs = null;
        _macroJumpElapsedMs = null;
        _localJumpElapsedMs = null;
        _consecutiveQuietFrames = 0;
        _consecutiveLocalQuietFrames = 0;
        _consecutiveSteadyFrames = 0;
        LastExitTrigger = null;
    }

    /// <summary>
    /// Seeds PID/visual transitions that already happened during the immediately preceding external OS action
    /// before `sleep` started while keeping all quiet-frame counters at 0 so at least 2 post-start quiet frames
    /// past the minimum floor are still required before early exit (macOS PR #170).
    /// </summary>
    public void SeedStartState(
        int? currentPid,
        byte[]? currentThumb,
        long? sequence = null,
        nint? displayHandle = null)
    {
        if (_baselinePid is { } basePid && currentPid is { } curPid && curPid != basePid && _appSwitchElapsedMs is null)
            _appSwitchElapsedMs = 0.0;

        if (currentThumb is not null)
        {
            bool displaySwitched = displayHandle.HasValue && _lastDisplayHandle.HasValue &&
                                   displayHandle.Value != _lastDisplayHandle.Value;
            bool sizeMismatch = _baselineThumb is not null && currentThumb.Length != _baselineThumb.Length;
            if (displaySwitched || sizeMismatch)
            {
                _baselineThumb = currentThumb;
                _macroJumpElapsedMs = null;
                _localJumpElapsedMs = null;
            }
            else if (_baselineThumb is not null)
            {
                if (_macroJumpElapsedMs is null &&
                    LumaThumbnailMetrics.ComputeMeanAbsDiff(currentThumb, _baselineThumb) >= MacroJumpThreshold)
                {
                    _macroJumpElapsedMs = 0.0;
                }
                if (_localJumpElapsedMs is null &&
                    LumaThumbnailMetrics.ComputeMaxBlockMad(currentThumb, _baselineThumb) >= LocalJumpThreshold)
                {
                    _localJumpElapsedMs = 0.0;
                }
            }
            else
            {
                _baselineThumb = currentThumb;
            }
            _previousThumb = currentThumb;
            if (sequence.HasValue)
                _lastSequence = sequence.Value;
            if (displayHandle.HasValue)
                _lastDisplayHandle = displayHandle.Value;
            _lastVisualSampleElapsedMs = 0.0;
            _consecutiveQuietFrames = 0;
            _consecutiveLocalQuietFrames = 0;
            _consecutiveSteadyFrames = 0;
        }
    }

    public bool Observe(
        double elapsedMs,
        int? currentPid,
        byte[]? currentThumb,
        long? sequence = null,
        nint? displayHandle = null)
    {
        if (_baselinePid is { } basePid && currentPid is { } curPid && curPid != basePid && _appSwitchElapsedMs is null)
            _appSwitchElapsedMs = elapsedMs;

        double? interFrameMad = null;
        if (currentThumb is not null)
        {
            bool displaySwitched = displayHandle.HasValue && _lastDisplayHandle.HasValue &&
                                   displayHandle.Value != _lastDisplayHandle.Value;
            bool sizeMismatch = _baselineThumb is not null && currentThumb.Length != _baselineThumb.Length;
            if (displaySwitched || sizeMismatch)
            {
                _lastDisplayHandle = displayHandle;
                _lastSequence = sequence;
                _lastVisualSampleElapsedMs = elapsedMs;
                _baselineThumb = currentThumb;
                _previousThumb = currentThumb;
                _macroJumpElapsedMs = null;
                _localJumpElapsedMs = null;
                _consecutiveQuietFrames = 0;
                _consecutiveLocalQuietFrames = 0;
                _consecutiveSteadyFrames = 0;
            }
            else
            {
                bool isDuplicateSequence = sequence.HasValue && _lastSequence.HasValue && sequence.Value == _lastSequence.Value;
                if (isDuplicateSequence)
                {
                    if (elapsedMs - _lastVisualSampleElapsedMs >= SameSequenceQuietIntervalMs)
                    {
                        _lastVisualSampleElapsedMs = elapsedMs;
                        interFrameMad = 0.0;
                        _consecutiveQuietFrames++;
                        if (_localJumpElapsedMs.HasValue)
                            _consecutiveLocalQuietFrames++;
                        _consecutiveSteadyFrames++;
                    }
                }
                else
                {
                    if (sequence.HasValue)
                        _lastSequence = sequence.Value;
                    if (displayHandle.HasValue)
                        _lastDisplayHandle = displayHandle.Value;
                    _lastVisualSampleElapsedMs = elapsedMs;

                    bool latchedLocalJumpThisPoll = false;
                    if (_baselineThumb is not null)
                    {
                        if (_macroJumpElapsedMs is null)
                        {
                            double baseMad = LumaThumbnailMetrics.ComputeMeanAbsDiff(currentThumb, _baselineThumb);
                            if (baseMad >= MacroJumpThreshold)
                                _macroJumpElapsedMs = elapsedMs;
                        }
                        if (_localJumpElapsedMs is null)
                        {
                            double baseBlockMad = LumaThumbnailMetrics.ComputeMaxBlockMad(currentThumb, _baselineThumb);
                            if (baseBlockMad >= LocalJumpThreshold)
                            {
                                _localJumpElapsedMs = elapsedMs;
                                latchedLocalJumpThisPoll = true;
                                _consecutiveLocalQuietFrames = 0;
                            }
                        }
                    }

                    if (_previousThumb is not null)
                    {
                        double delta = LumaThumbnailMetrics.ComputeMeanAbsDiff(currentThumb, _previousThumb);
                        double blockDelta = LumaThumbnailMetrics.ComputeMaxBlockMad(currentThumb, _previousThumb);
                        interFrameMad = delta;
                        if (delta <= SettleThreshold)
                            _consecutiveQuietFrames++;
                        else
                            _consecutiveQuietFrames = 0;

                        if (latchedLocalJumpThisPoll || _localJumpElapsedMs is null)
                        {
                            // Never pre-accumulate local quiet frames before localJump latches or on the latching poll.
                            _consecutiveLocalQuietFrames = 0;
                        }
                        else if (delta <= SettleThreshold && blockDelta <= LocalSettleThreshold)
                        {
                            _consecutiveLocalQuietFrames++;
                        }
                        else
                        {
                            _consecutiveLocalQuietFrames = 0;
                        }

                        if (delta <= SteadyMotionCeiling)
                            _consecutiveSteadyFrames++;
                        else
                            _consecutiveSteadyFrames = 0;
                    }

                    _previousThumb = currentThumb;
                }
            }
        }

        bool hasMacroEvent = _appSwitchElapsedMs.HasValue || _macroJumpElapsedMs.HasValue;

        // Path 1: Static / standard UI settled after app switch or macro visual jump (>= 2 quiet frames past MinFloorMs).
        if (elapsedMs >= MinFloorMs && hasMacroEvent && _consecutiveQuietFrames >= 2)
        {
            LastExitTrigger = _appSwitchElapsedMs.HasValue ? "pid_switch" : "macro_jump";
            return true;
        }

        // Path 1b: Localized same-window visual transition (4x4 max-MAD >= 6.0) settled locally (>= 2 quiet frames past LocalMinFloorMs).
        if (elapsedMs >= LocalMinFloorMs && _localJumpElapsedMs.HasValue && _consecutiveLocalQuietFrames >= 2)
        {
            LastExitTrigger = "local_jump";
            return true;
        }

        if (elapsedMs < MinFloorMs || !hasMacroEvent)
            return false;

        // Path 2: Foreground app switched + live/continuous-motion surface (e.g. camera, video, animation).
        if (_appSwitchElapsedMs is { } switchAt)
        {
            double sinceSwitch = elapsedMs - switchAt;
            if (sinceSwitch >= 400.0 && (_macroJumpElapsedMs is not null || sinceSwitch >= 600.0))
            {
                if (currentThumb is null || _consecutiveSteadyFrames >= 3)
                {
                    LastExitTrigger = "pid_switch_steady_motion";
                    return true;
                }
            }
        }

        // Path 3: Same-app macro visual jump followed by sustained bounded motion for >= 400ms.
        if (_macroJumpElapsedMs is { } jumpAt &&
            elapsedMs - jumpAt >= 400.0 &&
            interFrameMad is { } mad &&
            mad <= NoSwitchSteadyMotionCeiling &&
            _consecutiveSteadyFrames >= 4)
        {
            LastExitTrigger = "macro_jump_steady_motion";
            return true;
        }

        return false;
    }
}

public enum SleepExitReason
{
    Completed,
    EarlyExit,
    Cancelled
}

public sealed record SleepExecutionOutcome(
    double RequestedMs,
    double ActualMs,
    bool RequestedHard,
    bool EffectiveHard,
    bool EarlyExited,
    SleepExitReason ExitReason,
    string? ExitTrigger = null)
{
    public string ExitReasonTag => ExitReason switch
    {
        SleepExitReason.EarlyExit => "early_exit",
        SleepExitReason.Cancelled => "cancelled",
        _ => "completed"
    };

    public Dictionary<string, object?> ToTelemetryFields()
    {
        var fields = new Dictionary<string, object?>
        {
            ["requested_mode"] = RequestedHard ? "hard" : "soft",
            ["effective_mode"] = EffectiveHard ? "hard" : "soft",
            ["requested_ms"] = (int)Math.Round(RequestedMs),
            ["actual_ms"] = (int)Math.Round(ActualMs),
            ["saved_ms"] = Math.Max(0, (int)Math.Round(RequestedMs - ActualMs)),
            ["early_exited"] = EarlyExited,
            ["exit_reason"] = ExitReasonTag
        };
        if (!string.IsNullOrEmpty(ExitTrigger))
            fields["exit_trigger"] = ExitTrigger;
        return fields;
    }
}

/// <summary>
/// Focused coordinator for turn-epoch sleeps, `sleep &lt;ms&gt; [hard]` execution, deduplicated 25ms/30ms/80ms inter-command pacing,
/// motion-stabilized early post-action capture, and guarded rapid-press micro-batch watchdog state
/// (aligned with macOS PR #36 + PR #41 + PR #47 `AdaptiveWaitController`).
/// </summary>
public sealed class AdaptiveWaitController
{
    public const int FastPostActionSettleMs = 100;
    public const int UiTriggerTransitionSettleMs = 80;
    public const int KeyboardPacingSettleMs = 30;
    public const int WindowTransitionSettleMs = 280;

    private readonly TurnEpochCoordinator _epochCoordinator;
    private readonly IDesktopEnvironment _desktop;
    private readonly ITelemetrySink _telemetry;
    private readonly AgentSessionOptions _options;

    public AdaptiveWaitController(
        TurnEpochCoordinator epochCoordinator,
        IDesktopEnvironment desktop,
        ITelemetrySink telemetry,
        AgentSessionOptions options)
    {
        _epochCoordinator = epochCoordinator ?? throw new ArgumentNullException(nameof(epochCoordinator));
        _desktop = desktop ?? throw new ArgumentNullException(nameof(desktop));
        _telemetry = telemetry ?? throw new ArgumentNullException(nameof(telemetry));
        _options = options ?? throw new ArgumentNullException(nameof(options));
    }

    public TurnEpochCoordinator EpochCoordinator => _epochCoordinator;

    /// <summary>
    /// Computes pure inter-command transition settle delay (ms) between consecutive commands in a batch:
    /// - Explicit wait/control commands or pointer chaining (`move -> click/hold/release`, `hold -> move`): `0ms`.
    /// - Consecutive rapid unmodified `press` commands (arrows/letters/digits/space, no modifiers held, excluding
    ///   `return`/`enter`/`tab`/`escape`): `0ms` here because `DesktopActions.PressKeyAsync` applies the single
    ///   deduplicated ~25ms/key cadence (preventing double-sleeping, PR #36).
    /// - UI triggers (`click` / `hotkey`) followed by another action: `ClickOrHotkeySettleMs` (default 80ms).
    /// - Other consecutive keyboard commands (boundary keys, modified chords, `press <-> text`, `text <-> text`):
    ///   `KeystrokeSettleMs` (default 30ms).
    /// </summary>
    public int ComputeInterCommandPacingMs(
        WireAction current,
        WireAction next,
        IReadOnlyCollection<string>? heldInputs = null)
    {
        if (next is SleepAction or SayAction or DoneAction or TaskActivateAction or TaskDismissAction or TaskFinishAction)
            return 0;

        if (current is MoveAction && next is ClickAction or HoldAction or ReleaseAction)
            return 0;

        if (current is HoldAction && next is MoveAction)
            return 0;

        if (current is ClickAction or HotkeyAction)
            return Math.Max(0, _options.ClickOrHotkeySettleMs);

        if (PressPacingProfile.IsRapidUnmodifiedPress(current, heldInputs) &&
            PressPacingProfile.IsRapidUnmodifiedPress(next, heldInputs))
        {
            return 0;
        }

        if (current is PressKeysAction or TextAction && next is PressKeysAction or TextAction)
            return Math.Max(0, _options.KeystrokeSettleMs);

        return 0;
    }

    /// <summary>
    /// Returns <c>true</c> ONLY when every observation-requiring executed command in the batch is a rapid
    /// unmodified `press` command (excluding modified shortcuts, `return`/`tab`/`escape`, `text`, pointer,
    /// hotkey, and wait commands), qualifying for motion-stabilized early capture (PR #36).
    /// </summary>
    public static bool IsRapidKeyboardContinuation(
        IReadOnlyList<WireCommand> executedCommands,
        IWireProtocol wire,
        IReadOnlyCollection<string>? heldInputs = null)
    {
        ArgumentNullException.ThrowIfNull(executedCommands);
        ArgumentNullException.ThrowIfNull(wire);

        int observedCount = 0;
        foreach (var cmd in executedCommands)
        {
            if (!wire.RequiresPostActionObservation(cmd.ToolName))
                continue;
            observedCount++;
            if (!PressPacingProfile.IsRapidUnmodifiedPress(cmd.Action, heldInputs))
                return false;
        }
        return observedCount > 0;
    }

    /// <summary>
    /// Returns <c>true</c> when <paramref name="keyToken"/> is a commit key (<c>enter</c>/<c>return</c>/
    /// <c>kp_enter</c>/<c>keypad_enter</c>, or <c>ctrl+enter</c>/<c>cmd+enter</c>) that submits chat/form UI,
    /// strictly excluding soft-newline chords (<c>shift+enter</c>, <c>alt+enter</c>) (macOS PR #196).
    /// </summary>
    public static bool IsPostEnterSettleCommitKey(string? keyToken)
    {
        string raw = (keyToken ?? string.Empty).Trim().ToLowerInvariant();
        if (raw.Length == 0)
            return false;
        return raw is "enter" or "return" or "kp_enter" or "keypad_enter" or "numpadenter"
            or "ctrl+enter" or "ctrl+return" or "control+enter" or "control+return"
            or "cmd+enter" or "cmd+return" or "command+enter" or "command+return";
    }

    public static bool IsPostEnterSettleCommitKey(WireAction action, IReadOnlyCollection<string>? heldInputs = null)
    {
        bool shiftOrAltHeld = false;
        if (heldInputs is { Count: > 0 })
        {
            foreach (string h in heldInputs)
            {
                string tok = (h ?? string.Empty).Trim().ToLowerInvariant();
                if (tok is "shift" or "lshift" or "rshift" or "alt" or "lalt" or "ralt" or "option" or "opt" or "roption" or "menu")
                {
                    shiftOrAltHeld = true;
                    break;
                }
            }
        }
        if (shiftOrAltHeld)
            return false;

        return action switch
        {
            PressKeysAction press => IsEnterBaseToken(press.Key),
            HotkeyAction hotkey => IsPostEnterSettleCommitKey(hotkey.Chord),
            _ => false
        };
    }

    public static string ExtractCommitKeyLabel(WireAction action) => action switch
    {
        PressKeysAction press => (press.Key ?? string.Empty).Trim().ToLowerInvariant(),
        HotkeyAction hotkey => (hotkey.Chord ?? string.Empty).Trim().ToLowerInvariant(),
        _ => string.Empty
    };

    /// <summary>
    /// Returns <c>true</c> when the successfully executed command batch ended with a commit key
    /// (<c>press enter</c>/<c>return</c>/<c>ctrl+enter</c>) NOT followed by <c>done</c>/<c>stop</c> or
    /// an explicit <c>sleep</c>, and NOT submitting a Windows Search/Start launcher query (macOS PR #196).
    /// </summary>
    public static bool ShouldApplyPostEnterSettle(
        IReadOnlyList<WireCommand> executedCommands,
        bool isLauncherContext = false,
        IReadOnlyCollection<string>? heldInputs = null,
        bool lastCommandSucceeded = true)
    {
        ArgumentNullException.ThrowIfNull(executedCommands);
        if (isLauncherContext || !lastCommandSucceeded || executedCommands.Count == 0)
            return false;

        WireCommand last = executedCommands[^1];
        if (last.Action is DoneAction or SleepAction)
            return false;

        for (int i = 0; i < executedCommands.Count; i++)
        {
            if (SessionCaptureCoordinator.IsSearchLauncherHotkey(executedCommands[i].Action))
                return false;
        }

        return IsPostEnterSettleCommitKey(last.Action, heldInputs);
    }

    private static bool IsEnterBaseToken(string? raw) =>
        (raw ?? string.Empty).Trim().ToLowerInvariant() is "enter" or "return" or "kp_enter" or "keypad_enter" or "numpadenter";

    /// <summary>
    /// Pure eligibility gate deciding whether a continuation boundary should briefly hold for active in-progress
    /// follow-up voice speech before settling and dispatching the next cloud round (macOS PR #170):
    /// returns <c>true</c> ONLY after a foreground app switch, Windows Search launch, or short opening-round
    /// (1..4 external OS actions) prep step, strictly excluding held inputs/drags, error batches, and rapid
    /// unmodified keyboard gameplay bursts.
    /// </summary>
    public static bool IsEligibleForSpeechCoalesceContinuationHold(
        int completedModelTurns,
        IReadOnlyList<WireCommand> executedCommands,
        IWireProtocol wire,
        IReadOnlyCollection<string>? heldInputs,
        bool foregroundAppSwitched,
        bool abortedBatchOnError,
        bool hasErrorDiagnostics,
        int? executedExternalOsActionCount = null)
    {
        ArgumentNullException.ThrowIfNull(executedCommands);
        ArgumentNullException.ThrowIfNull(wire);

        if ((heldInputs is { Count: > 0 }) || abortedBatchOnError || hasErrorDiagnostics || executedCommands.Count == 0)
            return false;
        if (IsRapidKeyboardContinuation(executedCommands, wire, heldInputs))
            return false;
        if (foregroundAppSwitched)
            return true;
        if (executedCommands.Any(static c => SessionCaptureCoordinator.IsSearchLauncherHotkey(c.Action)))
            return true;
        if (completedModelTurns != 1)
            return false;

        int externalOsCount;
        if (executedExternalOsActionCount is { } explicitCount)
        {
            externalOsCount = explicitCount;
        }
        else
        {
            externalOsCount = 0;
            foreach (var cmd in executedCommands)
            {
                if (SessionCaptureCoordinator.IsExternalOsAction(cmd.Action))
                    externalOsCount++;
            }
        }
        return externalOsCount is >= 1 and <= 4;
    }

    /// <summary>
    /// Epoch-aware sleep waking immediately when either <paramref name="ct"/> cancels or
    /// <see cref="TurnEpochCoordinator"/> advances past <paramref name="expectedEpoch"/>.
    /// </summary>
    public async Task<bool> SleepCheckingEpochAsync(int delayMs, long expectedEpoch, CancellationToken ct)
    {
        if (delayMs <= 0)
            return !ct.IsCancellationRequested && _epochCoordinator.CurrentEpoch == expectedEpoch;
        if (ct.IsCancellationRequested || _epochCoordinator.CurrentEpoch != expectedEpoch)
            return false;

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        long? token = _epochCoordinator.RegisterCancelHandler(expectedEpoch, () =>
        {
            try { linkedCts.Cancel(); } catch { }
        });
        if (token is null)
            return false;

        try
        {
            await Task.Delay(delayMs, linkedCts.Token).ConfigureAwait(false);
            return !ct.IsCancellationRequested && _epochCoordinator.CurrentEpoch == expectedEpoch;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        finally
        {
            _epochCoordinator.UnregisterCancelHandler(token.Value);
        }
    }

    /// <summary>
    /// Executes an epoch-interruptible `sleep &lt;ms&gt; [hard]` (aligned 1:1 with macOS PR #47 `performAdaptiveSleep`):
    /// - When <paramref name="hard"/> is <c>true</c> OR <paramref name="requestedMs"/> &lt; 500ms, performs strict literal
    ///   sleep via <see cref="SleepCheckingEpochAsync"/> and NEVER invokes <see cref="EarlyExitWaitDetector"/>.
    /// - When <paramref name="hard"/> is <c>false</c> AND <paramref name="requestedMs"/> &gt;= 500ms, polls
    ///   <see cref="EarlyExitWaitDetector"/> every 100ms using only foreground PID + 32x20 luma thumbnails.
    /// </summary>
    public async Task<SleepExecutionOutcome> PerformAdaptiveSleepAsync(
        int requestedMs,
        bool hard,
        long expectedEpoch,
        CancellationToken ct,
        Func<int?>? frontmostPidProvider = null,
        Func<byte[]?>? streamThumbnailProvider = null,
        Func<CancellationToken, ValueTask<StreamThumbnailSample?>>? streamSampleProvider = null,
        int? preActionBaselinePid = null,
        StreamThumbnailSample? preActionBaselineSample = null,
        Func<bool>? visualSamplingAuthorized = null)
    {
        double reqMs = Math.Max(0.0, requestedMs);
        bool effectiveHard = hard || reqMs < EarlyExitWaitDetector.ActivationThresholdMs;
        bool IsAborted() => ct.IsCancellationRequested || _epochCoordinator.CurrentEpoch != expectedEpoch;
        bool CanSampleVisual() => visualSamplingAuthorized is null || visualSamplingAuthorized();

        if (IsAborted())
        {
            return new SleepExecutionOutcome(
                RequestedMs: reqMs,
                ActualMs: 0.0,
                RequestedHard: hard,
                EffectiveHard: effectiveHard,
                EarlyExited: false,
                ExitReason: SleepExitReason.Cancelled);
        }

        var sw = Stopwatch.StartNew();
        if (effectiveHard || !CanSampleVisual())
        {
            bool completed = requestedMs > 0
                ? await SleepCheckingEpochAsync(requestedMs, expectedEpoch, ct).ConfigureAwait(false)
                : !IsAborted();
            double actualMs = sw.Elapsed.TotalMilliseconds;
            return new SleepExecutionOutcome(
                RequestedMs: reqMs,
                ActualMs: actualMs,
                RequestedHard: hard,
                EffectiveHard: effectiveHard,
                EarlyExited: false,
                ExitReason: (completed && !IsAborted()) ? SleepExitReason.Completed : SleepExitReason.Cancelled);
        }

        int? expectedSleepPid = preActionBaselinePid is > 0
            ? preActionBaselinePid
            : (_desktop.ActiveExternalProcessId is > 0 and var activePid ? activePid : null);
        Func<int?> resolvePid = frontmostPidProvider ?? (() =>
        {
            if (_desktop.ObserveLiveForegroundFocus(expectedSleepPid, expectedWindowHandle: null) is { } obs)
            {
                // PR #142: Do not let a positively confirmed non-interactive passive overlay flicker
                // mimic a foreground app switch during adaptive sleep.
                if (obs.Disposition == FocusDisposition.PassiveOverlay && expectedSleepPid is > 0)
                    return expectedSleepPid;
                return obs.RawFrontmost.Pid > 0 ? obs.RawFrontmost.Pid : null;
            }
            int pid = _desktop.ActiveExternalProcessId;
            return pid > 0 ? pid : null;
        });

        async ValueTask<(byte[]? Thumb, long? Sequence, nint? DisplayHandle)> ResolveSampleAsync()
        {
            if (!CanSampleVisual())
                return (null, null, null);
            if (streamSampleProvider is not null)
            {
                try
                {
                    var sample = await streamSampleProvider(ct).ConfigureAwait(false);
                    if (!CanSampleVisual() || sample is null)
                        return (null, null, null);
                    return (sample.Thumbnail, sample.Sequence >= 0 ? sample.Sequence : null, sample.DisplayHandle != 0 ? sample.DisplayHandle : null);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch
                {
                    return (null, null, null);
                }
            }
            if (streamThumbnailProvider is not null)
                return CanSampleVisual() ? (streamThumbnailProvider(), null, null) : (null, null, null);

            try
            {
                var sample = await _desktop.SampleMotionThumbnailAsync(ct).ConfigureAwait(false);
                if (!CanSampleVisual() || sample is null)
                    return (null, null, null);
                return (sample.Thumbnail, sample.Sequence >= 0 ? sample.Sequence : null, sample.DisplayHandle != 0 ? sample.DisplayHandle : null);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                return (null, null, null);
            }
        }

        int? startPid = resolvePid();
        if (IsAborted())
        {
            return new SleepExecutionOutcome(
                RequestedMs: reqMs,
                ActualMs: sw.Elapsed.TotalMilliseconds,
                RequestedHard: hard,
                EffectiveHard: false,
                EarlyExited: false,
                ExitReason: SleepExitReason.Cancelled);
        }

        (byte[]? Thumb, long? Sequence, nint? DisplayHandle) startSample;
        try
        {
            startSample = await ResolveSampleAsync().ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return new SleepExecutionOutcome(
                RequestedMs: reqMs,
                ActualMs: sw.Elapsed.TotalMilliseconds,
                RequestedHard: hard,
                EffectiveHard: false,
                EarlyExited: false,
                ExitReason: SleepExitReason.Cancelled);
        }

        if (IsAborted())
        {
            return new SleepExecutionOutcome(
                RequestedMs: reqMs,
                ActualMs: sw.Elapsed.TotalMilliseconds,
                RequestedHard: hard,
                EffectiveHard: false,
                EarlyExited: false,
                ExitReason: SleepExitReason.Cancelled);
        }

        if (!CanSampleVisual())
        {
            int remMs = (int)Math.Ceiling(reqMs - sw.Elapsed.TotalMilliseconds);
            bool completedLit = remMs <= 0 || await SleepCheckingEpochAsync(remMs, expectedEpoch, ct).ConfigureAwait(false);
            return new SleepExecutionOutcome(
                RequestedMs: reqMs,
                ActualMs: sw.Elapsed.TotalMilliseconds,
                RequestedHard: hard,
                EffectiveHard: false,
                EarlyExited: false,
                ExitReason: (completedLit && !IsAborted()) ? SleepExitReason.Completed : SleepExitReason.Cancelled);
        }

        bool usePreSample = streamThumbnailProvider is null &&
                            preActionBaselineSample is { Thumbnail.Length: > 0 } pre &&
                            (startSample.DisplayHandle is null || pre.DisplayHandle == 0 || pre.DisplayHandle == startSample.DisplayHandle);
        int? effectiveBasePid = preActionBaselinePid ?? startPid;
        byte[]? effectiveBaseThumb = usePreSample ? preActionBaselineSample!.Thumbnail : startSample.Thumb;
        long? effectiveBaseSeq = usePreSample
            ? (preActionBaselineSample!.Sequence >= 0 ? preActionBaselineSample.Sequence : null)
            : startSample.Sequence;
        nint? effectiveBaseDisplay = usePreSample
            ? (preActionBaselineSample!.DisplayHandle != 0 ? preActionBaselineSample.DisplayHandle : startSample.DisplayHandle)
            : startSample.DisplayHandle;

        var detector = new EarlyExitWaitDetector(effectiveBasePid, effectiveBaseThumb, effectiveBaseSeq, effectiveBaseDisplay);
        if (preActionBaselinePid.HasValue || usePreSample)
            detector.SeedStartState(startPid, startSample.Thumb, startSample.Sequence, startSample.DisplayHandle);

        int pollMs = (int)EarlyExitWaitDetector.PollIntervalMs;

        bool earlyExited = false;
        bool cancelled = false;

        while (!IsAborted())
        {
            double elapsedMs = sw.Elapsed.TotalMilliseconds;
            double remainingMs = reqMs - elapsedMs;
            if (remainingMs <= 0.5)
                break;

            if (!CanSampleVisual())
            {
                int remMs = Math.Max(1, (int)Math.Ceiling(remainingMs));
                bool completedLit = await SleepCheckingEpochAsync(remMs, expectedEpoch, ct).ConfigureAwait(false);
                if (!completedLit || IsAborted())
                    cancelled = true;
                break;
            }

            int stepMs = Math.Max(1, Math.Min(pollMs, (int)Math.Ceiling(remainingMs)));
            bool completedStep = await SleepCheckingEpochAsync(stepMs, expectedEpoch, ct).ConfigureAwait(false);
            if (!completedStep || IsAborted())
            {
                cancelled = true;
                break;
            }

            double nowElapsedMs = sw.Elapsed.TotalMilliseconds;
            if (nowElapsedMs >= reqMs)
                break;

            if (!CanSampleVisual())
                continue;

            int? curPid = resolvePid();
            if (IsAborted())
            {
                cancelled = true;
                break;
            }

            (byte[]? Thumb, long? Sequence, nint? DisplayHandle) curSample;
            try
            {
                curSample = await ResolveSampleAsync().ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                cancelled = true;
                break;
            }

            if (IsAborted())
            {
                cancelled = true;
                break;
            }

            if (!CanSampleVisual())
                continue;

            double postSampleElapsedMs = sw.Elapsed.TotalMilliseconds;
            if (postSampleElapsedMs >= reqMs)
                break;

            if (detector.Observe(postSampleElapsedMs, curPid, curSample.Thumb, curSample.Sequence, curSample.DisplayHandle))
            {
                earlyExited = true;
                break;
            }
        }

        if (IsAborted() && !earlyExited)
            cancelled = true;

        var exitReason = earlyExited
            ? SleepExitReason.EarlyExit
            : (cancelled ? SleepExitReason.Cancelled : SleepExitReason.Completed);
        return new SleepExecutionOutcome(
            RequestedMs: reqMs,
            ActualMs: sw.Elapsed.TotalMilliseconds,
            RequestedHard: hard,
            EffectiveHard: false,
            EarlyExited: earlyExited,
            ExitReason: exitReason,
            ExitTrigger: earlyExited ? detector.LastExitTrigger : null);
    }

    /// <summary>
    /// Runs sequence-aware 32x20 motion-stabilized early capture wait before grabbing the post-action screenshot
    /// on rapid unmodified keyboard batches. Null requests the normal capture fallback.
    /// </summary>
    public async Task<MotionStabilizationOutcome?> TryMotionStabilizedSettleAsync(
        byte[]? baselineThumb,
        long expectedEpoch,
        int turnId,
        CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromMilliseconds(MotionStabilizationDetector.DefaultMaxWaitMs));
        MotionStabilizationOutcome outcome;
        try
        {
            outcome = await MotionStabilizationDetector.WaitAsync(
                sampleFrame: () => _desktop.SampleMotionThumbnailAsync(deadline.Token),
                sleepMs: ms => SleepCheckingEpochAsync(ms, expectedEpoch, ct),
                baselineThumb: baselineThumb,
                nowMs: () => Stopwatch.GetTimestamp() * 1000.0 / Stopwatch.Frequency,
                isCancelled: () => ct.IsCancellationRequested || _epochCoordinator.CurrentEpoch != expectedEpoch)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            outcome = new(MotionStabilizationReason.Capped, MotionStabilizationDetector.DefaultMaxWaitMs, 0, false, null);
        }

        if (outcome.Reason == MotionStabilizationReason.Unavailable)
            return null;

        if (outcome.Reason == MotionStabilizationReason.Cancelled || ct.IsCancellationRequested || _epochCoordinator.CurrentEpoch != expectedEpoch)
            throw new OperationCanceledException(ct);

        _telemetry.RecordEvent("capture.motion_stabilized_settle", turnId, new Dictionary<string, object?>
        {
            ["reason"] = outcome.ReasonTag,
            ["elapsed_ms"] = (int)Math.Round(outcome.ElapsedMs),
            ["polls"] = outcome.Polls,
            ["saw_motion"] = outcome.SawMotion
        });
        return outcome;
    }

    public const int DefaultTransientOverlayReverifyPollIntervalMs = 25;
    public const int DefaultTransientOverlayReverifyTimeoutMs = 250;

    internal int TransientOverlayReverifyPollIntervalMs { get; set; } = DefaultTransientOverlayReverifyPollIntervalMs;
    internal int TransientOverlayReverifyTimeoutMs { get; set; } = DefaultTransientOverlayReverifyTimeoutMs;

    /// <summary>
    /// Positively verifies that <paramref name="obs"/> confirms live non-overlay focus on
    /// <c>(expectedPid, expectedWindowHandle)</c> (or any real non-overlay external app when <c>expectedPid &lt;= 0</c>).
    /// Rejects contradictory/unavailable evidence and unconditionally rejects sensitive OS overlays unless
    /// <paramref name="allowVerifiedSearchPanel"/> is explicitly authorized for the exact verified Search HWND.
    /// </summary>
    public static bool IsFocusConfirmed(
        int expectedPid,
        nint expectedWindowHandle,
        ForegroundFocusObservation obs,
        bool allowVerifiedSearchPanel = false)
    {
        if (obs.RawFrontmost.Pid <= 0 ||
            obs.Disposition == FocusDisposition.Unknown ||
            obs.Disposition == FocusDisposition.PassiveOverlay ||
            obs.Evidence.ContradictoryEvidence ||
            !obs.Evidence.EvidenceAvailable)
        {
            return false;
        }

        bool isVerifiedSearchException =
            allowVerifiedSearchPanel &&
            expectedWindowHandle != 0 &&
            obs.RawFrontmost.WindowHandle == expectedWindowHandle &&
            FocusDispositionClassifier.IsSearchOverlayProcess(obs.RawFrontmost.ProcessName);

        if (!isVerifiedSearchException &&
            (FocusDispositionClassifier.IsInteractiveOrSensitiveSystemProcess(obs.RawFrontmost.ProcessName) ||
             FocusDispositionClassifier.IsPassiveOverlayCandidate(obs.RawFrontmost.ProcessName, obs.RawFrontmost.WindowClassName)))
        {
            return false;
        }

        if (expectedPid > 0)
        {
            if (obs.RawFrontmost.Pid != expectedPid)
                return false;
            if (expectedWindowHandle != 0)
            {
                return obs.ExpectedAppWindowHandle == expectedWindowHandle &&
                       obs.RawFrontmost.WindowHandle == expectedWindowHandle;
            }
            return true;
        }

        if (expectedWindowHandle != 0 && obs.RawFrontmost.WindowHandle != expectedWindowHandle)
            return false;

        return true;
    }

    /// <summary>
    /// Shared bounded, monotonic-deadline, epoch-/steering-/physical-input-aware transient overlay re-verifier
    /// (macOS PR #142): fails closed in 0ms on <see cref="FocusDisposition.InteractiveOrSensitive"/> mismatch,
    /// polls briefly only while <see cref="FocusDisposition.PassiveOverlay"/> or <see cref="FocusDisposition.Unknown"/>
    /// flickers, re-checks absolute deadline &amp; abort conditions AFTER every probe, and resumes ONLY after
    /// positively confirming expected focus. Zero idle polling, zero UIA.
    /// </summary>
    public async Task<(bool Confirmed, ForegroundFocusObservation FinalObservation)> WaitForTransientOverlayClearIfNeededAsync(
        int expectedPid,
        nint expectedWindowHandle,
        ForegroundFocusObservation initialObservation,
        long epoch,
        CancellationToken ct,
        Func<bool>? shouldAbort = null,
        bool allowVerifiedSearchPanel = false)
    {
        if (IsFocusConfirmed(expectedPid, expectedWindowHandle, initialObservation, allowVerifiedSearchPanel))
            return (true, initialObservation);

        bool IsImmediateMismatch(ForegroundFocusObservation obs)
        {
            bool isVerifiedSearchException =
                allowVerifiedSearchPanel &&
                expectedWindowHandle != 0 &&
                obs.RawFrontmost.WindowHandle == expectedWindowHandle &&
                FocusDispositionClassifier.IsSearchOverlayProcess(obs.RawFrontmost.ProcessName);

            if (!isVerifiedSearchException &&
                obs.RawFrontmost.Pid > 0 &&
                FocusDispositionClassifier.IsInteractiveOrSensitiveSystemProcess(obs.RawFrontmost.ProcessName))
            {
                return true;
            }

            if (obs.Disposition == FocusDisposition.InteractiveOrSensitive)
            {
                if (expectedPid > 0 && obs.RawFrontmost.Pid != expectedPid)
                    return true;
                if (expectedWindowHandle != 0 &&
                    obs.RawFrontmost.WindowHandle != 0 &&
                    obs.RawFrontmost.WindowHandle != expectedWindowHandle)
                    return true;
            }
            return false;
        }

        if (IsImmediateMismatch(initialObservation))
            return (false, initialObservation);

        int pollMs = Math.Clamp(TransientOverlayReverifyPollIntervalMs, 1, 250);
        int timeoutMs = Math.Clamp(TransientOverlayReverifyTimeoutMs, 1, 2_000);
        long startTicks = Stopwatch.GetTimestamp();
        ForegroundFocusObservation latest = initialObservation;

        while (true)
        {
            if (ct.IsCancellationRequested ||
                _epochCoordinator.CurrentEpoch != epoch ||
                (shouldAbort?.Invoke() == true))
            {
                return (false, latest);
            }

            double elapsedMs = Stopwatch.GetElapsedTime(startTicks).TotalMilliseconds;
            double remainingMs = timeoutMs - elapsedMs;
            if (remainingMs <= 0.5)
                return (false, latest);

            int sleepMs = Math.Max(1, (int)Math.Ceiling(Math.Min(pollMs, remainingMs)));
            bool slept = await SleepCheckingEpochAsync(sleepMs, epoch, ct).ConfigureAwait(false);
            if (!slept ||
                ct.IsCancellationRequested ||
                _epochCoordinator.CurrentEpoch != epoch ||
                (shouldAbort?.Invoke() == true))
            {
                return (false, latest);
            }

            // Re-check absolute monotonic deadline after wake BEFORE probing!
            if (Stopwatch.GetElapsedTime(startTicks).TotalMilliseconds > timeoutMs)
                return (false, latest);

            ForegroundFocusObservation? observed = _desktop.ObserveLiveForegroundFocus(
                expectedPid > 0 ? expectedPid : null,
                expectedWindowHandle != 0 ? expectedWindowHandle : null);
            if (observed is null)
                return (false, latest);

            latest = observed.Value;

            // Re-check abort conditions and absolute monotonic deadline AFTER probe completion!
            if (ct.IsCancellationRequested ||
                _epochCoordinator.CurrentEpoch != epoch ||
                (shouldAbort?.Invoke() == true) ||
                Stopwatch.GetElapsedTime(startTicks).TotalMilliseconds > timeoutMs)
            {
                return (false, latest);
            }

            if (IsFocusConfirmed(expectedPid, expectedWindowHandle, latest, allowVerifiedSearchPanel))
                return (true, latest);
            if (IsImmediateMismatch(latest))
                return (false, latest);
        }
    }

    /// <summary>
    /// Per-batch state container for <see cref="RapidPressBurstWatchdog"/> pre-step &amp; post-step evaluation.
    /// </summary>
    public sealed class RapidPressBurstBatchState
    {
        public RapidPressBurstWatchdog Watchdog { get; } = new();
        public int ConsecutiveRapidPressCount { get; set; }
        public int RunInitialPid { get; set; }
        public nint RunInitialWindowHandle { get; set; }
        public RapidPressBurstWatchdog.ThumbnailReading? RunInitialReading { get; set; }
        public byte[]? BatchBaselineThumb { get; set; }

        public void ResetRun()
        {
            Watchdog.Reset();
            ConsecutiveRapidPressCount = 0;
            RunInitialPid = 0;
            RunInitialWindowHandle = 0;
            RunInitialReading = null;
        }
    }

    public RapidPressBurstWatchdog.ThumbnailReading? SampleWatchdogThumbnail()
    {
        var sample = _desktop.GetLatestStreamThumbnail();
        if (sample is null)
            return null;
        return new RapidPressBurstWatchdog.ThumbnailReading(
            sample.Thumbnail,
            sample.Sequence >= 0 ? sample.Sequence : null,
            sample.TimestampSeconds);
    }

    /// <summary>
    /// 3-state focus-aware async pre-step guard for rapid unmodified <c>press</c> bursts (macOS PR #142):
    /// protects Step 1 (including <c>Pid == 0</c>, passive overlays, and unknown focus) and mid-burst steps
    /// (including same-PID different-HWND switches), pausing for bounded re-verification without counting paused
    /// steps, and failing closed cleanly on epoch/cancel/steering/physical-takeover or unconfirmed focus.
    /// </summary>
    public async Task<(RapidPressBurstWatchdog.AbortDecision? Abort, bool Interrupted)> PrepareRapidPressPreStepAsync(
        RapidPressBurstBatchState state,
        WireCommand command,
        IReadOnlyList<WireCommand> batchCommands,
        int currentIndex,
        IReadOnlyCollection<string>? heldInputs,
        long epoch,
        CancellationToken ct,
        Func<bool>? shouldAbort = null,
        int? fallbackExpectedPid = null,
        nint fallbackExpectedWindowHandle = 0,
        bool isVerifiedSearchTarget = false,
        bool allowPendingSearchSelfHeal = false)
    {
        bool isRapidPress = PressPacingProfile.IsRapidUnmodifiedPress(command.Action, heldInputs);
        if (!isRapidPress)
        {
            state.ResetRun();
            return (null, false);
        }

        int probePid = state.Watchdog.IsActive
            ? state.Watchdog.InitialPid
            : (state.RunInitialPid > 0 ? state.RunInitialPid : (fallbackExpectedPid ?? 0));
        nint probeHwnd = state.Watchdog.IsActive
            ? state.Watchdog.InitialWindowHandle
            : (state.RunInitialWindowHandle != 0 ? state.RunInitialWindowHandle : fallbackExpectedWindowHandle);

        ForegroundFocusObservation? observed = _desktop.ObserveLiveForegroundFocus(
            probePid > 0 ? probePid : null,
            probeHwnd != 0 ? probeHwnd : null);
        if (observed is null)
        {
            return (PrepareRapidPressPreStep(state, command, batchCommands, currentIndex, heldInputs), false);
        }

        int queuedAhead = RapidPressBurstWatchdog.CountLeadingRapidUnmodifiedPresses(
            batchCommands, currentIndex + 1, heldInputs);
        ForegroundFocusObservation focusObs = observed.Value;

        if (state.ConsecutiveRapidPressCount == 0)
        {
            bool allowVerifiedSearchPanel =
                isVerifiedSearchTarget &&
                fallbackExpectedWindowHandle != 0 &&
                focusObs.RawFrontmost.WindowHandle == fallbackExpectedWindowHandle &&
                FocusDispositionClassifier.IsSearchOverlayProcess(focusObs.RawFrontmost.ProcessName);
            bool deferSearchToSelfHeal =
                allowPendingSearchSelfHeal &&
                FocusDispositionClassifier.IsSearchOverlayProcess(focusObs.RawFrontmost.ProcessName);

            if (!allowVerifiedSearchPanel && !deferSearchToSelfHeal &&
                focusObs.RawFrontmost.Pid > 0 &&
                FocusDispositionClassifier.IsInteractiveOrSensitiveSystemProcess(focusObs.RawFrontmost.ProcessName))
            {
                return (new RapidPressBurstWatchdog.AbortDecision(
                    RapidPressBurstAbortReason.ForegroundAppChanged,
                    AbortedCount: 1 + queuedAhead,
                    ExecutedInBurst: 0,
                    Diagnostic: RapidPressBurstWatchdog.FormatDiagnostic(
                        RapidPressBurstAbortReason.ForegroundAppChanged,
                        1 + queuedAhead)), false);
            }

            if (focusObs.RawFrontmost.Pid <= 0 ||
                focusObs.Disposition is FocusDisposition.PassiveOverlay or FocusDisposition.Unknown)
            {
                // Codex R2 P1: Without a concrete trusted original HWND (`probeHwnd != 0`), NEVER wait on
                // PassiveOverlay/Unknown and accept an arbitrary window B as the rapid-press target!
                if (probeHwnd == 0)
                {
                    return (new RapidPressBurstWatchdog.AbortDecision(
                        RapidPressBurstAbortReason.ForegroundAppChanged,
                        AbortedCount: 1 + queuedAhead,
                        ExecutedInBurst: 0,
                        Diagnostic: RapidPressBurstWatchdog.FormatDiagnostic(
                            RapidPressBurstAbortReason.ForegroundAppChanged,
                            1 + queuedAhead)), false);
                }

                // NEVER synthesize recoveryPid from live ActiveExternalProcessId (which could bind a newly popped
                // IME/overlay!). Use ONLY trusted probePid/probeHwnd, and enforce sensitive-process rejection!
                var (confirmed, finalObs) = await WaitForTransientOverlayClearIfNeededAsync(
                    probePid,
                    probeHwnd,
                    focusObs,
                    epoch,
                    ct,
                    shouldAbort,
                    allowVerifiedSearchPanel: isVerifiedSearchTarget).ConfigureAwait(false);
                if (ct.IsCancellationRequested || _epochCoordinator.CurrentEpoch != epoch || (shouldAbort?.Invoke() == true))
                    return (null, true);
                focusObs = finalObs;
                if (!confirmed || focusObs.RawFrontmost.Pid <= 0)
                {
                    return (new RapidPressBurstWatchdog.AbortDecision(
                        RapidPressBurstAbortReason.ForegroundAppChanged,
                        AbortedCount: 1 + queuedAhead,
                        ExecutedInBurst: 0,
                        Diagnostic: RapidPressBurstWatchdog.FormatDiagnostic(
                            RapidPressBurstAbortReason.ForegroundAppChanged,
                            1 + queuedAhead)), false);
                }
            }

            state.RunInitialPid = focusObs.RawFrontmost.Pid;
            state.RunInitialWindowHandle = focusObs.RawFrontmost.WindowHandle;
            state.RunInitialReading = SampleWatchdogThumbnail();
        }

        int projectedBurstLength = state.ConsecutiveRapidPressCount + 1 + queuedAhead;
        int effectiveInitialPid = state.Watchdog.IsActive
            ? state.Watchdog.InitialPid
            : (state.RunInitialPid != 0 ? state.RunInitialPid : focusObs.RawFrontmost.Pid);
        nint effectiveInitialHwnd = state.Watchdog.IsActive
            ? state.Watchdog.InitialWindowHandle
            : (state.RunInitialWindowHandle != 0 ? state.RunInitialWindowHandle : focusObs.RawFrontmost.WindowHandle);

        if (!state.Watchdog.IsActive && projectedBurstLength >= RapidPressBurstWatchdog.MinimumBurstLength)
        {
            state.Watchdog.BeginIfNeeded(
                effectiveInitialPid,
                state.RunInitialReading ?? SampleWatchdogThumbnail(),
                priorExecutedSteps: state.ConsecutiveRapidPressCount,
                initialWindowHandle: effectiveInitialHwnd);
        }

        if (state.Watchdog.IsActive)
        {
            var decision = state.Watchdog.EvaluatePreStepFocus(
                focusObs.RawFrontmost.Pid,
                focusObs.Disposition,
                focusObs.RawFrontmost.WindowHandle,
                1 + queuedAhead);

            if (decision.Kind == RapidPressBurstWatchdog.PreStepFocusDecisionKind.Abort)
                return (decision.Abort, false);

            if (decision.Kind == RapidPressBurstWatchdog.PreStepFocusDecisionKind.PauseAndReverify)
            {
                var (confirmed, _) = await WaitForTransientOverlayClearIfNeededAsync(
                    effectiveInitialPid,
                    effectiveInitialHwnd,
                    focusObs,
                    epoch,
                    ct,
                    shouldAbort,
                    allowVerifiedSearchPanel: isVerifiedSearchTarget).ConfigureAwait(false);
                if (ct.IsCancellationRequested || _epochCoordinator.CurrentEpoch != epoch || (shouldAbort?.Invoke() == true))
                    return (null, true);
                if (!confirmed)
                {
                    return (new RapidPressBurstWatchdog.AbortDecision(
                        RapidPressBurstAbortReason.ForegroundAppChanged,
                        AbortedCount: 1 + queuedAhead,
                        ExecutedInBurst: state.Watchdog.ExecutedSteps,
                        Diagnostic: RapidPressBurstWatchdog.FormatDiagnostic(
                            RapidPressBurstAbortReason.ForegroundAppChanged,
                            1 + queuedAhead)), false);
                }
            }
        }

        if (_desktop.GetLatestStreamThumbnail() is { } latestSample)
            state.BatchBaselineThumb = latestSample.Thumbnail;

        return (null, false);
    }

    public RapidPressBurstWatchdog.AbortDecision? PrepareRapidPressPreStep(
        RapidPressBurstBatchState state,
        WireCommand command,
        IReadOnlyList<WireCommand> batchCommands,
        int currentIndex,
        IReadOnlyCollection<string>? heldInputs)
    {
        bool isRapidPress = PressPacingProfile.IsRapidUnmodifiedPress(command.Action, heldInputs);
        int frontBeforePid = _desktop.ActiveExternalProcessId;

        if (!isRapidPress)
        {
            state.ResetRun();
            return null;
        }

        if (state.ConsecutiveRapidPressCount == 0)
        {
            state.RunInitialPid = frontBeforePid;
            state.RunInitialReading = SampleWatchdogThumbnail();
        }

        int queuedAhead = RapidPressBurstWatchdog.CountLeadingRapidUnmodifiedPresses(
            batchCommands, currentIndex + 1, heldInputs);
        int projectedBurstLength = state.ConsecutiveRapidPressCount + 1 + queuedAhead;

        if (state.Watchdog.IsActive)
        {
            var preAbort = state.Watchdog.CheckPreStepAbort(frontBeforePid, 1 + queuedAhead);
            if (preAbort is not null)
                return preAbort;
        }
        else if (projectedBurstLength >= RapidPressBurstWatchdog.MinimumBurstLength)
        {
            int initialPid = state.RunInitialPid != 0 ? state.RunInitialPid : frontBeforePid;
            state.Watchdog.BeginIfNeeded(
                initialPid,
                state.RunInitialReading ?? SampleWatchdogThumbnail(),
                priorExecutedSteps: state.ConsecutiveRapidPressCount);

            if (state.ConsecutiveRapidPressCount > 0 &&
                initialPid > 0 &&
                frontBeforePid > 0 &&
                frontBeforePid != initialPid)
            {
                return new RapidPressBurstWatchdog.AbortDecision(
                    RapidPressBurstAbortReason.ForegroundAppChanged,
                    AbortedCount: 1 + queuedAhead,
                    ExecutedInBurst: state.ConsecutiveRapidPressCount,
                    Diagnostic: RapidPressBurstWatchdog.FormatDiagnostic(
                        RapidPressBurstAbortReason.ForegroundAppChanged,
                        1 + queuedAhead));
            }
        }

        // Refresh pre-command baseline before each rapid unmodified press so motion-stabilized early
        // capture compares against the immediately preceding step rather than a stale step-1 baseline.
        if (_desktop.GetLatestStreamThumbnail() is { } latestSample)
            state.BatchBaselineThumb = latestSample.Thumbnail;

        return null;
    }

    public RapidPressBurstWatchdog.AbortDecision? RecordRapidPressPostStep(
        RapidPressBurstBatchState state,
        WireCommand command,
        IReadOnlyList<WireCommand> batchCommands,
        int currentIndex,
        IReadOnlyCollection<string>? heldInputs,
        double stepStartedAtSeconds)
    {
        if (!PressPacingProfile.IsRapidUnmodifiedPress(command.Action, heldInputs))
            return null;

        state.ConsecutiveRapidPressCount++;
        if (!state.Watchdog.IsActive)
            return null;

        int remainingRapid = RapidPressBurstWatchdog.CountLeadingRapidUnmodifiedPresses(
            batchCommands, currentIndex + 1, heldInputs);
        int postPid;
        nint postHwnd;
        if (_desktop.ObserveLiveForegroundFocus(state.Watchdog.InitialPid, state.Watchdog.InitialWindowHandle) is { } postObs)
        {
            // Defer transient PassiveOverlay / Unknown post-step flickers to the next step's mandatory
            // PrepareRapidPressPreStepAsync re-verification instead of prematurely aborting the burst,
            // while still aborting immediately on InteractiveOrSensitive app/window switches!
            if (postObs.RawFrontmost.Pid <= 0 ||
                postObs.Disposition is FocusDisposition.PassiveOverlay or FocusDisposition.Unknown)
            {
                postPid = state.Watchdog.InitialPid;
                postHwnd = state.Watchdog.InitialWindowHandle;
            }
            else
            {
                postPid = postObs.RawFrontmost.Pid;
                postHwnd = postObs.RawFrontmost.WindowHandle;
            }
        }
        else
        {
            postPid = _desktop.ActiveExternalProcessId;
            postHwnd = _desktop.TryCaptureLiveFocus(out var postFocus) ? postFocus.WindowHandle : 0;
        }
        return state.Watchdog.RecordExecutedStep(
            currentPid: postPid,
            reading: SampleWatchdogThumbnail(),
            stepStartedAtSeconds: stepStartedAtSeconds,
            nowSeconds: StreamThumbnailBuffer.MonotonicNowSeconds(),
            remainingQueuedPressCount: remainingRapid,
            currentWindowHandle: postHwnd);
    }
}
