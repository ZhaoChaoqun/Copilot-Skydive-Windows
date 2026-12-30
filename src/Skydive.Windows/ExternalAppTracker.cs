using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Threading;
using Microsoft.Win32.SafeHandles;
using Skydive.Core;

namespace Skydive.Windows;

public sealed class ExternalAppTracker : IDisposable
{
    private const uint EVENT_SYSTEM_FOREGROUND = 0x0003;
    private const uint WINEVENT_OUTOFCONTEXT = 0x0000;
    private const uint WINEVENT_SKIPOWNPROCESS = 0x0002;
    private const int SW_RESTORE = 9;
    private const int DWMWA_EXTENDED_FRAME_BOUNDS = 9;
    private const int PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;

    // Single process-rooted WinEventDelegate prevents CallbackOnCollectedDelegate even if an instance
    // is finalized while an out-of-context WinEvent message is already queued in the Win32 message loop.
    private static readonly ConcurrentDictionary<nint, WeakReference<ExternalAppTracker>> ActiveHooks = new();
    private static readonly WinEventDelegate StaticWinEventCallback = OnStaticForegroundChanged;

    private readonly object _gate = new();
    private readonly Dispatcher? _hookDispatcher;
    private int _hookThreadId;
    private nint _winEventHook;
    private nint _lastObservedForegroundHwnd;
    private int _lastEmittedExternalPid;
    private long _focusGeneration;
    private int _disposed;

    private TrackedWindow? _lastExternal;

    public long FocusGeneration => Volatile.Read(ref _focusGeneration);

    internal nint LastRememberedExternalWindowHandleForPid(int pid)
    {
        if (pid <= 0)
            return 0;
        lock (_gate)
            return _lastExternal is { } remembered && remembered.Pid == pid ? remembered.Hwnd : 0;
    }

    private sealed record TrackedWindow(nint Hwnd, int Pid, string App, string Title, PixelRect Bounds);

    /// <summary>Raised when the active external (non-Skydive) foreground application PID changes (PR #25).</summary>
    public event Action<int>? ActiveExternalAppChanged;

    public ExternalAppTracker(Dispatcher? uiDispatcher = null)
    {
        _hookDispatcher = uiDispatcher ?? Application.Current?.Dispatcher;
        InstallWinEventHook();
        RememberCurrentForeground();
    }

    private void InstallWinEventHook()
    {
        void InstallOnCurrentThread()
        {
            if (Volatile.Read(ref _disposed) != 0)
                return;
            nint hook = SetWinEventHook(
                EVENT_SYSTEM_FOREGROUND,
                EVENT_SYSTEM_FOREGROUND,
                0,
                StaticWinEventCallback,
                0,
                0,
                WINEVENT_OUTOFCONTEXT | WINEVENT_SKIPOWNPROCESS);
            if (hook != 0)
            {
                _hookThreadId = Environment.CurrentManagedThreadId;
                if (Interlocked.CompareExchange(ref _winEventHook, hook, 0) == 0 &&
                    Volatile.Read(ref _disposed) == 0)
                {
                    ActiveHooks[hook] = new WeakReference<ExternalAppTracker>(this);
                }
                else
                {
                    _ = UnhookWinEvent(hook);
                }
            }
        }

        // WINEVENT_OUTOFCONTEXT hooks ONLY deliver callbacks to the message pump of the thread that called
        // SetWinEventHook. When constructed from a ThreadPool prewarm thread, dispatch asynchronously onto
        // the WPF UI Dispatcher thread (never Invoke synchronously, avoiding lock-inversion deadlocks).
        if (_hookDispatcher is { HasShutdownStarted: false, HasShutdownFinished: false } dispatcher &&
            !dispatcher.CheckAccess())
        {
            _ = dispatcher.BeginInvoke(InstallOnCurrentThread);
        }
        else
        {
            InstallOnCurrentThread();
        }
    }

    ~ExternalAppTracker()
    {
        // Never call UnhookWinEvent from the GC Finalizer thread (Win32 requires the installing thread);
        // ActiveHooks weak reference + OnStaticForegroundChanged self-unhooks on the UI message pump.
        Interlocked.Exchange(ref _disposed, 1);
    }

    public bool IsSelfForeground()
    {
        nint fg = GetForegroundWindow();
        if (fg == 0) return false;
        _ = GetWindowThreadProcessId(fg, out int pid);
        return pid == Environment.ProcessId;
    }

    public void RememberCurrentForeground()
    {
        nint fg = GetForegroundWindow();
        if (fg != 0)
            RememberWindow(fg);
    }

    /// <summary>
    /// Unified single write entry point for <see cref="_lastExternal"/> and <see cref="_focusGeneration"/>
    /// (macOS PR #142): always advances <see cref="_focusGeneration"/> on raw HWND changes, tracks live PID
    /// notifications independently, and refuses to overwrite <see cref="_lastExternal"/> with non-recordable
    /// OS system overlays (UAC/Lock/Credential/Start/Search/toast/IME) so <see cref="RestoreExternalFocusAsync"/>
    /// never targets an overlay daemon, while pure self-app filtering stays completely decoupled.
    /// </summary>
    private bool RecordTrackedWindowLocked(
        (nint Hwnd, int Pid, string App, string Title, PixelRect Bounds) info,
        bool trackFocusGeneration)
    {
        if (trackFocusGeneration && info.Hwnd != 0 && info.Hwnd != _lastObservedForegroundHwnd)
        {
            _lastObservedForegroundHwnd = info.Hwnd;
            Interlocked.Increment(ref _focusGeneration);
        }

        bool isOverlay = FocusDispositionClassifier.IsNonRecordableSystemOverlay(info.App);
        if (!isOverlay)
        {
            _lastExternal = new TrackedWindow(info.Hwnd, info.Pid, info.App, info.Title, info.Bounds);
        }

        bool pidChanged = !isOverlay && _lastEmittedExternalPid != info.Pid;
        if (pidChanged)
            _lastEmittedExternalPid = info.Pid;
        return pidChanged;
    }

    public void RememberWindow(nint hwnd)
    {
        if (hwnd == 0 || !IsWindow(hwnd))
            return;

        if (!TryDescribeWindow(hwnd, out var info))
            return;

        if (info.Pid <= 0 || info.Pid == Environment.ProcessId)
            return;

        bool pidChanged;
        lock (_gate)
            pidChanged = RecordTrackedWindowLocked(info, trackFocusGeneration: true);

        if (pidChanged)
            ActiveExternalAppChanged?.Invoke(info.Pid);
    }

    /// <summary>
    /// Returns the live frontmost external (non-Skydive) process ID, falling back to the last remembered
    /// external app PID when Skydive itself is focused, or <c>null</c> if unavailable (PR #25).
    /// </summary>
    public int? GetActiveExternalAppPid()
    {
        nint fg = GetForegroundWindow();
        if (fg != 0 && GetWindowThreadProcessId(fg, out int fgPid) != 0 && fgPid > 0 && fgPid != Environment.ProcessId)
        {
            RememberWindow(fg);
            return fgPid;
        }

        lock (_gate)
        {
            if (_lastExternal is { Pid: > 0 } remembered && remembered.Pid != Environment.ProcessId)
                return remembered.Pid;
        }

        return null;
    }

    public (nint Hwnd, int Pid, string App, string Title, PixelRect Bounds) GetCurrentForegroundInfo()
    {
        nint fg = GetForegroundWindow();
        if (fg != 0 && TryDescribeWindow(fg, out var live) && live.Pid > 0 && live.Pid != Environment.ProcessId)
        {
            bool pidChanged;
            lock (_gate)
                pidChanged = RecordTrackedWindowLocked(live, trackFocusGeneration: true);
            if (pidChanged)
                ActiveExternalAppChanged?.Invoke(live.Pid);
            // Always return real-time live foreground (including intentional SearchHost panels!).
            return live;
        }

        TrackedWindow? remembered;
        lock (_gate)
        {
            remembered = _lastExternal;
        }

        if (remembered is not null && IsWindow(remembered.Hwnd) && IsWindowVisible(remembered.Hwnd))
        {
            _ = GetWindowThreadProcessId(remembered.Hwnd, out int currentPid);
            if (currentPid == remembered.Pid && TryDescribeWindow(remembered.Hwnd, out var refreshed))
            {
                // Only refresh _lastExternal if it STILL points to the same remembered instance (never overwriting
                // a concurrent newer foreground B or mutating _lastEmittedExternalPid!).
                lock (_gate)
                {
                    if (ReferenceEquals(_lastExternal, remembered) &&
                        !FocusDispositionClassifier.IsNonRecordableSystemOverlay(refreshed.App))
                    {
                        _lastExternal = new TrackedWindow(
                            refreshed.Hwnd, refreshed.Pid, refreshed.App, refreshed.Title, refreshed.Bounds);
                    }
                }
                return refreshed;
            }
        }

        return (0, 0, string.Empty, string.Empty, default);
    }

    public async Task<bool> RestoreExternalFocusAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        nint currentFg = GetForegroundWindow();
        if (currentFg != 0)
        {
            _ = GetWindowThreadProcessId(currentFg, out int fgPid);
            if (fgPid > 0 && fgPid != Environment.ProcessId)
            {
                RememberWindow(currentFg);
                return true;
            }
        }

        TrackedWindow? target;
        lock (_gate)
        {
            target = _lastExternal;
        }

        if (target is null || target.Hwnd == 0 || !IsWindow(target.Hwnd) || !IsWindowVisible(target.Hwnd))
            return false;

        _ = GetWindowThreadProcessId(target.Hwnd, out int livePid);
        if (livePid <= 0 || livePid == Environment.ProcessId || livePid != target.Pid)
            return false;

        if (IsIconic(target.Hwnd))
            ShowWindow(target.Hwnd, SW_RESTORE);

        // Request foreground directly via Win32 without simulating fake keystrokes.
        _ = SetForegroundWindow(target.Hwnd);

        long start = Stopwatch.GetTimestamp();
        var timeout = TimeSpan.FromMilliseconds(250);
        while (true)
        {
            nint fg = GetForegroundWindow();
            if (fg == target.Hwnd)
                return true;

            if (fg != 0)
            {
                _ = GetWindowThreadProcessId(fg, out int fgPid);
                if (fgPid == target.Pid && fgPid != Environment.ProcessId)
                    return true;
            }

            if (Stopwatch.GetElapsedTime(start) >= timeout)
                return false;

            await Task.Delay(15, ct).ConfigureAwait(false);
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        nint hook = Interlocked.Exchange(ref _winEventHook, 0);
        if (hook != 0)
        {
            ActiveHooks.TryRemove(hook, out _);
            if (_hookDispatcher is { HasShutdownStarted: false, HasShutdownFinished: false } dispatcher &&
                !dispatcher.CheckAccess())
            {
                _ = dispatcher.BeginInvoke(() => { _ = UnhookWinEvent(hook); });
            }
            else if (_hookThreadId == 0 || Environment.CurrentManagedThreadId == _hookThreadId)
            {
                _ = UnhookWinEvent(hook);
            }
        }
        GC.SuppressFinalize(this);
    }

    private static void OnStaticForegroundChanged(
        nint hWinEventHook,
        uint eventType,
        nint hwnd,
        int idObject,
        int idChild,
        uint idEventThread,
        uint dwmsEventTime)
    {
        if (hwnd == 0)
            return;
        if (ActiveHooks.TryGetValue(hWinEventHook, out var weak))
        {
            if (weak.TryGetTarget(out var tracker))
            {
                tracker.OnForegroundChanged(hwnd);
                return;
            }
            ActiveHooks.TryRemove(hWinEventHook, out _);
            _ = UnhookWinEvent(hWinEventHook);
        }
    }

    private void OnForegroundChanged(nint hwnd)
    {
        if (Volatile.Read(ref _disposed) != 0 || hwnd == 0)
            return;

        lock (_gate)
        {
            if (hwnd != _lastObservedForegroundHwnd)
            {
                _lastObservedForegroundHwnd = hwnd;
                Interlocked.Increment(ref _focusGeneration);
            }
        }
        RememberWindow(hwnd);
    }

    internal static bool TryDescribeWindow(
        nint hwnd,
        out (nint Hwnd, int Pid, string App, string Title, PixelRect Bounds) info)
    {
        info = default;
        if (hwnd == 0 || !IsWindow(hwnd))
            return false;

        if (GetWindowThreadProcessId(hwnd, out int outerPid) == 0 || outerPid <= 0)
            return false;

        var (_, app) = ResolveEffectiveApp(hwnd, outerPid);
        string title = GetWindowTitle(hwnd);
        PixelRect bounds = GetWindowBounds(hwnd);

        info = (hwnd, outerPid, app, title, bounds);
        return true;
    }

    internal static (int EffectivePid, string AppName) ResolveEffectiveApp(nint hwnd, int outerPid)
    {
        string outerName = ResolveProcessName(outerPid);
        if (!string.Equals(outerName, "ApplicationFrameHost", StringComparison.OrdinalIgnoreCase))
            return (outerPid, outerName);

        int childPid = FindHostedUwpProcessId(hwnd, outerPid);
        if (childPid > 0 && childPid != outerPid)
        {
            string childName = ResolveProcessName(childPid);
            if (!string.IsNullOrEmpty(childName))
                return (childPid, childName);
        }

        return (outerPid, outerName);
    }

    internal static int FindHostedUwpProcessId(nint parentHwnd, int outerPid)
    {
        int foundPid = 0;
        _ = EnumChildWindows(parentHwnd, (child, _) =>
        {
            if (GetWindowThreadProcessId(child, out int pid) != 0 && pid > 0 && pid != outerPid)
            {
                foundPid = pid;
                return false;
            }
            return true;
        }, 0);
        return foundPid;
    }

    internal static string ResolveProcessName(int pid)
    {
        if (pid <= 0) return string.Empty;

        using var handle = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (!handle.IsInvalid)
        {
            var sb = new StringBuilder(512);
            int capacity = sb.Capacity;
            if (QueryFullProcessImageNameW(handle, 0, sb, ref capacity) && capacity > 0)
            {
                string path = sb.ToString(0, capacity);
                string fileName = Path.GetFileNameWithoutExtension(path);
                if (!string.IsNullOrEmpty(fileName))
                    return fileName;
            }
        }

        try
        {
            using var proc = Process.GetProcessById(pid);
            return proc.ProcessName;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or Win32Exception)
        {
            return string.Empty;
        }
    }

    internal static string GetWindowTitle(nint hwnd)
    {
        int length = GetWindowTextLengthW(hwnd);
        if (length <= 0) return string.Empty;
        int cap = Math.Min(length + 1, 1024);
        var sb = new StringBuilder(cap);
        int copied = GetWindowTextW(hwnd, sb, sb.Capacity);
        return copied > 0 ? sb.ToString(0, copied) : string.Empty;
    }

    internal static PixelRect GetWindowBounds(nint hwnd)
    {
        if (DwmGetWindowAttribute(hwnd, DWMWA_EXTENDED_FRAME_BOUNDS, out NativeRect dwmRect, 16) == 0 &&
            PixelRect.TryEnclose(dwmRect.Left, dwmRect.Top, dwmRect.Right, dwmRect.Bottom, out var dwmBounds))
        {
            return dwmBounds;
        }

        if (GetWindowRect(hwnd, out NativeRect winRect) &&
            PixelRect.TryEnclose(winRect.Left, winRect.Top, winRect.Right, winRect.Bottom, out var winBounds))
        {
            return winBounds;
        }

        return default;
    }

    private delegate void WinEventDelegate(
        nint hWinEventHook,
        uint eventType,
        nint hwnd,
        int idObject,
        int idChild,
        uint idEventThread,
        uint dwmsEventTime);

    private delegate bool EnumChildCallback(nint hwnd, nint lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [DllImport("user32.dll")]
    private static extern nint SetWinEventHook(
        uint eventMin,
        uint eventMax,
        nint hmodWinEventProc,
        WinEventDelegate lpfnWinEventProc,
        uint idProcess,
        uint idThread,
        uint dwFlags);

    [DllImport("user32.dll")]
    private static extern bool UnhookWinEvent(nint hWinEventHook);

    [DllImport("user32.dll")]
    private static extern nint GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(nint hwnd);

    [DllImport("user32.dll")]
    private static extern bool IsWindow(nint hwnd);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(nint hwnd);

    [DllImport("user32.dll")]
    private static extern bool IsIconic(nint hwnd);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(nint hwnd, int nCmdShow);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint hwnd, out int pid);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern int GetWindowTextLengthW(nint hwnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int GetWindowTextW(nint hwnd, StringBuilder lpString, int nMaxCount);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(nint hwnd, out NativeRect lpRect);

    [DllImport("user32.dll")]
    private static extern bool EnumChildWindows(nint hwndParent, EnumChildCallback lpEnumFunc, nint lParam);

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(nint hwnd, int dwAttribute, out NativeRect pvAttribute, int cbAttribute);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeProcessHandle OpenProcess(int dwDesiredAccess, bool bInheritHandle, int dwProcessId);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern bool QueryFullProcessImageNameW(
        SafeProcessHandle hProcess,
        int dwFlags,
        StringBuilder lpExeName,
        ref int lpdwSize);
}
