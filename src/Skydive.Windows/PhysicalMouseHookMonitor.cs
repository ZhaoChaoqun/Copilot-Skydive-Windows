using System.Runtime.InteropServices;
using Skydive.Core;

namespace Skydive.Windows;

/// <summary>
/// Turn-scoped input attribution. The hook classifies physical events without dispatching UI work,
/// cancelling tasks or entering the input permit. No idle monitoring.
/// </summary>
public sealed class PhysicalMouseHookMonitor : IDisposable
{
    private sealed record TakeoverBinding(long TurnEpoch, Action Handler);

    /// <summary>Per-Start isolated worker state so a slow-exiting prior thread can NEVER touch a newer run's hook.</summary>
    private sealed class HookRunState(long epoch)
    {
        public long Epoch { get; } = epoch;
        public PhysicalInputGate? Input { get; init; }
        public DoubleEscapeDetector Escape { get; } = new();
        public bool EscapeHeld;
        public int OwnButtons;
        public Thread? Worker;
        public uint ThreadId;
        public nint HookHandle;
        public LowLevelInputProc? PinnedCallback;
        public LowLevelInputProc? PinnedActivityCallback;
        public volatile bool Running;
        public volatile bool StopRequested;
    }

    private readonly PhysicalMouseTakeoverTracker _tracker;
    internal OwnWindowInput OwnInput { get; } = new();
    private readonly object _lifecycleGate = new();

    private HookRunState? _currentRun;
    private bool _disposed;
    private TakeoverBinding? _activeBinding;
    private ReviewControls? _review;

    internal bool ArmReview(long epoch, ReviewControls controls)
    {
        lock (_lifecycleGate)
        {
            if (!IsRunning || _currentRun?.Epoch != epoch || OwnInput.HasExternalInput || ReviewControls.HasHeldShortcut())
                return false;
            return Interlocked.CompareExchange(ref _review, controls, null) is null;
        }
    }

    internal void DisarmReview(ReviewControls controls) => Interlocked.CompareExchange(ref _review, null, controls);

    public PhysicalMouseHookMonitor(PhysicalMouseTakeoverTracker tracker)
    {
        _tracker = tracker ?? throw new ArgumentNullException(nameof(tracker));
    }

    public bool IsRunning => Volatile.Read(ref _currentRun) is { Running: true, StopRequested: false };
    internal PhysicalInputGate? Input =>
        Volatile.Read(ref _currentRun) is { Running: true, StopRequested: false } run ? run.Input : null;
    internal void ReconcilePhysicalHolds() => Input?.ReconcileHolds(Down);

    private static bool Down(int vk) => (GetAsyncKeyState(vk) & 0x8000) != 0;

    private static bool CtrlAltOnly() => Down(0x11) && Down(0x12) &&
        !Down(0x10) && !Down(0x5b) && !Down(0x5c);

    internal static bool VoiceShortcutDown() => Down((int)GlobalHotKeyManager.VkSpace) && CtrlAltOnly();

    private bool IsAppShortcut(int key) => OwnInput.OwnsCtrlAltShortcut(key) && CtrlAltOnly();

    internal bool StartObservation(long turnEpoch) => StartCore(turnEpoch, null);

    public bool Start(long turnEpoch, Action onTakeover) =>
        StartCore(turnEpoch, onTakeover ?? throw new ArgumentNullException(nameof(onTakeover)));

    private bool StartCore(long turnEpoch, Action? onTakeover)
    {
        lock (_lifecycleGate)
        {
            if (_disposed)
                return false;

            var binding = onTakeover is null ? null : new TakeoverBinding(turnEpoch, onTakeover);
            if (_currentRun is { Running: true, StopRequested: false } existing && existing.Epoch == turnEpoch)
            {
                Volatile.Write(ref _activeBinding, binding);
                return true;
            }

            Volatile.Write(ref _activeBinding, null);
            if (!StopLocked())
                return false;

            OwnInput.BeginTurn();
            Volatile.Write(ref _activeBinding, binding);
            var run = new HookRunState(turnEpoch) { Input = onTakeover is null ? new PhysicalInputGate() : null };
            var readyTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            LowLevelInputProc localCallback = (nCode, wParam, lParam) => HookCallback(run, nCode, wParam, lParam);
            LowLevelInputProc activityCallback = (nCode, wParam, lParam) => KeyboardActivity(run, nCode, wParam, lParam);
            run.PinnedCallback = localCallback;
            run.PinnedActivityCallback = activityCallback;

            var thread = new Thread(() =>
            {
                uint tid = GetCurrentThreadId();
                _ = PeekMessageW(out _, nint.Zero, WM_USER, WM_USER, PM_NOREMOVE);

                if (run.StopRequested)
                {
                    readyTcs.TrySetResult(false);
                    return;
                }

                nint hMod = GetModuleHandleW(null);
                nint hook = SetWindowsHookExW(WH_MOUSE_LL, localCallback, hMod, 0);
                if (hook == nint.Zero)
                {
                    readyTcs.TrySetResult(false);
                    return;
                }

                nint activityHook = SetWindowsHookExW(WH_KEYBOARD_LL, activityCallback, hMod, 0);
                if (activityHook == nint.Zero || run.StopRequested)
                {
                    if (activityHook != nint.Zero)
                        _ = UnhookWindowsHookEx(activityHook);
                    _ = UnhookWindowsHookEx(hook);
                    readyTcs.TrySetResult(false);
                    return;
                }

                if (run.Input is { } input)
                {
                    if (GetCursorPos(out var cursor))
                        _tracker.SeedPosition(new DesktopPixel(cursor.X, cursor.Y));
                    foreach (int mouse in new[] { 1, 2, 4, 5, 6 })
                        if (Down(mouse)) input.ObserveButton(mouse, down: true);
                    foreach (int modifier in new[] { 0xa0, 0xa1, 0xa2, 0xa3, 0xa4, 0xa5, 0x5b, 0x5c })
                        if (Down(modifier)) input.ObserveKey(modifier, down: true, modifier: true);
                }
                run.ThreadId = tid;
                run.HookHandle = hook;
                run.Running = true;
                readyTcs.TrySetResult(true);

                try
                {
                    while (!run.StopRequested && GetMessageW(out MSG msg, nint.Zero, 0, 0) > 0)
                    {
                        if (msg.message == WM_QUIT)
                            break;
                    }
                }
                finally
                {
                    run.Running = false;
                    _ = UnhookWindowsHookEx(activityHook);
                    nint toUnhook = Interlocked.Exchange(ref run.HookHandle, nint.Zero);
                    if (toUnhook != nint.Zero)
                        _ = UnhookWindowsHookEx(toUnhook);
                    // PR #173: Reset active modifier/key/button state strictly AFTER unhooking on the worker
                    // thread so no late callback can re-populate stale modifiers after observation stops!
                    run.Input?.ResetActiveInputs();
                    run.OwnButtons = 0;
                    run.ThreadId = 0;
                }
            })
            {
                Name = "Skydive.PhysicalMouseHook",
                IsBackground = true
            };

            run.Worker = thread;
            _currentRun = run;
            thread.Start();

            bool signaled = readyTcs.Task.Wait(TimeSpan.FromMilliseconds(500));
            if (!signaled || !readyTcs.Task.Result)
            {
                _ = StopLocked();
                Volatile.Write(ref _activeBinding, null);
                return false;
            }

            return true;
        }
    }

    /// <summary>Detaches both observers before another turn can reset attribution.</summary>
    public void Stop()
    {
        lock (_lifecycleGate)
        {
            Volatile.Write(ref _activeBinding, null);
            _ = StopLocked();
        }
    }

    private bool StopLocked()
    {
        Volatile.Write(ref _review, null);
        HookRunState? run = _currentRun;
        if (run is null)
            return true;

        run.StopRequested = true;
        uint tid = run.ThreadId;
        if (tid != 0)
        {
            for (int attempt = 0; attempt < 3; attempt++)
            {
                if (PostThreadMessageW(tid, WM_QUIT, nint.Zero, nint.Zero))
                    break;
                Thread.Sleep(5);
            }
        }

        bool exited = true;
        if (run.Worker is { IsAlive: true } worker && Thread.CurrentThread.ManagedThreadId != worker.ManagedThreadId)
            exited = worker.Join(TimeSpan.FromMilliseconds(400));

        if (exited)
            _currentRun = null;
        return exited;
    }

    public void Dispose()
    {
        lock (_lifecycleGate)
        {
            if (_disposed)
                return;
            _disposed = true;
            Volatile.Write(ref _activeBinding, null);
            _ = StopLocked();
        }
        GC.SuppressFinalize(this);
    }

    private nint KeyboardActivity(HookRunState run, int nCode, nint wParam, nint lParam)
    {
        if (nCode >= 0 && lParam != 0 && !run.StopRequested)
        {
            // Only active holds and reserved shortcuts are classified; no text, key history or key telemetry.
            bool injected = (Marshal.ReadInt32(lParam, 8) & LLKHF_INJECTED) != 0;
            uint tick = unchecked((uint)Marshal.ReadInt32(lParam, 12));
            if (OwnInput.TrackVoiceShortcut)
                OwnInput.ObserveVoiceShortcutKey(Marshal.ReadInt32(lParam), wParam is 0x101 or 0x105, injected);
            if (injected)
                OwnInput.ObserveNative(tick, PhysicalMouseTakeoverTracker.IsSkydiveTaggedExtraInfo(unchecked((ulong)Marshal.ReadIntPtr(lParam, 16))));
            else
            {
                nint foreground = ActionGate.GetForegroundWindow();
                var review = Volatile.Read(ref _review);
                int key = Marshal.ReadInt32(lParam);
                bool up = wParam is 0x101 or 0x105;
                if (!up && key != GlobalHotKeyManager.VkEscape)
                    run.Escape.RecordNonEscapeKeyDown();
                if (review is not null && review.Window == foreground && !OwnInput.HasExternalInput &&
                    review.HandleKey(key, up, ReviewControls.HasOtherModifier(), out bool swallow))
                {
                    run.Escape.SuppressEchoAndReset();
                    OwnInput.ObserveNative(tick, own: true);
                    if (swallow)
                        return 1;
                }
                else if (run.Input is { } input)
                {
                    bool own = ActionGate.IsInteractiveOwnWindow(foreground);
                    if (key == GlobalHotKeyManager.VkEscape)
                    {
                        // The HUD handles its own double-Escape; never convert the first tap to a soft yield.
                        if (!up)
                        {
                            bool modified = Down(0x11) || ReviewControls.HasOtherModifier();
                            if (run.Escape.RecordEscapeDown(isRepeat: run.EscapeHeld, isComposing: own, hasModifiers: modified))
                                input.RequestStop();
                            if (modified && !own && !IsAppShortcut(key))
                                input.ObserveKey(key, true, modifier: false);
                        }
                        else
                            input.ObserveKey(key, false, modifier: false);
                        run.EscapeHeld = !up;
                    }
                    else
                    {
                        bool isModifier = VoiceCommitRisk.ModifierFlagFromVirtualKey((ushort)key) != 0;
                        // Always track physical modifier hold state even while own HUD is foreground or an app shortcut
                        // starts, so keeping Ctrl/Alt/Shift/Win held after focus shifts still blocks contaminated clicks/scrolls.
                        if (up || isModifier || !(own || IsAppShortcut(key)))
                            input.ObserveKey(key, !up, isModifier);
                    }
                    input.MarkClassified(tick);
                }
                else
                    OwnInput.ObserveKeyboard(tick, foreground);
            }
        }
        return CallNextHookEx(0, nCode, wParam, lParam);
    }

    private nint HookCallback(HookRunState run, int nCode, nint wParam, nint lParam)
    {
        if (nCode >= 0 && lParam != nint.Zero && !run.StopRequested)
        {
            int msg = unchecked((int)wParam);
            var info = Marshal.PtrToStructure<MSLLHOOKSTRUCT>(lParam);
            bool isInjected = (info.flags & LLMHF_INJECTED) != 0;
            ulong extra = info.dwExtraInfo.ToUInt64();
            bool triggered = false;
            var point = new DesktopPixel(info.pt.X, info.pt.Y);
            int button = msg switch
            {
                WM_LBUTTONDOWN or WM_LBUTTONUP => 1,
                WM_RBUTTONDOWN or WM_RBUTTONUP => 2,
                WM_MBUTTONDOWN or WM_MBUTTONUP => 4,
                WM_XBUTTONDOWN or WM_XBUTTONUP => (info.mouseData >> 16) == 1 ? 5 : 6,
                _ => 0
            };
            bool up = msg is WM_LBUTTONUP or WM_RBUTTONUP or WM_MBUTTONUP or WM_XBUTTONUP;

            var review = Volatile.Read(ref _review);
            // A drag started in our UI belongs to it through UP, even outside its bounds.
            if (!isInjected && msg == WM_MOUSEMOVE && run.OwnButtons != 0)
            {
                for (int vk = 1; vk <= 6; vk++)
                    if ((run.OwnButtons & (1 << vk)) != 0 && !Down(vk))
                        run.OwnButtons &= ~(1 << vk);
            }
            bool ownDrag = msg == WM_MOUSEMOVE && run.OwnButtons != 0;
            bool ownRelease = up && (run.OwnButtons & (1 << button)) != 0;
            if (!isInjected && (ownDrag || ownRelease || ActionGate.IsOwnPointerTarget(point)))
            {
                if (button != 0)
                {
                    if (up) run.OwnButtons &= ~(1 << button);
                    else run.OwnButtons |= 1 << button;
                }
                OwnInput.ObserveNative(info.time, own: true);
                _tracker.ObserveOwnWindowInput(point);
                if (up) run.Input?.ObserveButton(button, down: false);
                if (msg is WM_LBUTTONDOWN or WM_LBUTTONUP)
                    review?.ObserveButton(info.time, msg == WM_LBUTTONUP);
            }
            else if (msg == WM_MOUSEMOVE)
            {
                var obs = _tracker.ObserveMouseMove(
                    point,
                    isInjected,
                    extra,
                    PhysicalMouseTakeoverTracker.CurrentMonotonicMs(), scoped: run.Input is not null);
                if (run.Input is { } input && !isInjected)
                {
                    input.ObserveMovement(obs.DeltaPixels / ScreenCaptureService.GetMonitorDpiScaleForPoint(point));
                    input.MarkClassified(info.time);
                }
                else
                    OwnInput.ObserveNative(info.time, own: !obs.IsPhysical);
                triggered = obs.TriggeredTakeover;
            }
            else if (!isInjected && run.Input is { } input && (button != 0 || msg is WM_MOUSEWHEEL or WM_MOUSEHWHEEL))
            {
                _tracker.ObserveOwnWindowInput(point);
                if (button != 0)
                    input.ObserveButton(button, !up);
                else
                    input.ObserveScroll();
                input.MarkClassified(info.time);
            }
            else
            {
                OwnInput.ObserveNative(info.time, own: isInjected && PhysicalMouseTakeoverTracker.IsSkydiveTaggedExtraInfo(extra));
                if (msg is WM_LBUTTONDOWN or WM_RBUTTONDOWN or WM_MBUTTONDOWN or WM_MOUSEWHEEL or WM_MOUSEHWHEEL)
                    triggered = _tracker.ObserveMouseButtonOrWheel(isInjected, extra);
            }

            if (triggered)
            {
                TakeoverBinding? bound = Volatile.Read(ref _activeBinding);
                if (bound is not null)
                {
                    ThreadPool.UnsafeQueueUserWorkItem(state =>
                    {
                        var b = (TakeoverBinding)state!;
                        if (ReferenceEquals(Volatile.Read(ref _activeBinding), b))
                            b.Handler();
                    }, bound);
                }
            }
        }

        return CallNextHookEx(nint.Zero, nCode, wParam, lParam);
    }

    private const int WH_KEYBOARD_LL = 13;
    private const int LLKHF_INJECTED = 0x10;
    private const int WH_MOUSE_LL = 14;
    private const uint LLMHF_INJECTED = 0x00000001;
    private const uint WM_QUIT = 0x0012;
    private const uint WM_USER = 0x0400;
    private const uint PM_NOREMOVE = 0x0000;
    private const int WM_MOUSEMOVE = 0x0200;
    private const int WM_LBUTTONDOWN = 0x0201;
    private const int WM_LBUTTONUP = 0x0202;
    private const int WM_RBUTTONDOWN = 0x0204;
    private const int WM_RBUTTONUP = 0x0205;
    private const int WM_MBUTTONDOWN = 0x0207;
    private const int WM_MBUTTONUP = 0x0208;
    private const int WM_XBUTTONDOWN = 0x020b;
    private const int WM_XBUTTONUP = 0x020c;
    private const int WM_MOUSEWHEEL = 0x020A;
    private const int WM_MOUSEHWHEEL = 0x020E;

    private delegate nint LowLevelInputProc(int nCode, nint wParam, nint lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X; public int Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MSLLHOOKSTRUCT
    {
        public POINT pt;
        public uint mouseData;
        public uint flags;
        public uint time;
        public nuint dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MSG
    {
        public nint hwnd;
        public uint message;
        public nint wParam;
        public nint lParam;
        public uint time;
        public POINT pt;
    }

    [DllImport("user32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern nint SetWindowsHookExW(int idHook, LowLevelInputProc lpfn, nint hMod, uint dwThreadId);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern short GetAsyncKeyState(int key);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern bool GetCursorPos(out POINT point);

    [DllImport("user32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern bool UnhookWindowsHookEx(nint hhk);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern nint CallNextHookEx(nint hhk, int nCode, nint wParam, nint lParam);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern bool PeekMessageW(out MSG lpMsg, nint hWnd, uint wMsgFilterMin, uint wMsgFilterMax, uint wRemoveMsg);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern int GetMessageW(out MSG lpMsg, nint hWnd, uint wMsgFilterMin, uint wMsgFilterMax);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern bool PostThreadMessageW(uint idThread, uint msg, nint wParam, nint lParam);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern uint GetCurrentThreadId();

    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern nint GetModuleHandleW(string? lpModuleName);
}
