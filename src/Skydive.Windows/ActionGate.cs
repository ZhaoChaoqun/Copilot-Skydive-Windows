using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Automation;
using Microsoft.Win32.SafeHandles;
using Skydive.Core;

namespace Skydive.Windows;

public readonly record struct GateDecision(bool Allowed, string Code, string Message)
{
    public static GateDecision Allow { get; } = new(true, "ok", string.Empty);

    public static GateDecision Deny(string code, string message) => new(false, code, message);
}

public sealed class ActionGate
{
    private const int PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
    private const int TOKEN_QUERY = 0x0008;
    private const int TokenElevation = 20;
    private const int ERROR_ACCESS_DENIED = 5;
    private const uint GA_ROOT = 2;
    private const int GWL_STYLE = -16;
    private const int GWL_EXSTYLE = -20;
    private const int WS_EX_TRANSPARENT = 0x20;
    private const int ES_MULTILINE = 0x0004;
    private const int ES_PASSWORD = 0x0020;
    private const int ES_READONLY = 0x0800;
    private const int SM_XVIRTUALSCREEN = 76;
    private const int SM_YVIRTUALSCREEN = 77;
    private const int SM_CXVIRTUALSCREEN = 78;
    private const int SM_CYVIRTUALSCREEN = 79;
    private const int UiaFocusTimeoutMs = 300;

    // Sensitive authentication, OS security/lock screens, and password managers only.
    // Normal user apps (Edge, Chrome, VS Code, Notepad, Office, Calculator, Explorer, Terminal) are allowed.
    private static readonly HashSet<string> ForbiddenProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "LogonUI",
        "LockApp",
        "CredentialUIBroker",
        "consent",
        "SecurityHealthSystray",
        "1Password",
        "Bitwarden",
        "KeePass",
        "KeePassXC",
        "LastPass",
        "Dashlane",
        "ProtonPass",
        "NordPass",
        "RoboForm",
        "Enpass"
    };

    private static readonly bool SelfElevated = QueryTokenElevated(Environment.ProcessId) == ElevationState.Elevated;
    private readonly SemaphoreSlim _uiaGate = new(1, 1);
    internal bool AllowAllForUnitTests { get; set; }

    private enum ElevationState
    {
        Standard,
        Elevated,
        AccessDenied,
        Unavailable
    }

    public static bool IsProcessForbidden(string? processName)
    {
        if (string.IsNullOrWhiteSpace(processName))
            return false;

        string normalized = processName.Trim();
        int slash = normalized.LastIndexOfAny(['\\', '/']);
        if (slash >= 0 && slash + 1 < normalized.Length)
            normalized = normalized[(slash + 1)..];

        if (normalized.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            normalized = normalized[..^4];

        return ForbiddenProcesses.Contains(normalized);
    }

    internal static bool HasInteractiveDesktop()
    {
        const uint readObjects = 1;
        const int nameIndex = 2;
        nint input = OpenInputDesktop(0, false, readObjects);
        if (input == 0)
            return false;
        try
        {
            var name = new StringBuilder(128);
            return GetUserObjectInformationW(input, nameIndex, name, name.Capacity * sizeof(char), out _) &&
                   string.Equals(name.ToString(), "Default", StringComparison.OrdinalIgnoreCase);
        }
        finally { CloseDesktop(input); }
    }

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern nint OpenInputDesktop(uint flags, bool inherit, uint access);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern bool CloseDesktop(nint desktop);

    [DllImport("user32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern bool GetUserObjectInformationW(nint obj, int index, StringBuilder data, int length, out int needed);

    public bool IsWindowCaptureAllowed(nint hwnd)
    {
        if (hwnd == 0)
            return true;

        if (!IsWindow(hwnd))
            return false;

        if (GetWindowThreadProcessId(hwnd, out int outerPid) == 0 || outerPid <= 0)
            return false;

        if (outerPid == Environment.ProcessId)
            return false;

        string outerName = ExternalAppTracker.ResolveProcessName(outerPid);
        if (IsProcessForbidden(outerName))
            return false;

        var (effectivePid, effectiveName) = ExternalAppTracker.ResolveEffectiveApp(hwnd, outerPid);
        if (effectivePid == Environment.ProcessId || IsProcessForbidden(effectiveName))
            return false;

        return true;
    }

    public GateDecision VerifyWindowAllowed(nint hwnd) => VerifyWindowAllowed(hwnd, allowSelf: false);

    private GateDecision VerifyWindowAllowed(nint hwnd, bool allowSelf)
    {
        if (hwnd == 0 || !IsWindow(hwnd))
            return GateDecision.Deny("target.unavailable", "Target window is no longer available.");

        if (GetWindowThreadProcessId(hwnd, out int outerPid) == 0 || outerPid <= 0)
            return GateDecision.Deny("target.unavailable", "Could not resolve target window process.");

        string? windowTitle = QaSandboxPolicy is { IsEnabled: true } ? ReadWindowTitle(hwnd) : null;
        var outerDecision = VerifyProcessAllowed(outerPid, allowSelf: allowSelf, windowTitle: windowTitle);
        if (!outerDecision.Allowed)
            return outerDecision;

        var (effectivePid, effectiveName) = ExternalAppTracker.ResolveEffectiveApp(hwnd, outerPid);
        if (effectivePid != outerPid)
        {
            var innerDecision = VerifyProcessAllowed(effectivePid, effectiveName, allowSelf: allowSelf, windowTitle: windowTitle);
            if (!innerDecision.Allowed)
                return innerDecision;
        }

        return GateDecision.Allow;
    }

    private static string? ReadWindowTitle(nint hwnd)
    {
        var sb = new StringBuilder(256);
        int len = GetWindowTextW(hwnd, sb, sb.Capacity);
        return len > 0 ? sb.ToString(0, len) : null;
    }

    private static readonly HashSet<string> GlobalShellSymbolicShortcuts = new(StringComparer.OrdinalIgnoreCase)
    {
        "search",
        "show_desktop",
        "task_view",
        "desktop_left",
        "desktop_right"
    };

    private static readonly HashSet<string> GlobalShellCanonicalChords = new(StringComparer.OrdinalIgnoreCase)
    {
        "s+win",          // win+s
        "d+win",          // win+d
        "tab+win",        // win+tab
        "e+win",          // win+e
        "r+win",          // win+r
        "alt+tab",        // alt+tab
        "ctrl+left+win",  // win+ctrl+left / ctrl+win+left
        "ctrl+right+win"  // win+ctrl+right / ctrl+win+right
    };

    public static bool IsGlobalShellHotkey(string? chord)
    {
        if (string.IsNullOrWhiteSpace(chord))
            return false;

        string trimmed = chord.Trim();
        if (GlobalShellSymbolicShortcuts.Contains(trimmed))
            return true;

        string[] rawParts = trimmed.Split('+');
        if (rawParts.Length < 2)
            return false;

        var normalized = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string raw in rawParts)
        {
            string token = raw.Trim().ToLowerInvariant();
            if (token.Length == 0)
                return false;

            string canonical = token switch
            {
                "win" or "windows" or "cmd" or "command" or "meta" or "super" or "lwin" or "rwin" => "win",
                "ctrl" or "control" or "lctrl" or "lcontrol" or "rctrl" or "rcontrol" => "ctrl",
                "alt" or "option" or "opt" or "lalt" or "ralt" or "roption" or "menu" => "alt",
                "shift" or "lshift" or "rshift" => "shift",
                "arrowleft" => "left",
                "arrowright" => "right",
                _ => token
            };

            if (!normalized.Add(canonical))
                return false;
        }

        string key = string.Join('+', normalized.OrderBy(static k => k, StringComparer.Ordinal));
        return GlobalShellCanonicalChords.Contains(key);
    }

    private static readonly HashSet<string> SystemChromeClasses = new(StringComparer.OrdinalIgnoreCase)
    {
        "Shell_TrayWnd",
        "Shell_SecondaryTrayWnd",
        "NotifyIconOverflowWindow",
        "TopLevelOverflowWindow"
    };

    internal static bool IsInteractiveOwnWindow(nint hwnd)
    {
        if (hwnd == 0 || GetWindowThreadProcessId(hwnd, out int pid) == 0 || pid != Environment.ProcessId)
            return false;
        nint root = GetAncestor(hwnd, GA_ROOT);
        if (root == 0 || !IsWindowVisible(root) || !IsWindowEnabled(root) ||
            GetWindowThreadProcessId(root, out int rootPid) == 0 || rootPid != pid)
            return false;
        int style = GetWindowLongW(root, GWL_EXSTYLE);
        return (style != 0 || Marshal.GetLastWin32Error() == 0) && (style & WS_EX_TRANSPARENT) == 0;
    }

    internal static bool IsOwnPointerTarget(DesktopPixel point)
    {
        // Hit-test the actual topmost HWND. A covered window or an external drag over the HUD is not ours.
        if (!IsInteractiveOwnWindow(WindowFromPoint(new NativePoint(point.X, point.Y))))
            return false;
        var gui = new GUITHREADINFO { cbSize = (uint)Marshal.SizeOf<GUITHREADINFO>() };
        return GetGUIThreadInfo(0, ref gui) && (gui.hwndCapture == 0 || IsInteractiveOwnWindow(gui.hwndCapture));
    }

    internal static bool IsPointOnWindow(DesktopPixel point, nint window) =>
        window != 0 && GetAncestor(WindowFromPoint(new NativePoint(point.X, point.Y)), GA_ROOT) == window;

    public bool IsSystemChromeAtPoint(DesktopPixel pixel)
    {
        nint hwnd = WindowFromPoint(new NativePoint(pixel.X, pixel.Y));
        if (hwnd == 0) return false;
        nint root = GetAncestor(hwnd, GA_ROOT);
        nint target = root != 0 ? root : hwnd;
        var cls = new StringBuilder(128);
        if (GetClassNameW(target, cls, cls.Capacity) <= 0)
            return false;
        return SystemChromeClasses.Contains(cls.ToString());
    }

    public GateDecision VerifyHotkeyAllowed(string chord) =>
        VerifyHotkeyAllowedCore(chord, GetForegroundWindow(), checkLiveUiaFocus: true);

    public GateDecision VerifyHotkeyAllowed(string chord, nint foregroundHwnd) =>
        VerifyHotkeyAllowedCore(chord, foregroundHwnd, checkLiveUiaFocus: false);

    internal GateDecision VerifyProcessForHotkey(string chord, int pid, string? knownProcessName = null)
    {
        if (string.IsNullOrWhiteSpace(chord))
            return GateDecision.Deny("input.invalid_chord", "Hotkey chord cannot be empty.");
        return VerifyProcessAllowed(pid, knownProcessName, allowSelf: IsGlobalShellHotkey(chord));
    }

    private GateDecision VerifyHotkeyAllowedCore(string chord, nint foregroundHwnd, bool checkLiveUiaFocus)
    {
        if (AllowAllForUnitTests)
            return GateDecision.Allow;

        if (string.IsNullOrWhiteSpace(chord))
            return GateDecision.Deny("input.invalid_chord", "Hotkey chord cannot be empty.");

        bool allowSelf = IsGlobalShellHotkey(chord);

        if (foregroundHwnd != 0)
        {
            var fgDecision = VerifyWindowAllowed(foregroundHwnd, allowSelf);
            if (!fgDecision.Allowed)
                return fgDecision;

            // Fast Win32 pre-check for classic Edit/RichEdit password fields.
            uint threadId = GetWindowThreadProcessId(foregroundHwnd, out _);
            if (threadId != 0 && IsWin32PasswordFocus(threadId))
            {
                return GateDecision.Deny(
                    "target.password_field",
                    "Typing into a password field is blocked for security.");
            }
        }

        // Bounded UIA focus check on MTA thread so a slow UIA provider never hangs input.
        return checkLiveUiaFocus ? VerifyKeyboardFocusAllowed(ExecutionPermit.CurrentGuardedFocus, allowSelf) : GateDecision.Allow;
    }

    public GateDecision VerifyTargetAtPoint(DesktopPixel pixel) => VerifyTargetAtPoint(pixel, blockSystemChrome: false);

    public GateDecision VerifyTargetAtPoint(DesktopPixel pixel, bool blockSystemChrome) =>
        VerifyTargetAtPoint(pixel, blockSystemChrome, out _);

    internal GateDecision VerifyTargetAtPoint(DesktopPixel pixel, bool blockSystemChrome, out nint verifiedWindow)
    {
        verifiedWindow = 0;
        if (AllowAllForUnitTests)
            return GateDecision.Allow;

        int vx = GetSystemMetrics(SM_XVIRTUALSCREEN);
        int vy = GetSystemMetrics(SM_YVIRTUALSCREEN);
        int vw = GetSystemMetrics(SM_CXVIRTUALSCREEN);
        int vh = GetSystemMetrics(SM_CYVIRTUALSCREEN);

        if (vw <= 0 || vh <= 0 ||
            pixel.X < vx || pixel.X >= vx + vw ||
            pixel.Y < vy || pixel.Y >= vy + vh)
        {
            return GateDecision.Deny(
                "target.out_of_bounds",
                $"Target pixel ({pixel.X}, {pixel.Y}) is outside virtual desktop bounds.");
        }

        if (blockSystemChrome && IsSystemChromeAtPoint(pixel))
            return GateDecision.Deny("target.system_chrome", "Targeting Windows taskbar or system chrome is blocked.");

        nint hwnd = WindowFromPoint(new NativePoint(pixel.X, pixel.Y));
        if (hwnd == 0)
            return GateDecision.Deny("target.unavailable", "No window found at target coordinate.");

        var childDecision = VerifyWindowAllowed(hwnd);
        if (!childDecision.Allowed)
            return childDecision;

        nint root = GetAncestor(hwnd, GA_ROOT);
        if (root != 0 && root != hwnd)
        {
            var rootDecision = VerifyWindowAllowed(root);
            if (!rootDecision.Allowed)
                return rootDecision;
        }

        verifiedWindow = root;
        return GateDecision.Allow;
    }

    public GateDecision VerifyTextInputAllowed(LiveFocusIdentity? target = null)
    {
        if (AllowAllForUnitTests)
            return GateDecision.Allow;

        nint fg = GetForegroundWindow();
        if (fg != 0)
        {
            var fgDecision = VerifyWindowAllowed(fg);
            if (!fgDecision.Allowed)
                return fgDecision;

            // Fast Win32 pre-check for classic Edit/RichEdit password fields.
            uint threadId = GetWindowThreadProcessId(fg, out _);
            if (threadId != 0 && IsWin32PasswordFocus(threadId))
            {
                return GateDecision.Deny(
                    "target.password_field",
                    "Typing into a password field is blocked for security.");
            }
        }

        // Bounded UIA focus check on MTA thread so a slow UIA provider never hangs input.
        return VerifyKeyboardFocusAllowed(target ?? ExecutionPermit.CurrentGuardedFocus);
    }

    private GateDecision VerifyKeyboardFocusAllowed(LiveFocusIdentity? target, bool allowSelf = false)
    {
        // A hosted control can legitimately belong to a different process. Check that exact owner
        // outside the permit; the final post only compares the native identity.
        if (target is { KeyboardControl: { } control } root && control.ProcessId != root.ProcessId)
        {
            var child = VerifyProcessAllowed(control.ProcessId);
            if (!child.Allowed)
                return child;
        }
        return CheckUiaFocusedElementBounded(allowSelf);
    }

    /// <summary>Opt-in QA safety sandbox fence active strictly under <c>--qa-sandbox-mode</c> (PR #69).</summary>
    public QASandboxPolicy? QaSandboxPolicy { get; set; }

    /// <summary>Raised whenever <see cref="QaSandboxPolicy"/> denies an action (process/target, reason).</summary>
    public event Action<string, string>? SandboxBlocked;

    public GateDecision VerifyTextContentAllowed(string text)
    {
        if (QaSandboxPolicy is not { IsEnabled: true } policy)
            return GateDecision.Allow;

        nint fg = GetForegroundWindow();
        string effectiveName = string.Empty;
        if (fg != 0 && GetWindowThreadProcessId(fg, out int pid) != 0 && pid > 0)
        {
            (_, effectiveName) = ExternalAppTracker.ResolveEffectiveApp(fg, pid);
        }

        var check = policy.CheckTextTyping(text, effectiveName);
        if (!check.Allowed)
        {
            string reason = check.Reason ?? "QA sandbox blocked text input.";
            SandboxBlocked?.Invoke(effectiveName, reason);
            return GateDecision.Deny("qa.sandbox_blocked", reason);
        }
        return GateDecision.Allow;
    }

    public bool IsTargetElevatedBlocked(int pid)
    {
        if (SelfElevated || pid <= 0 || pid == Environment.ProcessId)
            return false;

        var state = QueryTokenElevated(pid);
        return state is ElevationState.Elevated or ElevationState.AccessDenied;
    }

    private GateDecision VerifyProcessAllowed(int pid, string? knownProcessName = null, bool allowSelf = false, string? windowTitle = null)
    {
        if (pid <= 0)
            return GateDecision.Deny("target.unavailable", "Target process ID is invalid.");

        if (pid == Environment.ProcessId)
            return allowSelf
                ? GateDecision.Allow
                : GateDecision.Deny("target.self", "Cannot control Skydive's own window.");

        string name = string.IsNullOrEmpty(knownProcessName)
            ? ExternalAppTracker.ResolveProcessName(pid)
            : knownProcessName;

        if (IsProcessForbidden(name))
        {
            return GateDecision.Deny(
                "target.forbidden_process",
                $"Control of sensitive process '{name}' is blocked for security.");
        }

        if (QaSandboxPolicy is { IsEnabled: true } qaPolicy)
        {
            var qaDecision = qaPolicy.CheckTargetProcess(name, windowTitle);
            if (!qaDecision.Allowed)
            {
                string reason = qaDecision.Reason ?? $"QA sandbox blocked target process '{name}'.";
                SandboxBlocked?.Invoke(string.IsNullOrEmpty(name) ? (windowTitle ?? "unknown") : name, reason);
                return GateDecision.Deny("qa.sandbox_blocked", reason);
            }
        }

        if (IsTargetElevatedBlocked(pid))
        {
            string label = string.IsNullOrEmpty(name) ? $"PID {pid}" : name;
            return GateDecision.Deny(
                "target.elevated",
                $"Target process '{label}' is elevated (UIPI). Run Skydive elevated or choose a standard app.");
        }

        return GateDecision.Allow;
    }

    private GateDecision CheckUiaFocusedElementBounded(bool allowSelf = false)
    {
        if (!_uiaGate.Wait(0))
        {
            if (!_uiaGate.Wait(80))
                return GateDecision.Allow;
        }

        var task = Task.Run(() =>
        {
            try
            {
                return InspectUiaFocusedElement(allowSelf);
            }
            finally
            {
                _uiaGate.Release();
            }
        });

        try
        {
            if (task.Wait(UiaFocusTimeoutMs))
                return task.Result;
        }
        catch (AggregateException)
        {
            // Transient UIA provider failures on already-verified non-forbidden apps do not block normal input.
        }

        return GateDecision.Allow;
    }

    private GateDecision InspectUiaFocusedElement(bool allowSelf = false)
    {
        try
        {
            var focused = AutomationElement.FocusedElement;
            if (focused is null)
                return GateDecision.Allow;

            var current = focused.Current;
            if (current.IsPassword)
            {
                return GateDecision.Deny(
                    "target.password_field",
                    "Typing into a password field is blocked for security.");
            }

            int focusedPid = current.ProcessId;
            if (focusedPid > 0)
            {
                var procDecision = VerifyProcessAllowed(focusedPid, allowSelf: allowSelf);
                if (!procDecision.Allowed)
                    return procDecision;
            }

            return GateDecision.Allow;
        }
        catch (Exception ex) when (
            ex is ElementNotAvailableException
                or COMException
                or InvalidOperationException
                or Win32Exception
                or UnauthorizedAccessException)
        {
            return GateDecision.Allow;
        }
    }

    internal static bool IsWin32PasswordFocus(uint threadId)
    {
        var info = new GUITHREADINFO { cbSize = (uint)Marshal.SizeOf<GUITHREADINFO>() };
        return GetGUIThreadInfo(threadId, ref info) && info.hwndFocus != 0 && IsPasswordControl(info.hwndFocus) == true;
    }

    internal static bool IsKeyboardRoute(nint foreground, nint active, nint focus, nint root,
        nint menuOwner, nint movingWindow, uint flags)
    {
        const uint menuOrMove = 0x02 | 0x04 | 0x08 | 0x10; // GUI_INMOVESIZE and the three GUI_*MENUMODE flags
        // A custom control may own focus through its root HWND. A null focus is not that case:
        // Windows can ignore normal keystrokes or route system keys to the active window.
        return foreground != 0 && active == foreground && focus != 0 && root == foreground &&
               menuOwner == 0 && movingWindow == 0 && (flags & menuOrMove) == 0;
    }

    internal static bool TryCaptureKeyboardControl(nint foreground, uint threadId, out KeyboardControlIdentity control)
    {
        control = default;
        var info = new GUITHREADINFO { cbSize = (uint)Marshal.SizeOf<GUITHREADINFO>() };
        if (threadId == 0 || !GetGUIThreadInfo(threadId, ref info) ||
            !IsKeyboardRoute(foreground, info.hwndActive, info.hwndFocus, GetAncestor(info.hwndFocus, GA_ROOT),
                info.hwndMenuOwner, info.hwndMoveSize, info.flags))
            return false;

        uint ownerThread = GetWindowThreadProcessId(info.hwndFocus, out int pid);
        if (ownerThread == 0 || pid <= 0 || pid == Environment.ProcessId ||
            !IsWindowEnabled(foreground) || !IsWindowEnabled(info.hwndFocus) || !IsWindowVisible(info.hwndFocus) ||
            IsPasswordControl(info.hwndFocus) is not false)
            return false;
        control = new(info.hwndFocus, pid, ownerThread);
        return true;
    }

    private static bool? IsPasswordControl(nint hwnd)
    {
        var className = new StringBuilder(64);
        int len = GetClassNameW(hwnd, className, className.Capacity);
        if (len <= 0)
            return null;

        string cls = className.ToString(0, len);
        bool isEditClass =
            cls.Equals("Edit", StringComparison.OrdinalIgnoreCase) ||
            cls.Contains("RichEdit", StringComparison.OrdinalIgnoreCase);

        if (!isEditClass)
            return false;

        int style = GetWindowLongW(hwnd, GWL_STYLE);
        if (style == 0 && Marshal.GetLastWin32Error() != 0)
            return null;
        return (style & ES_PASSWORD) != 0;
    }

    // Only native document controls have a sufficiently precise focus identity for multiline input.
    internal static nint FocusedDocumentEdit(LiveFocusIdentity target)
    {
        uint thread = GetWindowThreadProcessId(target.WindowHandle, out int pid);
        var info = new GUITHREADINFO { cbSize = (uint)Marshal.SizeOf<GUITHREADINFO>() };
        if (thread == 0 || pid != target.ProcessId || !GetGUIThreadInfo(thread, ref info))
            return 0;
        nint edit = info.hwndFocus;
        if (edit == 0 || GetAncestor(edit, GA_ROOT) != target.WindowHandle ||
            GetWindowThreadProcessId(edit, out int owner) == 0 || owner != pid ||
            !IsWindowEnabled(edit) || !IsWindowVisible(edit))
            return 0;

        var name = new StringBuilder(64);
        if (GetClassNameW(edit, name, name.Capacity) <= 0 ||
            !IsWritableDocumentEdit(name.ToString(), GetWindowLongW(edit, GWL_STYLE)))
            return 0;
        return GetForegroundWindow() == target.WindowHandle ? edit : 0;
    }

    internal static bool IsWritableDocumentEdit(string className, int style) =>
        (style & (ES_MULTILINE | ES_PASSWORD | ES_READONLY)) == ES_MULTILINE &&
        className.ToUpperInvariant() is "EDIT" or "RICHEDITD2DPT" or "RICHEDIT50W" or "RICHEDIT20W";

    private static ElevationState QueryTokenElevated(int pid)
    {
        if (pid <= 0)
            return ElevationState.Unavailable;

        using var process = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (process.IsInvalid)
        {
            int err = Marshal.GetLastWin32Error();
            return err == ERROR_ACCESS_DENIED ? ElevationState.AccessDenied : ElevationState.Unavailable;
        }

        if (!OpenProcessToken(process, TOKEN_QUERY, out var token))
        {
            int err = Marshal.GetLastWin32Error();
            return err == ERROR_ACCESS_DENIED ? ElevationState.AccessDenied : ElevationState.Unavailable;
        }

        using (token)
        {
            if (!GetTokenInformation(token, TokenElevation, out int elevated, sizeof(int), out int returned) ||
                returned != sizeof(int))
            {
                return ElevationState.Unavailable;
            }

            return elevated != 0 ? ElevationState.Elevated : ElevationState.Standard;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct NativePoint(int X, int Y);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct GUITHREADINFO
    {
        public uint cbSize;
        public uint flags;
        public nint hwndActive;
        public nint hwndFocus;
        public nint hwndCapture;
        public nint hwndMenuOwner;
        public nint hwndMoveSize;
        public nint hwndCaret;
        public NativeRect rcCaret;
    }

    [DllImport("user32.dll")]
    private static extern bool IsWindow(nint hwnd);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(nint hwnd);

    [DllImport("user32.dll")]
    private static extern bool IsWindowEnabled(nint hwnd);

    [DllImport("user32.dll")]
    internal static extern nint GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern nint WindowFromPoint(NativePoint point);

    [DllImport("user32.dll")]
    private static extern nint GetAncestor(nint hwnd, uint gaFlags);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint hwnd, out int pid);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int nIndex);

    [DllImport("user32.dll")]
    private static extern bool GetGUIThreadInfo(uint idThread, ref GUITHREADINFO lpgui);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int GetClassNameW(nint hwnd, StringBuilder lpClassName, int nMaxCount);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int GetWindowTextW(nint hwnd, StringBuilder lpString, int nMaxCount);

    [DllImport("user32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern int GetWindowLongW(nint hwnd, int nIndex);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeProcessHandle OpenProcess(int dwDesiredAccess, bool bInheritHandle, int dwProcessId);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool OpenProcessToken(
        SafeProcessHandle processHandle,
        int desiredAccess,
        out SafeAccessTokenHandle tokenHandle);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool GetTokenInformation(
        SafeAccessTokenHandle tokenHandle,
        int tokenInformationClass,
        out int tokenInformation,
        int tokenInformationLength,
        out int returnLength);
}
