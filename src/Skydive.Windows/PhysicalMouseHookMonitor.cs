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
    private readonly PhysicalMouseTakeoverTracker _tracker;
    private readonly object _gate = new();

    private Thread? _hookThread;
    private uint _hookThreadId;
    private nint _hookHandle;
    private LowLevelMouseProc? _pinnedCallback;
    private bool _running;
    private bool _disposed;

    public event Action? TakeoverDetected;

    public PhysicalMouseHookMonitor(PhysicalMouseTakeoverTracker tracker)
    {
        _tracker = tracker ?? throw new ArgumentNullException(nameof(tracker));
    }

    public bool IsRunning { get { lock (_gate) return _running; } }

    /// <summary>Starts the dedicated <c>WH_MOUSE_LL</c> message loop if not already running.</summary>
    public bool Start()
    {
        ManualResetEventSlim? ready = null;
        Thread? threadToStart = null;
        bool installed = false;

        lock (_gate)
        {
            if (_disposed)
                return false;
            if (_running)
                return true;

            ready = new ManualResetEventSlim(false);
            _pinnedCallback = HookCallback;
            var localReady = ready;
            var localCallback = _pinnedCallback;

            threadToStart = new Thread(() =>
            {
                uint tid = GetCurrentThreadId();
                nint hMod = GetModuleHandleW(null);
                nint hook = SetWindowsHookExW(WH_MOUSE_LL, localCallback, hMod, 0);
                bool ok = hook != nint.Zero;
                lock (_gate)
                {
                    _hookThreadId = ok ? tid : 0;
                    _hookHandle = hook;
                    installed = ok;
                    _running = ok;
                }
                localReady.Set();

                if (!ok)
                    return;

                try
                {
                    while (GetMessageW(out MSG msg, nint.Zero, 0, 0) > 0)
                    {
                        if (msg.message == WM_QUIT)
                            break;
                    }
                }
                finally
                {
                    lock (_gate)
                    {
                        if (_hookHandle != nint.Zero)
                        {
                            _ = UnhookWindowsHookEx(_hookHandle);
                            _hookHandle = nint.Zero;
                        }
                        _hookThreadId = 0;
                        _running = false;
                    }
                }
            })
            {
                Name = "Skydive.PhysicalMouseHook",
                IsBackground = true
            };

            _hookThread = threadToStart;
        }

        // Start & wait strictly OUTSIDE _gate so the worker thread can acquire _gate without deadlocking.
        try
        {
            threadToStart.Start();
            ready.Wait(TimeSpan.FromMilliseconds(500));
            lock (_gate)
                return installed;
        }
        finally
        {
            ready.Dispose();
        }
    }

    /// <summary>Stops and unhooks <c>WH_MOUSE_LL</c> promptly without blocking the WPF UI thread.</summary>
    public void Stop()
    {
        Thread? threadToJoin;
        uint tid;
        lock (_gate)
        {
            if (!_running && _hookHandle == nint.Zero)
                return;
            tid = _hookThreadId;
            threadToJoin = _hookThread;
            _hookThread = null;
        }

        if (tid != 0)
            _ = PostThreadMessageW(tid, WM_QUIT, nint.Zero, nint.Zero);

        if (threadToJoin is not null && Thread.CurrentThread.ManagedThreadId != threadToJoin.ManagedThreadId)
            _ = threadToJoin.Join(TimeSpan.FromMilliseconds(250));
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
                return;
            _disposed = true;
        }
        Stop();
        GC.SuppressFinalize(this);
    }

    private nint HookCallback(int nCode, nint wParam, nint lParam)
    {
        if (nCode >= 0 && lParam != nint.Zero)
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
                var handler = TakeoverDetected;
                if (handler is not null)
                    ThreadPool.UnsafeQueueUserWorkItem(static h => (h as Action)?.Invoke(), handler);
            }
        }

        return CallNextHookEx(nint.Zero, nCode, wParam, lParam);
    }

    private const int WH_MOUSE_LL = 14;
    private const uint LLMHF_INJECTED = 0x00000001;
    private const uint WM_QUIT = 0x0012;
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
    private static extern int GetMessageW(out MSG lpMsg, nint hWnd, uint wMsgFilterMin, uint wMsgFilterMax);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern bool PostThreadMessageW(uint idThread, uint msg, nint wParam, nint lParam);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern uint GetCurrentThreadId();

    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern nint GetModuleHandleW(string? lpModuleName);
}
