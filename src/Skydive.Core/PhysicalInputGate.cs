namespace Skydive.Core;

public enum PhysicalInputScope { Pointer, Keyboard, Click }

[Flags]
public enum CommandInputScope
{
    Passive = 0,
    Pointer = 1,
    MouseButton = 2,
    Keyboard = 4,
    Scroll = 8,
    Sleep = 16
}

public sealed record PhysicalQuietPeriods(int PointerMs = 300, int KeyboardMs = 500, int ClickMs = 600)
{
    public static PhysicalQuietPeriods FromEnvironment(Func<string, string?>? read = null)
    {
        read ??= SkydiveEnvConfig.GetValue;
        int Read(string key, int fallback) => int.TryParse(read(key), out int ms) && ms >= 0 ? ms : fallback;
        return new(Read("SKYDIVE_POINTER_QUIET_MS", 300), Read("SKYDIVE_KEYBOARD_QUIET_MS", 500),
            Read("SKYDIVE_CLICK_QUIET_MS", 600));
    }

    internal double Seconds(PhysicalInputScope scope) => (scope switch
    {
        PhysicalInputScope.Pointer => PointerMs,
        PhysicalInputScope.Keyboard => KeyboardMs,
        _ => ClickMs
    }) / 1000.0;
}

public sealed record PhysicalYieldFence(long Revision, PhysicalInputScope Scope, double Since,
    double PictureRequiredAfter, double ResumeAfter, string Reason = "")
{
    public bool Conflicts(CommandInputScope command) => Scope switch
    {
        PhysicalInputScope.Pointer => (command & CommandInputScope.MouseButton) != 0,
        PhysicalInputScope.Keyboard => (command & (CommandInputScope.Keyboard | CommandInputScope.MouseButton)) != 0,
        _ => command != CommandInputScope.Passive
    };
}

/// <summary>One turn's external input. A quiet deadline alone never authorizes an old model plan.</summary>
public sealed class PhysicalInputGate
{
    private readonly object _gate = new();
    private readonly PhysicalQuietPeriods _quiet;
    private readonly Func<double> _now;
    private readonly Queue<(double At, double Distance)> _motion = new();
    private readonly HashSet<int> _buttons = [];
    private readonly HashSet<int> _keys = [];
    private readonly HashSet<int> _modifiers = [];
    private double _travel;
    private long _revision;
    private int _notificationQueued;
    private volatile bool _stopRequested;
    private PhysicalYieldFence? _fence;
    private (ulong Generation, PhysicalYieldFence Fence)? _presenting;
    private long _lastEventTick = -1;
    private long _previousEventTick = -1;

    public PhysicalInputGate(PhysicalQuietPeriods? quiet = null, Func<double>? now = null)
    {
        _quiet = quiet ?? PhysicalQuietPeriods.FromEnvironment();
        _now = now ?? StreamThumbnailBuffer.MonotonicNowSeconds;
    }

    internal event Action? Changed;
    public PhysicalYieldFence? Current { get { lock (_gate) return _fence ?? _presenting?.Fence; } }
    internal bool StopRequested => _stopRequested;

    public void RequestStop()
    {
        _stopRequested = true;
        Notify();
    }

    // Low-level hooks run *before* GetLastInputInfo switches to this event's tick.
    public void MarkClassified(uint tick)
    {
        long last = Volatile.Read(ref _lastEventTick);
        if (last != tick)
            Volatile.Write(ref _previousEventTick, last);
        Volatile.Write(ref _lastEventTick, tick);
    }

    internal bool IsClassified(uint tick) => tick != 0 &&
        (Volatile.Read(ref _lastEventTick) == tick || Volatile.Read(ref _previousEventTick) == tick);

    public static CommandInputScope Classify(WireAction action, bool dragging = false) => action switch
    {
        ClickAction => CommandInputScope.MouseButton,
        HoldAction h when VirtualCursorSessionController.IsMouseHoldTarget(h.Target) => CommandInputScope.MouseButton,
        MoveAction when dragging => CommandInputScope.MouseButton,
        MoveAction => CommandInputScope.Pointer,
        ScrollAction => CommandInputScope.Scroll,
        PressKeysAction or TextAction or HotkeyAction or HoldAction or WriteClipboardAction or FocusWindowAction => CommandInputScope.Keyboard,
        _ => CommandInputScope.Passive
    };

    public static CommandInputScope HeldScope(IReadOnlyList<string> held)
    {
        var scope = CommandInputScope.Passive;
        foreach (string key in held)
            scope |= VirtualCursorSessionController.IsMouseHoldTarget(key) ? CommandInputScope.MouseButton : CommandInputScope.Keyboard;
        return scope;
    }

    // Suffix masks keep a later queued click visible to the observer during pacing or a long sleep.
    internal static CommandInputScope[] QueuedScopes(IReadOnlyList<WireCommand> commands)
    {
        var scopes = new CommandInputScope[commands.Count + 1];
        for (int i = commands.Count - 1; i >= 0; --i)
            scopes[i] = scopes[i + 1] | Classify(commands[i].Action);
        return scopes;
    }

    public void ObserveMovement(double distanceDip)
    {
        if (!double.IsFinite(distanceDip) || distanceDip <= 0)
            return;
        lock (_gate)
        {
            double now = _now();
            if (_buttons.Count != 0)
            {
                AdvanceLocked(PhysicalInputScope.Click, now, "mouse_button");
                return;
            }
            while (_motion.TryPeek(out var first) && now > first.At + 0.300)
                _travel -= _motion.Dequeue().Distance;
            if (_motion.Count == 0)
                _travel = 0;
            _motion.Enqueue((now, distanceDip));
            _travel += distanceDip;
            if (_travel >= 16)
                AdvanceLocked(PhysicalInputScope.Pointer, now, "mouse_motion");
        }
    }

    public void ObserveButton(int button, bool down)
    {
        lock (_gate)
        {
            if (down)
                _buttons.Add(button);
            else if (!_buttons.Remove(button))
                return;
            string reason = down ? "mouse_button" : (_fence is { Reason.Length: > 0 } existing ? existing.Reason : "mouse_button");
            AdvanceLocked(PhysicalInputScope.Click, _now(), reason);
        }
    }

    public void ObserveScroll()
    {
        lock (_gate)
            AdvanceLocked(PhysicalInputScope.Click, _now(), "mouse_scroll");
    }

    public void ObserveKey(int key, bool down, bool modifier)
    {
        lock (_gate)
        {
            var held = modifier ? _modifiers : _keys;
            if (down)
                held.Add(key);
            else if (!held.Remove(key))
                return;
            // Bare modifier transitions before an application hotkey do not constitute typing.
            if (down && !modifier)
                AdvanceLocked(PhysicalInputScope.Keyboard, _now(), "key_down");
            else if (_fence is not null)
                AdvanceLocked(_fence.Scope, _now(), _fence.Reason);
            else if (down)
                Notify(); // A modifier alone can conflict with an agent-held drag during an SSE gap.
        }
    }

    public PhysicalYieldFence? Conflict(CommandInputScope demand, bool beforePost = false)
    {
        if (demand == CommandInputScope.Passive)
            return null;
        lock (_gate)
        {
            if (beforePost && _presenting is { } pending)
                return pending.Fence;
            // macOS #178 Windows parity: a physically held modifier (e.g. Ctrl/Alt/Shift/Win) can corrupt
            // clicks, keyboard actions, AND scrolls (e.g. Ctrl+Wheel -> Zoom). Once the modifier is released
            // (_modifiers.Count == 0), a Keyboard fence still allows plain Scroll.
            const CommandInputScope modifierSensitive =
                CommandInputScope.MouseButton | CommandInputScope.Keyboard | CommandInputScope.Scroll;
            if (_modifiers.Count > 0 && (demand & modifierSensitive) != 0)
            {
                if (_fence is null || _fence.Scope == PhysicalInputScope.Pointer)
                    AdvanceLocked(PhysicalInputScope.Keyboard, _now(), "modifier_hold");
                return _fence;
            }
            return _fence?.Conflicts(demand) == true ? _fence : null;
        }
    }

    /// <summary>
    /// Clears live held modifier/key/button/motion tracking when observation stops without touching
    /// existing fences, staged picture state, revision, or emergency-stop state (macOS PR #173).
    /// </summary>
    public void ResetActiveInputs()
    {
        lock (_gate)
        {
            _buttons.Clear();
            _keys.Clear();
            _modifiers.Clear();
            _motion.Clear();
            _travel = 0;
        }
    }

    internal bool HasPendingPresentation { get { lock (_gate) return _presenting is not null; } }

    // The OS can lose an UP while switching desktops. Only query keys already known to be held,
    // and only while recovering; the observed release itself requires another fresh picture.
    public void ReconcileHolds(Func<int, bool> isDown)
    {
        long revision;
        int[] held;
        lock (_gate)
        {
            if (!HeldLocked() || _fence is null)
                return;
            revision = _fence.Revision;
            held = [.. _buttons, .. _keys, .. _modifiers];
        }
        // Do not make Win32 calls while holding a lock needed by the hook thread.
        var released = Array.FindAll(held, key => !isDown(key));
        if (released.Length == 0)
            return;
        lock (_gate)
        {
            if (_fence?.Revision != revision)
                return;
            _buttons.ExceptWith(released);
            _keys.ExceptWith(released);
            _modifiers.ExceptWith(released);
            AdvanceLocked(_fence.Scope, _now(), "reconciled_release");
        }
    }

    private bool HeldLocked() => _buttons.Count != 0 || _keys.Count != 0 || _modifiers.Count != 0;

    public int WaitMilliseconds()
    {
        lock (_gate)
        {
            if (_fence is null) return 0;
            if (HeldLocked()) return 50;
            return (int)Math.Clamp(Math.Ceiling((_fence.ResumeAfter - _now()) * 1000), 0, 250);
        }
    }

    private bool IsFreshLocked(long revision, double? capturedAt)
    {
        if (_stopRequested || _fence is not { } fence || fence.Revision != revision || HeldLocked() ||
            capturedAt is not { } stamp || !double.IsFinite(stamp) || stamp <= fence.PictureRequiredAfter)
            return false;
        double now = _now();
        return now >= fence.ResumeAfter && stamp <= now;
    }

    internal bool IsFreshPicture(long revision, double? capturedAt)
    {
        lock (_gate)
            return IsFreshLocked(revision, capturedAt);
    }

    // Keep the old fence until the model commits this exact image-bearing generation. New input
    // is tracked separately so a move during the new response need not block pure typing.
    internal bool TryStagePicture(long revision, double? capturedAt, ulong generation)
    {
        lock (_gate)
        {
            if (_presenting is not null || _fence is null || !IsFreshLocked(revision, capturedAt))
                return false;
            _presenting = (generation, _fence);
            _fence = null;
            return true;
        }
    }

    internal void RestoreRolledBackFence(PhysicalYieldFence old)
    {
        lock (_gate)
        {
            _fence = _fence is not { } newer ? old : newer with
            {
                Since = old.Since,
                Scope = old.Scope > newer.Scope ? old.Scope : newer.Scope,
                ResumeAfter = Math.Max(old.ResumeAfter, newer.ResumeAfter),
                Reason = old.Scope > newer.Scope
                    ? (!string.IsNullOrEmpty(old.Reason) ? old.Reason : newer.Reason)
                    : newer.Reason
            };
        }
    }

    internal bool FinishPicture(ulong? generation, bool committed)
    {
        lock (_gate)
        {
            if (_presenting is not { } pending)
                return true;
            if (pending.Generation != generation)
                return false;
            _presenting = null;
            if (!committed)
            {
                var old = pending.Fence;
                _fence = _fence is not { } newer ? old : newer with
                {
                    Since = old.Since,
                    Scope = old.Scope > newer.Scope ? old.Scope : newer.Scope,
                    ResumeAfter = Math.Max(old.ResumeAfter, newer.ResumeAfter),
                    // PR #173 R1 P2 #8: Preserve the reason of the broader conflicting scope.
                    Reason = old.Scope > newer.Scope
                        ? (!string.IsNullOrEmpty(old.Reason) ? old.Reason : newer.Reason)
                        : (newer.Scope > old.Scope
                            ? (!string.IsNullOrEmpty(newer.Reason) ? newer.Reason : old.Reason)
                            : (!string.IsNullOrEmpty(newer.Reason) ? newer.Reason : old.Reason))
                };
            }
            return true;
        }
    }

    private void AdvanceLocked(PhysicalInputScope scope, double now, string reason)
    {
        var previous = _fence;
        bool keptBroaderPrevious = previous is not null && previous.Scope > scope;
        var merged = keptBroaderPrevious ? previous!.Scope : scope;
        string mergedReason = keptBroaderPrevious
            ? (!string.IsNullOrEmpty(previous!.Reason) ? previous.Reason : reason)
            : (!string.IsNullOrEmpty(reason) ? reason : (previous?.Reason ?? string.Empty));
        _fence = new(++_revision, merged, previous?.Since ?? now, now,
            Math.Max(previous?.ResumeAfter ?? now, now + _quiet.Seconds(scope)), mergedReason);
        Notify();
    }

    internal void Notify()
    {
        // Win32 can synchronously call the hook during SendInput. Never acquire the permit,
        // held-input or turn lock from that hook, or dispatch UI work on its thread.
        if (Changed is not null && Interlocked.Exchange(ref _notificationQueued, 1) == 0)
            ThreadPool.UnsafeQueueUserWorkItem(static gate =>
            {
                Interlocked.Exchange(ref gate._notificationQueued, 0);
                gate.Changed?.Invoke();
            }, this, preferLocal: false);
    }
}
