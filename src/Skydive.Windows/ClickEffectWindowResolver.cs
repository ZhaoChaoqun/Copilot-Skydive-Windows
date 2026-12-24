using System.Runtime.InteropServices;
using System.Text;
using Skydive.Core;

namespace Skydive.Windows;

/// <summary>
/// Live Win32 target window resolver for Aurora &amp; Spark window edge-glow click effects
/// (aligned 1:1 with macOS PR #43 `ClickEffectWindowResolver` + adversarial review fix).
/// Uses <c>WindowFromPoint -> GetAncestor(GA_ROOT)</c> fast path + front-to-back <c>EnumWindows</c> Z-order scan,
/// measuring crisp visual window bounds via <c>DwmGetWindowAttribute(DWMWA_EXTENDED_FRAME_BOUNDS)</c> with
/// <c>GetWindowRect</c> fallback, while failing closed on own PID, cloaked/minimized/invisible windows,
/// tool/overlay windows, desktop wallpaper/taskbar shells, near-zero alpha windows, and tiny helpers (&lt;120x80).
/// </summary>
public static class ClickEffectWindowResolver
{
    private const uint GA_ROOT = 2;
    private const int GWL_EXSTYLE = -20;
    private const int WS_EX_TOOLWINDOW = 0x00000080;
    private const int WS_EX_LAYERED = 0x00080000;
    private const uint LWA_ALPHA = 0x00000002;
    private const int DWMWA_EXTENDED_FRAME_BOUNDS = 9;
    private const int DWMWA_CLOAKED = 14;

    public static LiveWindowLookupResult ResolveLiveTargetWindow(DesktopPixel point)
    {
        int ownPid = Environment.ProcessId;

        try
        {
            // Fast path: check top-level root window directly under `point`.
            // If the point hits desktop wallpaper (`Progman` / `WorkerW`) or taskbar (`Shell_TrayWnd`),
            // return authoritative empty-desktop `Resolved(null)` immediately so we never ghost-highlight an obscured window.
            nint directHwnd = WindowFromPoint(new NativePoint { X = point.X, Y = point.Y });
            if (directHwnd != 0)
            {
                nint rootHwnd = GetAncestor(directHwnd, GA_ROOT);
                if (rootHwnd == 0)
                    rootHwnd = directHwnd;

                string directClass = GetWindowClassName(rootHwnd);
                if (ClickEffectWindowFilter.IsDesktopShellClassName(directClass))
                    return LiveWindowLookupResult.Resolved(null);

                if (TryBuildCandidate(rootHwnd, out var directCandidate) &&
                    ClickEffectWindowFilter.IsEligibleCandidate(directCandidate, ownPid) &&
                    ClickEffectWindowFilter.ContainsPixel(directCandidate.Bounds, point))
                {
                    return LiveWindowLookupResult.Resolved(directCandidate.Bounds);
                }
            }

            // Z-order scan via EnumWindows (front-to-back) handles clicking through Skydive's own overlays
            // or non-interactive transparent chrome layers above an external app window.
            var candidates = new List<ClickEffectWindowCandidate>(24);
            bool hitDesktopShell = false;
            bool enumerated = EnumWindows((hwnd, _) =>
            {
                if (hwnd == 0 || !IsWindowVisible(hwnd) || IsIconic(hwnd))
                    return true;

                string className = GetWindowClassName(hwnd);
                bool isDesktop = ClickEffectWindowFilter.IsDesktopShellClassName(className);
                if (isDesktop)
                {
                    PixelRect shellBounds = GetVisualWindowBounds(hwnd);
                    if (ClickEffectWindowFilter.ContainsPixel(shellBounds, point) &&
                        (string.Equals(className, "Progman", StringComparison.OrdinalIgnoreCase) ||
                         string.Equals(className, "WorkerW", StringComparison.OrdinalIgnoreCase)))
                    {
                        hitDesktopShell = true;
                        return false;
                    }
                    return true;
                }

                if (TryBuildCandidate(hwnd, out var candidate))
                {
                    candidates.Add(candidate);
                    if (ClickEffectWindowFilter.IsEligibleCandidate(candidate, ownPid) &&
                        ClickEffectWindowFilter.ContainsPixel(candidate.Bounds, point))
                    {
                        return false;
                    }
                }
                return true;
            }, 0);

            if (!enumerated && candidates.Count == 0 && !hitDesktopShell)
                return LiveWindowLookupResult.Unavailable;

            PixelRect? resolved = ClickEffectWindowFilter.ResolveWindowRect(point, candidates, ownPid);
            return LiveWindowLookupResult.Resolved(resolved);
        }
        catch
        {
            return LiveWindowLookupResult.Unavailable;
        }
    }

    public static PixelRect? ResolveLiveTargetWindowRect(DesktopPixel point)
    {
        var result = ResolveLiveTargetWindow(point);
        return result.IsAvailable ? result.WindowRect : null;
    }

    private static bool TryBuildCandidate(nint hwnd, out ClickEffectWindowCandidate candidate)
    {
        candidate = default!;
        if (hwnd == 0 || !IsWindowVisible(hwnd))
            return false;

        bool isMinimized = IsIconic(hwnd);
        if (isMinimized)
            return false;

        _ = GetWindowThreadProcessId(hwnd, out int pid);
        if (pid <= 0)
            return false;

        bool isCloaked = DwmGetWindowAttributeInt(hwnd, DWMWA_CLOAKED, out int cloaked, sizeof(int)) == 0 && cloaked != 0;
        int exStyle = GetWindowLongW(hwnd, GWL_EXSTYLE);
        bool isToolWindow = (exStyle & WS_EX_TOOLWINDOW) != 0;
        string className = GetWindowClassName(hwnd);
        bool isDesktopShell = ClickEffectWindowFilter.IsDesktopShellClassName(className);

        double alpha = 1.0;
        if ((exStyle & WS_EX_LAYERED) != 0 &&
            GetLayeredWindowAttributes(hwnd, out _, out byte bAlpha, out uint flags) &&
            (flags & LWA_ALPHA) != 0)
        {
            alpha = bAlpha / 255.0;
        }

        PixelRect bounds = GetVisualWindowBounds(hwnd);
        candidate = new ClickEffectWindowCandidate(
            ProcessId: pid,
            IsVisible: true,
            IsMinimized: isMinimized,
            IsCloaked: isCloaked,
            IsToolWindow: isToolWindow,
            IsDesktopShellWindow: isDesktopShell,
            Alpha: alpha,
            Bounds: bounds);
        return true;
    }

    private static PixelRect GetVisualWindowBounds(nint hwnd)
    {
        if (DwmGetWindowAttributeRect(hwnd, DWMWA_EXTENDED_FRAME_BOUNDS, out NativeRect dwmRect, 16) == 0 &&
            PixelRect.TryEnclose(dwmRect.Left, dwmRect.Top, dwmRect.Right, dwmRect.Bottom, out var dwmBounds) &&
            dwmBounds.IsValid)
        {
            return dwmBounds;
        }

        if (GetWindowRect(hwnd, out NativeRect winRect) &&
            PixelRect.TryEnclose(winRect.Left, winRect.Top, winRect.Right, winRect.Bottom, out var winBounds) &&
            winBounds.IsValid)
        {
            return winBounds;
        }

        return default;
    }

    private static string GetWindowClassName(nint hwnd)
    {
        var sb = new StringBuilder(128);
        int len = GetClassNameW(hwnd, sb, sb.Capacity);
        return len > 0 ? sb.ToString(0, len) : string.Empty;
    }

    private delegate bool EnumWindowsCallback(nint hwnd, nint lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern nint WindowFromPoint(NativePoint pt);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern nint GetAncestor(nint hwnd, uint gaFlags);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern bool EnumWindows(EnumWindowsCallback lpEnumFunc, nint lParam);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern bool IsWindowVisible(nint hwnd);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern bool IsIconic(nint hwnd);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern uint GetWindowThreadProcessId(nint hwnd, out int lpdwProcessId);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern int GetWindowLongW(nint hwnd, int nIndex);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern bool GetLayeredWindowAttributes(nint hwnd, out uint pcrKey, out byte pbAlpha, out uint pdwFlags);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern bool GetWindowRect(nint hwnd, out NativeRect lpRect);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int GetClassNameW(nint hwnd, StringBuilder lpClassName, int nMaxCount);

    [DllImport("dwmapi.dll", EntryPoint = "DwmGetWindowAttribute", ExactSpelling = true)]
    private static extern int DwmGetWindowAttributeInt(nint hwnd, int dwAttribute, out int pvAttribute, int cbAttribute);

    [DllImport("dwmapi.dll", EntryPoint = "DwmGetWindowAttribute", ExactSpelling = true)]
    private static extern int DwmGetWindowAttributeRect(nint hwnd, int dwAttribute, out NativeRect pvAttribute, int cbAttribute);
}
