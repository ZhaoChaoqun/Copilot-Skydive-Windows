using System.Runtime.InteropServices;
using Skydive.Core;

namespace Skydive.Windows;

/// <summary>
/// Turn-scoped input attribution. Passive observation starts at the desktop turn's input baseline,
/// and immediate pointer takeover is armed only when borrowing the real cursor. No idle monitoring.
/// </summary>
public sealed class PhysicalMouseHookMonitor : IDisposable
{
    private sealed record TakeoverBinding(long TurnEpoch, Action Handler);

    /// <summary>Per-Start isolated worker state so a slow-exiting prior thread can NEVER touch a newer run's hook.</summary>
    private sealed class HookRunState(long epoch)
    {
        public long Epoch { get; } = epoch;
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
            var run = new HookRunState(turnEpoch);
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
            // Outside a live review only event metadata is inspected. No keystroke history or text.
            bool injected = (Marshal.ReadInt32(lParam, 8) & LLKHF_INJECTED) != 0;
            uint tick = unchecked((uint)Marshal.ReadInt32(lParam, 12));
            if (injected)
                OwnInput.ObserveNative(tick, PhysicalMouseTakeoverTracker.IsSkydiveTaggedExtraInfo(unchecked((ulong)Marshal.ReadIntPtr(lParam, 16))));
            else
            {
                nint foreground = ActionGate.GetForegroundWindow();
                var review = Volatile.Read(ref _review);
                if (review is not null && review.Window == foreground && !OwnInput.HasExternalInput &&
                    review.HandleKey(Marshal.ReadInt32(lParam), wParam is 0x101 or 0x105, ReviewControls.HasOtherModifier(), out bool swallow))
                {
                    OwnInput.ObserveNative(tick, own: true);
                    if (swallow)
                        return 1;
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

            var review = Volatile.Read(ref _review);
            // The user must be able to travel to the non-activating pill. Only motion is exempt;
            // a button press or wheel outside our UI still latches takeover.
            if (!isInjected && ((review is not null && msg == WM_MOUSEMOVE) || ActionGate.IsOwnPointerTarget(point)))
            {
                OwnInput.ObserveNative(info.time, own: true);
                _tracker.ObserveOwnWindowInput(point);
                if (msg is WM_LBUTTONDOWN or WM_LBUTTONUP)
                    review?.ObserveButton(info.time, msg == WM_LBUTTONUP);
            }
            else if (msg == WM_MOUSEMOVE)
            {
                var obs = _tracker.ObserveMouseMove(
                    point,
                    isInjected,
                    extra,
                    PhysicalMouseTakeoverTracker.CurrentMonotonicMs());
                OwnInput.ObserveNative(info.time, own: !obs.IsPhysical);
                triggered = obs.TriggeredTakeover;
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
    private const int WM_MBUTTONDOWN = 0x0207;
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
