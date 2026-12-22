using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Skydive.Core;

namespace Skydive.Windows;

internal sealed class LocatorException(string message) : Exception(message) { }

internal sealed record WindowTarget(nint Handle, int ProcessId, long Started, string App, string Title)
{
    public string Caption => $"{Title}  ·  {App} ({ProcessId})";
}

internal sealed record WindowFrame(WindowTarget Target, PixelRect Bounds, uint Dpi, nint Monitor)
{
    public void RequireCurrent(CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        if (WindowAccess.Current(Target) != this)
            throw new LocatorException("目标窗口、焦点或显示比例已变化。请重新选择窗口。");
    }
}

internal static class WindowAccess
{
    private static readonly HashSet<string> Excluded = new(StringComparer.OrdinalIgnoreCase)
    {
        "LogonUI", "LockApp", "CredentialUIBroker", "consent", "SecurityHealthSystray",
        "1Password", "Bitwarden", "KeePass", "KeePassXC", "LastPass", "Dashlane", "ProtonPass", "NordPass",
        "WindowsTerminal", "OpenConsole", "conhost", "cmd", "powershell", "pwsh", "mintty"
    };

    public static List<WindowTarget> ListWindows()
    {
        var results = new List<WindowTarget>();
        if (!EnumWindows((handle, _) =>
        {
            if (ExternalWindow(handle) is { } target)
                results.Add(target);
            return true;
        }, 0))
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        return results;
    }

    public static WindowTarget? ExternalWindow(nint handle) => Describe(handle, allowPractice: false);

    public static WindowTarget Practice(nint handle) =>
        Describe(handle, allowPractice: true) is { } target && target.ProcessId == Environment.ProcessId
            ? target : throw new LocatorException("练习窗口已关闭或不可见。请重新打开。");

    public static async Task<WindowFrame> ActivateAsync(
        WindowTarget target, CancellationToken cancellation, Action<string> showStatus)
    {
        cancellation.ThrowIfCancellationRequested();
        if (Describe(target.Handle, target.ProcessId == Environment.ProcessId) != target)
            throw new LocatorException("所选窗口已变化或不再可用。请重新选择窗口。");
        if (!IsForeground(target))
        {
            // Windows may deny the request or complete cross-process activation asynchronously.
            // Ask once and wait for the user; never simulate input to force a focus change.
            bool requested = SetForegroundWindow(target.Handle);
            if (!requested || !IsForeground(target))
                showStatus("请在 5 秒内手动切换到所选窗口。未确认前不会读取控件或画面。");
            long start = Stopwatch.GetTimestamp();
            while (!IsForeground(target))
            {
                if (Stopwatch.GetElapsedTime(start) >= TimeSpan.FromSeconds(5))
                    throw new LocatorException("目标窗口未获得焦点，本次请求已取消。");
                await Task.Delay(50, cancellation);
            }
        }
        cancellation.ThrowIfCancellationRequested();
        return Current(target) ?? throw new LocatorException("无法确认前台窗口的身份和位置，已停止读取。");
    }

    public static WindowFrame? Current(WindowTarget target)
    {
        var handle = target.Handle;
        if (GetForegroundWindow() != handle ||
            Describe(handle, target.ProcessId == Environment.ProcessId) != target ||
            DwmGetWindowAttribute(handle, 9 /* DWMWA_EXTENDED_FRAME_BOUNDS */, out NativeRect rect, 16) != 0 ||
            !PixelRect.TryEnclose(rect.Left, rect.Top, rect.Right, rect.Bottom, out var bounds))
            return null;

        uint dpi = GetDpiForWindow(handle);
        nint monitor = MonitorFromWindow(handle, 0);
        return dpi != 0 && monitor != 0 && GetForegroundWindow() == handle
            ? new WindowFrame(target, bounds, dpi, monitor) : null;
    }

    public static bool IsForeground(WindowTarget target) => GetForegroundWindow() == target.Handle;

    public static bool IsUncovered(WindowFrame frame, PixelRect box)
    {
        if (!frame.Bounds.Contains(box)) return false;
        bool OwnsPoint(int x, int y) =>
            GetAncestor(WindowFromPoint(new Point(x, y)), 2 /* GA_ROOT */) == frame.Target.Handle;
        int right = (int)(box.Right - 1), bottom = (int)(box.Bottom - 1);
        return OwnsPoint(box.Left + box.Width / 2, box.Top + box.Height / 2) &&
               OwnsPoint(box.Left, box.Top) && OwnsPoint(right, box.Top) &&
               OwnsPoint(box.Left, bottom) && OwnsPoint(right, bottom);
    }

    private static WindowTarget? Describe(nint handle, bool allowPractice)
    {
        if (handle == 0 || !IsWindowVisible(handle) || !IsWindowEnabled(handle) || IsIconic(handle) ||
            handle == GetShellWindow() || (GetWindowLongW(handle, -20) & 0x80) != 0 ||
            DwmGetWindowAttribute(handle, 14 /* DWMWA_CLOAKED */, out int cloaked, 4) != 0 || cloaked != 0 ||
            (GetWindowDisplayAffinity(handle, out uint affinity) && affinity != 0) ||
            GetWindowThreadProcessId(handle, out int pid) == 0 || pid <= 0 ||
            (!allowPractice && pid == Environment.ProcessId))
            return null;

        try
        {
            using var process = Process.GetProcessById(pid);
            string app = process.ProcessName;
            if (Excluded.Contains(app)) return null;
            long started = process.StartTime.ToUniversalTime().Ticks;
            var title = new StringBuilder(512);
            int length = GetWindowTextW(handle, title, title.Capacity);
            if (length <= 0 || length == title.Capacity - 1 || string.IsNullOrWhiteSpace(title.ToString()))
                return null;
            return new WindowTarget(handle, pid, started, app, title.ToString());
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException or Win32Exception)
        {
            // A disappearing or inaccessible process must not become an authorizable target.
            return null;
        }
    }

    private delegate bool EnumCallback(nint handle, nint state);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct Point(int X, int Y);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool EnumWindows(EnumCallback callback, nint state);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(nint hwnd);
    [DllImport("user32.dll")] private static extern bool IsWindowEnabled(nint hwnd);
    [DllImport("user32.dll")] private static extern bool IsIconic(nint hwnd);
    [DllImport("user32.dll")] private static extern nint GetShellWindow();
    [DllImport("user32.dll", ExactSpelling = true)] private static extern int GetWindowLongW(nint hwnd, int index);
    [DllImport("user32.dll")] private static extern bool GetWindowDisplayAffinity(nint hwnd, out uint affinity);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint hwnd, out int pid);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int GetWindowTextW(nint hwnd, StringBuilder title, int size);
    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(nint hwnd);
    [DllImport("user32.dll")] private static extern uint GetDpiForWindow(nint hwnd);
    [DllImport("user32.dll")] private static extern nint MonitorFromWindow(nint hwnd, uint flags);
    [DllImport("user32.dll")] private static extern nint WindowFromPoint(Point point);
    [DllImport("user32.dll")] private static extern nint GetAncestor(nint hwnd, uint flags);
    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(nint hwnd, int attribute, out NativeRect value, int size);
    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(nint hwnd, int attribute, out int value, int size);
}
