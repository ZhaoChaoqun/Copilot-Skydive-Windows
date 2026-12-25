using System.Runtime.InteropServices;
using Skydive.Core;

namespace Skydive.Windows;

/// <summary>
/// Dedicated background-thread Win32 <c>WH_MOUSE_LL</c> monitor installed strictly while an active pointer
/// session is running (0% idle CPU when idle), feeding physical vs Skydive-tagged mouse events into
/// <see cref="PhysicalMouseTakeoverTracker"/> with strictly O(1) non-blocking callback execution
/// (aligned with macOS PR #91 <c>PhysicalInputMonitor</c> + 3/3 Windows Playbook A consensus).
/// </summary>
public sealed class PhysicalMouseHookMonitor : IDisposable
{
    private sealed record TakeoverBinding(long TurnEpoch, Action Handler);

    private readonly PhysicalMouseTakeoverTracker _tracker;
    private readonly object _lifecycleGate = new();

    private Thread? _hookThread;
    private uint _hookThreadId;
    private nint _hookHandle;
    private LowLevelMouseProc? _pinnedCallback;
    private volatile bool _running;
    private volatile bool _stopRequested;
    private bool _disposed;
    private TakeoverBinding? _activeBinding;

    public PhysicalMouseHookMonitor(PhysicalMouseTakeoverTracker tracker)
    {
        _tracker = tracker ?? throw new ArgumentNullException(nameof(tracker));
    }

    public bool IsRunning => _running;

    /// <summary>
    /// Installs <c>WH_MOUSE_LL</c> on a dedicated message-pumping thread and binds <paramref name="onTakeover"/>
    /// strictly to <paramref name="turnEpoch"/>. Returns <see langword="false"/> if the hook could not be installed
    /// cleanly (callers MUST fail closed and avoid borrowing the OS mouse).
    /// </summary>
    public bool Start(long turnEpoch, Action onTakeover)
    {
        ArgumentNullException.ThrowIfNull(onTakeover);

        lock (_lifecycleGate)
        {
            if (_disposed)
                return false;

            Volatile.Write(ref _activeBinding, new TakeoverBinding(turnEpoch, onTakeover));
            if (_running && _hookHandle != nint.Zero)
                return true;

            StopLocked();

            _stopRequested = false;
            var readyTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            LowLevelMouseProc localCallback = HookCallback;
            _pinnedCallback = localCallback;

            var thread = new Thread(() =>
            {
                uint tid = GetCurrentThreadId();
                // Force creation of the Win32 thread message queue BEFORE SetWindowsHookExW and BEFORE
                // signaling readiness so Stop()'s PostThreadMessageW(WM_QUIT) can NEVER be dropped!
                _ = PeekMessageW(out _, nint.Zero, WM_USER, WM_USER, PM_NOREMOVE);

                if (_stopRequested)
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

                if (_stopRequested)
                {
                    _ = UnhookWindowsHookEx(hook);
                    readyTcs.TrySetResult(false);
                    return;
                }

                _hookThreadId = tid;
                _hookHandle = hook;
                _running = true;
                readyTcs.TrySetResult(true);

                try
                {
                    while (!_stopRequested && GetMessageW(out MSG msg, nint.Zero, 0, 0) > 0)
                    {
                        if (msg.message == WM_QUIT)
                            break;
                    }
                }
                finally
                {
                    _running = false;
                    nint toUnhook = Interlocked.Exchange(ref _hookHandle, nint.Zero);
                    if (toUnhook != nint.Zero)
                        _ = UnhookWindowsHookEx(toUnhook);
                    _hookThreadId = 0;
                }
            })
            {
                Name = "Skydive.PhysicalMouseHook",
                IsBackground = true
            };

            _hookThread = thread;
            thread.Start();

            bool signaled = readyTcs.Task.Wait(TimeSpan.FromMilliseconds(500));
            if (!signaled || !readyTcs.Task.Result)
            {
                StopLocked();
                Volatile.Write(ref _activeBinding, null);
                return false;
            }

            return true;
        }
    }

    /// <summary>Stops and unhooks <c>WH_MOUSE_LL</c> cleanly under the lifecycle lock.</summary>
    public void Stop()
    {
        lock (_lifecycleGate)
        {
            Volatile.Write(ref _activeBinding, null);
            StopLocked();
        }
    }

    private void StopLocked()
    {
        _stopRequested = true;
        uint tid = _hookThreadId;
        Thread? threadToJoin = _hookThread;
        _hookThread = null;

        if (tid != 0)
        {
            for (int attempt = 0; attempt < 3; attempt++)
            {
                if (PostThreadMessageW(tid, WM_QUIT, nint.Zero, nint.Zero))
                    break;
                Thread.Sleep(5);
            }
        }

        if (threadToJoin is not null && Thread.CurrentThread.ManagedThreadId != threadToJoin.ManagedThreadId)
            _ = threadToJoin.Join(TimeSpan.FromMilliseconds(400));

        _running = false;
    }

    public void Dispose()
    {
        lock (_lifecycleGate)
        {
            if (_disposed)
                return;
            _disposed = true;
            Volatile.Write(ref _activeBinding, null);
            StopLocked();
        }
        GC.SuppressFinalize(this);
    }

    private nint HookCallback(int nCode, nint wParam, nint lParam)
    {
        if (nCode >= 0 && lParam != nint.Zero && !_stopRequested)
        {
            int msg = unchecked((int)wParam);
            var info = Marshal.PtrToStructure<MSLLHOOKSTRUCT>(lParam);
            bool isInjected = (info.flags & LLMHF_INJECTED) != 0;
            ulong extra = info.dwExtraInfo.ToUInt64();
            bool triggered = false;

            if (msg == WM_MOUSEMOVE)
            {
                var obs = _tracker.ObserveMouseMove(
                    new DesktopPixel(info.pt.X, info.pt.Y),
                    isInjected,
                    extra,
                    PhysicalMouseTakeoverTracker.CurrentMonotonicMs());
                triggered = obs.TriggeredTakeover;
            }
            else if (msg is WM_LBUTTONDOWN or WM_RBUTTONDOWN or WM_MBUTTONDOWN or WM_MOUSEWHEEL or WM_MOUSEHWHEEL)
            {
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

    private const int WH_MOUSE_LL = 14;
    private const uint LLMHF_INJECTED = 0x00000001;
    private const uint WM_QUIT = 0x0012;
    private const uint WM_USER = 0x0400;
    private const uint PM_NOREMOVE = 0x0000;
    private const int WM_MOUSEMOVE = 0x0200;
    private const int WM_LBUTTONDOWN = 0x0201;
    private const int WM_RBUTTONDOWN = 0x0204;
    private const int WM_MBUTTONDOWN = 0x0207;
    private const int WM_MOUSEWHEEL = 0x020A;
    private const int WM_MOUSEHWHEEL = 0x020E;

    private delegate nint LowLevelMouseProc(int nCode, nint wParam, nint lParam);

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
    private static extern nint SetWindowsHookExW(int idHook, LowLevelMouseProc lpfn, nint hMod, uint dwThreadId);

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
