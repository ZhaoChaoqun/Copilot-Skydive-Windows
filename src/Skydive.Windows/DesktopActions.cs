using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using Skydive.Core;
using WpfClipboard = System.Windows.Clipboard;

namespace Skydive.Windows;

public sealed class DesktopActions
{
    private const uint INPUT_MOUSE = 0;
    private const uint INPUT_KEYBOARD = 1;

    private const uint MOUSEEVENTF_MOVE = 0x0001;
    private const uint MOUSEEVENTF_LEFTDOWN = 0x0002;
    private const uint MOUSEEVENTF_LEFTUP = 0x0004;
    private const uint MOUSEEVENTF_RIGHTDOWN = 0x0008;
    private const uint MOUSEEVENTF_RIGHTUP = 0x0010;
    private const uint MOUSEEVENTF_MIDDLEDOWN = 0x0020;
    private const uint MOUSEEVENTF_MIDDLEUP = 0x0040;
    private const uint MOUSEEVENTF_WHEEL = 0x0800;
    private const uint MOUSEEVENTF_HWHEEL = 0x01000;
    private const uint MOUSEEVENTF_VIRTUALDESK = 0x4000;
    private const uint MOUSEEVENTF_ABSOLUTE = 0x8000;

    private const uint KEYEVENTF_EXTENDEDKEY = 0x0001;
    private const uint KEYEVENTF_KEYUP = 0x0002;
    private const uint KEYEVENTF_UNICODE = 0x0004;
    private const uint WM_CHAR = 0x0102;

    private const int SM_XVIRTUALSCREEN = 76;
    private const int SM_YVIRTUALSCREEN = 77;
    private const int SM_CXVIRTUALSCREEN = 78;
    private const int SM_CYVIRTUALSCREEN = 79;

    private const int GWL_EXSTYLE = -20;
    private const int WS_EX_TOOLWINDOW = 0x00000080;
    private const int WS_EX_APPWINDOW = 0x00040000;
    private const int DWMWA_CLOAKED = 14;
    private const int SW_RESTORE = 9;
    private const uint MAPVK_VK_TO_VSC = 0;

    private const int DragInterpolationSteps = 8;
    private const int MaxTypeTextLength = 4096;
    private const int MaxClipboardReadLength = 32_768;
    private const int MaxClipboardWriteLength = 65_536;

    private static readonly char[] ForbiddenShellChars =
        ['&', '|', ';', '<', '>', '`', '$', '(', ')', '{', '}', '\r', '\n', '\0', '"', '\'', '*', '?', '^', '%', '!'];

    private readonly ActionGate _actionGate;
    private readonly ExternalAppTracker _appTracker;
    private readonly object _heldLock = new();
    private readonly List<KeySpec> _heldKeys = [];
    private string? _heldMouseButton;
    // PR #120 Round-3 P1: Track any key or mouse button whose UP event failed so it is NEVER
    // forgotten (subsequent modifier classification stays accurate, ReleaseAll retries it, and
    // no new DOWN is dispatched until every pending release actually succeeds).
    private readonly List<KeySpec> _pendingReleaseKeys = [];
    private readonly List<INPUT> _pendingReleaseUnicodeInputs = [];
    private string? _pendingReleaseMouseButton;
    internal readonly record struct SyntheticInputProbe(bool IsKeyboard, ushort VirtualKey, bool IsKeyUp, uint MouseFlags, nuint ExtraInfo,
        ushort ScanCode = 0, bool IsUnicode = false);
    internal Func<IReadOnlyList<SyntheticInputProbe>, uint>? SendInputInvokerForTesting { get; set; }
    internal Func<nint, char, bool>? PostCharInvokerForTesting { get; set; }
    internal Func<nint, string?>? WindowClassNameProviderForTesting { get; set; }
    internal Func<LiveFocusIdentity?>? KeyboardFocusForTesting { get; set; }
    internal Func<nint>? DocumentEditForTesting { get; set; }
    internal bool CalculatorForTesting { get; set; }

    private readonly record struct PreparedKeyPair(KeySpec Spec, INPUT[] DownInput, INPUT[] UpInput);

    private readonly record struct KeySpec(string CanonicalName, ushort VirtualKey, bool IsExtended)
    {
        // In the hold protocol, "left" and "right" mean mouse buttons, not arrow keys.
        public string HoldTarget => VirtualKey switch
        {
            0x25 => "arrowleft",
            0x27 => "arrowright",
            _ => CanonicalName
        };
    }
    private sealed record AppAlias(string LaunchTarget, string[] ProcessNames);

    private static readonly Dictionary<string, AppAlias> FriendlyApps = new(StringComparer.OrdinalIgnoreCase)
    {
        ["calculator"] = new("calc.exe", ["CalculatorApp", "calc"]),
        ["calc"] = new("calc.exe", ["CalculatorApp", "calc"]),
        ["计算器"] = new("calc.exe", ["CalculatorApp", "calc"]),

        ["notepad"] = new("notepad.exe", ["Notepad", "notepad"]),
        ["记事本"] = new("notepad.exe", ["Notepad", "notepad"]),

        ["edge"] = new("msedge", ["msedge"]),
        ["microsoft edge"] = new("msedge", ["msedge"]),
        ["msedge"] = new("msedge", ["msedge"]),

        ["chrome"] = new("chrome", ["chrome"]),
        ["google chrome"] = new("chrome", ["chrome"]),

        ["firefox"] = new("firefox", ["firefox"]),
        ["mozilla firefox"] = new("firefox", ["firefox"]),

        ["explorer"] = new("explorer.exe", ["explorer"]),
        ["file explorer"] = new("explorer.exe", ["explorer"]),
        ["文件资源管理器"] = new("explorer.exe", ["explorer"]),
        ["资源管理器"] = new("explorer.exe", ["explorer"]),

        ["paint"] = new("mspaint.exe", ["mspaint"]),
        ["mspaint"] = new("mspaint.exe", ["mspaint"]),
        ["画图"] = new("mspaint.exe", ["mspaint"]),

        ["settings"] = new("ms-settings:", ["SystemSettings"]),
        ["windows settings"] = new("ms-settings:", ["SystemSettings"]),
        ["设置"] = new("ms-settings:", ["SystemSettings"]),

        ["vs code"] = new("code", ["Code"]),
        ["vscode"] = new("code", ["Code"]),
        ["visual studio code"] = new("code", ["Code"]),
        ["code"] = new("code", ["Code"]),

        ["word"] = new("winword", ["WINWORD"]),
        ["microsoft word"] = new("winword", ["WINWORD"]),
        ["excel"] = new("excel", ["EXCEL"]),
        ["microsoft excel"] = new("excel", ["EXCEL"]),
        ["powerpoint"] = new("powerpnt", ["POWERPNT"]),
        ["microsoft powerpoint"] = new("powerpnt", ["POWERPNT"]),
        ["outlook"] = new("outlook", ["OUTLOOK", "olk"]),
        ["microsoft outlook"] = new("outlook", ["OUTLOOK", "olk"]),

        ["teams"] = new("msteams:", ["ms-teams", "Teams"]),
        ["microsoft teams"] = new("msteams:", ["ms-teams", "Teams"]),
        ["ms teams"] = new("msteams:", ["ms-teams", "Teams"]),

        ["camera"] = new("microsoft.windows.camera:", ["WindowsCamera"]),
        ["windows camera"] = new("microsoft.windows.camera:", ["WindowsCamera"]),
        ["相机"] = new("microsoft.windows.camera:", ["WindowsCamera"]),
        ["摄像头"] = new("microsoft.windows.camera:", ["WindowsCamera"]),

        ["weather"] = new("bingweather:", ["Microsoft.Msn.Weather"]),
        ["天气"] = new("bingweather:", ["Microsoft.Msn.Weather"]),

        ["calendar"] = new("outlookcal:", ["HxCalendarAppImm", "olk"]),
        ["日历"] = new("outlookcal:", ["HxCalendarAppImm", "olk"]),

        ["mail"] = new("olk:", ["olk", "OUTLOOK", "HxMail"]),
        ["邮件"] = new("olk:", ["olk", "OUTLOOK", "HxMail"]),

        ["terminal"] = new("wt.exe", ["WindowsTerminal"]),
        ["windows terminal"] = new("wt.exe", ["WindowsTerminal"]),
        ["终端"] = new("wt.exe", ["WindowsTerminal"]),

        ["snipping tool"] = new("ms-screenclip:", ["SnippingTool"]),
        ["截图工具"] = new("ms-screenclip:", ["SnippingTool"]),
        ["截图"] = new("ms-screenclip:", ["SnippingTool"]),

        ["photos"] = new("ms-photos:", ["Photos"]),
        ["照片"] = new("ms-photos:", ["Photos"]),
        ["相册"] = new("ms-photos:", ["Photos"]),

        ["clock"] = new("ms-clock:", ["Time"]),
        ["时钟"] = new("ms-clock:", ["Time"]),
        ["闹钟"] = new("ms-clock:", ["Time"]),

        ["store"] = new("ms-windows-store:", ["WinStore.App"]),
        ["microsoft store"] = new("ms-windows-store:", ["WinStore.App"]),
        ["应用商店"] = new("ms-windows-store:", ["WinStore.App"]),
        ["商店"] = new("ms-windows-store:", ["WinStore.App"]),

        ["task manager"] = new("taskmgr.exe", ["Taskmgr"]),
        ["任务管理器"] = new("taskmgr.exe", ["Taskmgr"])
    };

    private static readonly Dictionary<string, string> SymbolicShortcuts = new(StringComparer.OrdinalIgnoreCase)
    {
        ["show_desktop"] = "win+d",
        ["task_view"] = "win+tab",
        ["desktop_left"] = "ctrl+win+left",
        ["desktop_right"] = "ctrl+win+right",
        ["search"] = "win+s"
    };

    public DesktopActions(ActionGate? actionGate = null, ExternalAppTracker? appTracker = null)
    {
        _actionGate = actionGate ?? new ActionGate();
        _appTracker = appTracker ?? new ExternalAppTracker();
    }

    public IReadOnlyList<string> HeldInputs
    {
        get
        {
            lock (_heldLock)
            {
                if (_heldMouseButton is null &&
                    _pendingReleaseMouseButton is null &&
                    _heldKeys.Count == 0 &&
                    _pendingReleaseKeys.Count == 0 &&
                    _pendingReleaseUnicodeInputs.Count == 0)
                    return Array.Empty<string>();

                var list = new List<string>(_heldKeys.Count + _pendingReleaseKeys.Count + 3);
                if (_heldMouseButton is not null)
                    list.Add(_heldMouseButton);
                if (_pendingReleaseMouseButton is not null &&
                    !string.Equals(_pendingReleaseMouseButton, _heldMouseButton, StringComparison.OrdinalIgnoreCase))
                    list.Add(_pendingReleaseMouseButton);
                foreach (var k in _heldKeys)
                    list.Add(k.HoldTarget);
                foreach (var k in _pendingReleaseKeys)
                {
                    if (!_heldKeys.Any(h => h.VirtualKey == k.VirtualKey))
                        list.Add(k.HoldTarget);
                }
                // Codex R1 P1#2 + P2#7: Expose pending Unicode compensation UPs to HeldInputs so turn-exit &
                // EmergencyStop always drain them, using a privacy-safe constant token (zero UTF-16 code unit leak)!
                if (_pendingReleaseUnicodeInputs.Count > 0)
                    list.Add("unicode");
                return list;
            }
        }
    }

    public uint GetLastInputTick()
    {
        var info = new LASTINPUTINFO { cbSize = (uint)Marshal.SizeOf<LASTINPUTINFO>() };
        return GetLastInputInfo(ref info) ? info.dwTime : 0;
    }

    public CursorSpeedPreset SpeedPreset { get; set; } = CursorSpeedPreset.Balanced;

    public static string ResolveAppLaunchTarget(string appName)
    {
        string trimmed = (appName ?? string.Empty).Trim();
        return FriendlyApps.TryGetValue(trimmed, out var alias) ? alias.LaunchTarget : trimmed;
    }

    /// <summary>Notified immediately before every programmatic OS cursor warp (PR #91).</summary>
    public Action<DesktopPixel>? OnProgrammaticWarp { get; set; }

    /// <summary>Optional real-time physical-takeover abort check consulted immediately before OS mouse injection (PR #91).</summary>
    public Func<bool>? IsInputAborted { get; set; }

    public bool TryGetCurrentCursorPixel(out DesktopPixel pixel)
    {
        if (GetCursorPos(out var pt))
        {
            pixel = new DesktopPixel(pt.X, pt.Y);
            return true;
        }
        pixel = default;
        return false;
    }

    public void SendSyntheticCursorWarp(DesktopPixel target) => SendAbsoluteMouseMove(target, restoring: true);

    public async Task<ToolExecutionResult> MoveMouseAsync(DesktopPixel target, double? speed, CancellationToken ct, bool virtualOnly = false)
    {
        ct.ThrowIfCancellationRequested();

        bool isDragging;
        lock (_heldLock)
        {
            isDragging = _heldMouseButton is not null;
        }

        if (virtualOnly && !isDragging)
        {
            // PR #91 (3/3 Playbook A consensus): pre-click/scroll/hold move updates logical target and
            // AgentCursorWindow cleanly without hijacking the real OS hardware cursor!
            return ToolExecutionResult.Success(
                JsonSerializer.Serialize(new { ok = true, x = target.X, y = target.Y, dragging = false, virtualMove = true }),
                visualChange: false,
                mutatesDesktop: false,
                landedPixel: target);
        }

        if (IsInputAborted?.Invoke() == true)
            return ToolExecutionResult.Failure("input.user_takeover", "Aborted pointer movement due to physical user takeover.");

        if (isDragging)
        {
            var start = GetCurrentCursorPixel();
            for (int step = 1; step <= DragInterpolationSteps; step++)
            {
                ct.ThrowIfCancellationRequested();
                if (IsInputAborted?.Invoke() == true)
                    return ToolExecutionResult.Failure("input.user_takeover", "Aborted drag movement due to physical user takeover.");
                double t = step / (double)DragInterpolationSteps;
                int ix = (int)Math.Round(start.X + (target.X - start.X) * t);
                int iy = (int)Math.Round(start.Y + (target.Y - start.Y) * t);
                SendTrackedAbsoluteMouseMove(ix, iy);
                if (step < DragInterpolationSteps)
                    await Task.Delay(12, ct).ConfigureAwait(false);
            }
        }
        else if (speed is >= 1.0 && double.IsFinite(speed.Value))
        {
            if (speed.Value > 6000.0)
            {
                SendTrackedAbsoluteMouseMove(target.X, target.Y);
            }
            else
            {
                var start = GetCurrentCursorPixel();
                double dist = double.Hypot(target.X - start.X, target.Y - start.Y);
                double durationMs = Math.Clamp(dist / speed.Value * 1000.0, 16.0, 1200.0);
                int steps = Math.Clamp((int)Math.Round(durationMs / 16.0), 2, 24);
                int stepDelayMs = Math.Max(8, (int)Math.Round(durationMs / steps));
                for (int step = 1; step <= steps; step++)
                {
                    ct.ThrowIfCancellationRequested();
                    if (ExecutionPermit.Current?.IsRevoked == true)
                        throw new VoiceSupersededInputException();
                    if (IsInputAborted?.Invoke() == true)
                        return ToolExecutionResult.Failure("input.user_takeover", "Aborted pointer movement due to physical user takeover.");
                    double t = step / (double)steps;
                    int ix = (int)Math.Round(start.X + (target.X - start.X) * t);
                    int iy = (int)Math.Round(start.Y + (target.Y - start.Y) * t);
                    SendTrackedAbsoluteMouseMove(ix, iy);
                    if (step < steps)
                        await Task.Delay(stepDelayMs, ct).ConfigureAwait(false);
                }
            }
        }
        else if (SpeedPreset != CursorSpeedPreset.Fast)
        {
            // Logarithmic CursorSpeedPreset curve aligned with macOS a09e158 (Balanced ~1200px/s, Deliberate ~650px/s)
            var start = GetCurrentCursorPixel();
            double dist = double.Hypot(target.X - start.X, target.Y - start.Y);
            if (dist < 18.0)
            {
                SendTrackedAbsoluteMouseMove(target.X, target.Y);
            }
            else
            {
                double baseRate = SpeedPreset == CursorSpeedPreset.Deliberate ? 650.0 : 1200.0;
                double logScale = Math.Log2(1.0 + dist / 150.0);
                double durationMs = Math.Clamp(logScale * (600.0 / baseRate) * 280.0,
                    SpeedPreset == CursorSpeedPreset.Deliberate ? 80.0 : 40.0,
                    SpeedPreset == CursorSpeedPreset.Deliberate ? 550.0 : 280.0);
                int steps = Math.Clamp((int)Math.Round(durationMs / 24.0), 3, 14);
                int stepDelayMs = Math.Max(10, (int)Math.Round(durationMs / steps));
                for (int step = 1; step <= steps; step++)
                {
                    ct.ThrowIfCancellationRequested();
                    if (ExecutionPermit.Current?.IsRevoked == true)
                        throw new VoiceSupersededInputException();
                    if (IsInputAborted?.Invoke() == true)
                        return ToolExecutionResult.Failure("input.user_takeover", "Aborted pointer movement due to physical user takeover.");
                    double t = step / (double)steps;
                    int ix = (int)Math.Round(start.X + (target.X - start.X) * t);
                    int iy = (int)Math.Round(start.Y + (target.Y - start.Y) * t);
                    SendTrackedAbsoluteMouseMove(ix, iy);
                    if (step < steps)
                        await Task.Delay(stepDelayMs, ct).ConfigureAwait(false);
                }
            }
        }
        else
        {
            SendTrackedAbsoluteMouseMove(target.X, target.Y);
        }

        return ToolExecutionResult.Success(
            JsonSerializer.Serialize(new { ok = true, x = target.X, y = target.Y, dragging = isDragging }),
            visualChange: isDragging,
            mutatesDesktop: isDragging,
            landedPixel: target);
    }

    private void SendTrackedAbsoluteMouseMove(int x, int y) => SendAbsoluteMouseMove(new DesktopPixel(x, y), restoring: false);

    public async Task<ToolExecutionResult> ClickAsync(DesktopPixel at, string button, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        if (!TryDrainPendingReleasesBeforeDown(out var pendingReleaseFailure))
            return pendingReleaseFailure!;

        string normalizedButton = NormalizeMouseButton(button);
        if (string.IsNullOrEmpty(normalizedButton))
            return ToolExecutionResult.Failure("input.invalid_button", $"Unsupported mouse button '{button}'.");

        lock (_heldLock)
        {
            if (_heldMouseButton is not null)
            {
                return ToolExecutionResult.Failure(
                    "input.mouse_already_held",
                    $"Cannot click while mouse button '{_heldMouseButton}' is held. Call release first.");
            }
        }

        var gate = _actionGate.VerifyTargetAtPoint(at);
        if (!gate.Allowed)
            return ToolExecutionResult.Failure(gate.Code, gate.Message);

        bool commitRisk = VoiceCommitRisk.RequiresBarrierForMouseButton(normalizedButton);
        ExecutionPermit.CheckDispatch(commitRisk);

        if (IsInputAborted?.Invoke() == true)
            return ToolExecutionResult.Failure("input.user_takeover", "Aborted click due to physical user takeover.");

        SendTrackedAbsoluteMouseMove(at.X, at.Y);
        await Task.Delay(10, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        if (IsInputAborted?.Invoke() == true)
            return ToolExecutionResult.Failure("input.user_takeover", "Aborted click after cursor warp due to physical user takeover.");

        // PR #91 Round-1/2 P1: Fail-closed live cursor check + target gate + final abort check right before button down!
        if (!TryGetCurrentCursorPixel(out var liveAtClick) ||
            Math.Abs(liveAtClick.X - at.X) > PhysicalMouseTakeoverTracker.ProgrammaticWarpMatchTolerancePx ||
            Math.Abs(liveAtClick.Y - at.Y) > PhysicalMouseTakeoverTracker.ProgrammaticWarpMatchTolerancePx)
        {
            return ToolExecutionResult.Failure("input.cursor_drifted", "Aborted click because cursor position could not be verified on target before dispatch.");
        }
        var postWarpGate = _actionGate.VerifyTargetAtPoint(at, blockSystemChrome: false, out nint clickedWindow);
        if (!postWarpGate.Allowed)
            return ToolExecutionResult.Failure(postWarpGate.Code, postWarpGate.Message);
        if (ExecutionPermit.CurrentApprovedTarget is { } reviewed &&
            (at != reviewed.Point || !await WindowsActionReviewHost.VerifyButtonAsync(reviewed, ct).ConfigureAwait(false)))
            return ToolExecutionResult.Failure("review.target_changed", "The approved button changed before dispatch.");
        ct.ThrowIfCancellationRequested();
        if (IsInputAborted?.Invoke() == true)
            return ToolExecutionResult.Failure("input.user_takeover", "Aborted click right before dispatch due to physical user takeover or environment change.");

        var (downFlag, upFlag) = GetMouseButtonFlags(normalizedButton);
        SendMouseButtons(downFlag, upFlag, gateWithPermit: true, commitRisk: commitRisk);

        _appTracker.RememberCurrentForeground();
        return ToolExecutionResult.Success(
            JsonSerializer.Serialize(new { ok = true, button = normalizedButton, x = at.X, y = at.Y }),
            visualChange: true,
            mutatesDesktop: true,
            landedPixel: at) with { KeyboardTarget = VerifiedKeyboardTarget(clickedWindow) };
    }

    public async Task<ToolExecutionResult> HoldAsync(string target, DesktopPixel? at, CancellationToken ct,
        nint expectedForegroundHwnd = 0)
    {
        ct.ThrowIfCancellationRequested();

        if (!TryDrainPendingReleasesBeforeDown(out var pendingReleaseFailure))
            return pendingReleaseFailure!;

        if (string.IsNullOrWhiteSpace(target))
            return ToolExecutionResult.Failure("input.invalid_target", "Hold target cannot be empty.");

        string normalizedButton = NormalizeMouseButton(target);
        if (!string.IsNullOrEmpty(normalizedButton))
        {
            if (IsInputAborted?.Invoke() == true)
                return ToolExecutionResult.Failure("input.user_takeover", "Aborted hold due to physical user takeover.");

            var pixel = at ?? GetCurrentCursorPixel();
            var gate = _actionGate.VerifyTargetAtPoint(pixel);
            if (!gate.Allowed)
                return ToolExecutionResult.Failure(gate.Code, gate.Message);

            lock (_heldLock)
            {
                if (_heldMouseButton is not null)
                {
                    return ToolExecutionResult.Failure(
                        "input.mouse_already_held",
                        $"Mouse button '{_heldMouseButton}' is already held. Cannot hold '{normalizedButton}' simultaneously.");
                }
            }

            bool mouseCommitRisk = VoiceCommitRisk.RequiresBarrierForMouseButton(normalizedButton);
            ExecutionPermit.CheckDispatch(mouseCommitRisk);

            if (at.HasValue)
            {
                SendTrackedAbsoluteMouseMove(pixel.X, pixel.Y);
                await Task.Delay(10, ct).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                if (IsInputAborted?.Invoke() == true)
                    return ToolExecutionResult.Failure("input.user_takeover", "Aborted hold after cursor warp due to physical user takeover.");
                if (!TryGetCurrentCursorPixel(out var liveAtHold) ||
                    Math.Abs(liveAtHold.X - pixel.X) > PhysicalMouseTakeoverTracker.ProgrammaticWarpMatchTolerancePx ||
                    Math.Abs(liveAtHold.Y - pixel.Y) > PhysicalMouseTakeoverTracker.ProgrammaticWarpMatchTolerancePx)
                {
                    return ToolExecutionResult.Failure("input.cursor_drifted", "Aborted hold because cursor position could not be verified on target before dispatch.");
                }
                var postHoldGate = _actionGate.VerifyTargetAtPoint(pixel);
                if (!postHoldGate.Allowed)
                    return ToolExecutionResult.Failure(postHoldGate.Code, postHoldGate.Message);
                ct.ThrowIfCancellationRequested();
                if (IsInputAborted?.Invoke() == true)
                    return ToolExecutionResult.Failure("input.user_takeover", "Aborted hold right before dispatch due to physical user takeover or environment change.");
            }

            var (downFlag, _) = GetMouseButtonFlags(normalizedButton);
            // PR #120: Strict lock order `_heldLock -> ExecutionPermit._lock` so ReleaseAllHeldInputsAsync
            // on interruption always observes every posted DOWN event atomically!
            lock (_heldLock)
            {
                if (_heldMouseButton is not null)
                {
                    return ToolExecutionResult.Failure(
                        "input.mouse_already_held",
                        $"Mouse button '{_heldMouseButton}' is already held. Cannot hold '{normalizedButton}' simultaneously.");
                }
                SendMouseFlag(downFlag, gateWithPermit: true, commitRisk: mouseCommitRisk);
                _heldMouseButton = normalizedButton;
            }

            if (ExecutionPermit.Current?.IsRevoked == true)
            {
                _ = await ReleaseAllHeldInputsAsync().ConfigureAwait(false);
                throw new VoiceSupersededInputException();
            }

            return ToolExecutionResult.Success(
                JsonSerializer.Serialize(new { ok = true, held = normalizedButton, x = pixel.X, y = pixel.Y }),
                visualChange: true,
                mutatesDesktop: true,
                landedPixel: pixel);
        }

        if (!TryMapKey(target, out var keySpec))
            return ToolExecutionResult.Failure("input.unknown_key", $"Unknown hold target '{target}'.");

        var textGate = _actionGate.VerifyTextInputAllowed();
        if (!textGate.Allowed)
            return ToolExecutionResult.Failure(textGate.Code, textGate.Message);
        if (expectedForegroundHwnd != 0 && !IsExpectedForegroundTargetActive(expectedForegroundHwnd))
            return ToolExecutionResult.Failure("launcher.focus_lost", "Target window lost foreground focus before key hold.");

        lock (_heldLock)
        {
            if (_heldKeys.Any(k => k.VirtualKey == keySpec.VirtualKey))
            {
                return ToolExecutionResult.Failure(
                    "input.already_held",
                    $"Key '{keySpec.HoldTarget}' is already held.");
            }

            VoiceCommitRisk.ModifierFlags heldMods = ExtractHeldModifierFlagsLocked();
            bool keyCommitRisk = VoiceCommitRisk.RequiresBarrierForVirtualKey(keySpec.VirtualKey, heldMods);
            SendKeyEvent(keySpec.VirtualKey, keyUp: false, keySpec.IsExtended, gateWithPermit: true, commitRisk: keyCommitRisk);
            _heldKeys.Add(keySpec);
        }

        if (ExecutionPermit.Current?.IsRevoked == true)
        {
            _ = await ReleaseAllHeldInputsAsync().ConfigureAwait(false);
            throw new VoiceSupersededInputException();
        }

        return ToolExecutionResult.Success(
            JsonSerializer.Serialize(new { ok = true, held = keySpec.HoldTarget }),
            visualChange: false,
            mutatesDesktop: true);
    }

    public async Task<ToolExecutionResult> ReleaseAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var (counter, scope) = CommandDispatchCounter.EnterOrReuseScope();
        using (scope)
        {
            (int released, int failed) = ReleaseAllHeldInputsCore(suppressCounter: false);
            if (failed > 0)
            {
                if (counter.PostedEvents > 0)
                {
                    throw new PartiallyDispatchedOutcomeUnknownException(
                        $"release partially released {released} input(s) with {failed} failed key-up/mouse-up(s).",
                        counter.PostedEvents,
                        counter.DeliveredUtf16Units);
                }
                return ToolExecutionResult.Failure(
                    "input.release_failed",
                    $"Failed to release {failed} held input(s).");
            }
            return StampCounts(
                ToolExecutionResult.Success(
                    JsonSerializer.Serialize(new { ok = true, releasedCount = released }),
                    visualChange: released > 0,
                    mutatesDesktop: released > 0),
                counter);
        }
    }

    public Task<int> ReleaseAllHeldInputsAsync()
    {
        (int released, _) = ReleaseAllHeldInputsCore(suppressCounter: true);
        return Task.FromResult(released);
    }

    private (int Released, int Failed) ReleaseAllHeldInputsCore(bool suppressCounter)
    {
        using IDisposable? suppress = suppressCounter ? CommandDispatchCounter.SuppressScope() : null;
        string? mouseButton;
        string? pendingMouseButton;
        List<KeySpec> keys;
        List<INPUT> pendingUnicode;
        lock (_heldLock)
        {
            mouseButton = _heldMouseButton;
            _heldMouseButton = null;
            pendingMouseButton = _pendingReleaseMouseButton;
            _pendingReleaseMouseButton = null;

            keys = new List<KeySpec>(_heldKeys.Count + _pendingReleaseKeys.Count);
            foreach (var k in _heldKeys)
                keys.Add(k);
            foreach (var pk in _pendingReleaseKeys)
            {
                if (!keys.Any(existing => existing.VirtualKey == pk.VirtualKey))
                    keys.Add(pk);
            }
            _heldKeys.Clear();
            _pendingReleaseKeys.Clear();

            pendingUnicode = _pendingReleaseUnicodeInputs.Count > 0
                ? [.. _pendingReleaseUnicodeInputs]
                : [];
            _pendingReleaseUnicodeInputs.Clear();
        }

        int released = 0;
        int failed = 0;

        void ReleaseKeys(bool modifiers)
        {
            for (int i = keys.Count - 1; i >= 0; i--)
            {
                if ((VoiceCommitRisk.ModifierFlagFromVirtualKey(keys[i].VirtualKey) != 0) != modifiers)
                    continue;
                try
                {
                    SendKeyEvent(keys[i].VirtualKey, keyUp: true, keys[i].IsExtended);
                    released++;
                }
                catch
                {
                    failed++;
                    // Keep failed UPs in the existing fail-closed retry queue.
                    RecordPendingReleaseKey(keys[i]);
                }
            }
        }

        for (int i = pendingUnicode.Count - 1; i >= 0; i--)
        {
            try
            {
                SendInputs([pendingUnicode[i]], gateWithPermit: false);
                released++;
            }
            catch
            {
                failed++;
                RecordPendingReleaseUnicodeInput(pendingUnicode[i]);
            }
        }

        ReleaseKeys(modifiers: false);
        string? buttonToRelease = mouseButton ?? pendingMouseButton;
        if (buttonToRelease is not null)
        {
            try
            {
                var (_, upFlag) = GetMouseButtonFlags(buttonToRelease);
                SendMouseFlag(upFlag);
                released++;
            }
            catch
            {
                failed++;
                // PR #120 Round-3 P1: Retain unreleased mouse button so future actions retry release before any DOWN!
                RecordPendingReleaseMouseButton(buttonToRelease);
            }
        }
        if (pendingMouseButton is not null &&
            mouseButton is not null &&
            !string.Equals(pendingMouseButton, mouseButton, StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                var (_, upFlag) = GetMouseButtonFlags(pendingMouseButton);
                SendMouseFlag(upFlag);
                released++;
            }
            catch
            {
                failed++;
                RecordPendingReleaseMouseButton(pendingMouseButton);
            }
        }

        ReleaseKeys(modifiers: true);

        return (released, failed);
    }

    private void RecordPendingReleaseKey(KeySpec entry)
    {
        lock (_heldLock)
        {
            if (!_pendingReleaseKeys.Any(k => k.VirtualKey == entry.VirtualKey))
                _pendingReleaseKeys.Add(entry);
        }
    }

    private void RecordPendingReleaseUnicodeInput(INPUT input)
    {
        lock (_heldLock)
        {
            ushort scan = input.Union.Keyboard.ScanCode;
            uint flags = input.Union.Keyboard.Flags;
            if (!_pendingReleaseUnicodeInputs.Any(u => u.Union.Keyboard.ScanCode == scan && u.Union.Keyboard.Flags == flags))
                _pendingReleaseUnicodeInputs.Add(input);
        }
    }

    private void RecordPendingReleaseMouseButton(string button)
    {
        if (string.IsNullOrWhiteSpace(button))
            return;
        lock (_heldLock)
            _pendingReleaseMouseButton = button;
    }

    private bool TryDrainPendingReleasesBeforeDown(out ToolExecutionResult? failure)
    {
        using var suppress = CommandDispatchCounter.SuppressScope();
        string? pendingMouse;
        List<KeySpec>? pendingKeys = null;
        List<INPUT>? pendingUnicode = null;
        lock (_heldLock)
        {
            if (_pendingReleaseMouseButton is null && _pendingReleaseKeys.Count == 0 && _pendingReleaseUnicodeInputs.Count == 0)
            {
                failure = null;
                return true;
            }
            pendingMouse = _pendingReleaseMouseButton;
            _pendingReleaseMouseButton = null;
            if (_pendingReleaseKeys.Count > 0)
            {
                pendingKeys = [.. _pendingReleaseKeys];
                _pendingReleaseKeys.Clear();
            }
            if (_pendingReleaseUnicodeInputs.Count > 0)
            {
                pendingUnicode = [.. _pendingReleaseUnicodeInputs];
                _pendingReleaseUnicodeInputs.Clear();
            }
        }

        var stillFailed = new List<string>();
        if (pendingMouse is not null)
        {
            try
            {
                var (_, upFlag) = GetMouseButtonFlags(pendingMouse);
                SendMouseFlag(upFlag);
            }
            catch
            {
                RecordPendingReleaseMouseButton(pendingMouse);
                stillFailed.Add(pendingMouse);
            }
        }

        if (pendingUnicode is not null)
        {
            int failedUnicodeCount = 0;
            for (int i = pendingUnicode.Count - 1; i >= 0; i--)
            {
                try
                {
                    SendInputs([pendingUnicode[i]], gateWithPermit: false);
                }
                catch
                {
                    RecordPendingReleaseUnicodeInput(pendingUnicode[i]);
                    failedUnicodeCount++;
                }
            }
            if (failedUnicodeCount > 0)
                stillFailed.Add(failedUnicodeCount == 1 ? "unicode" : $"unicode({failedUnicodeCount})");
        }

        if (pendingKeys is not null)
        {
            for (int i = pendingKeys.Count - 1; i >= 0; i--)
            {
                try
                {
                    SendKeyEvent(pendingKeys[i].VirtualKey, keyUp: true, pendingKeys[i].IsExtended);
                }
                catch
                {
                    RecordPendingReleaseKey(pendingKeys[i]);
                    stillFailed.Add(pendingKeys[i].HoldTarget);
                }
            }
        }

        if (stillFailed.Count > 0)
        {
            failure = ToolExecutionResult.Failure(
                "input.pending_release_failed",
                $"Refused new input because prior unreleased input(s) still failed to release: {string.Join(", ", stillFailed)}.");
            return false;
        }

        failure = null;
        return true;
    }

    public Task<ToolExecutionResult> TypeTextAsync(string literal, CancellationToken ct, nint expectedForegroundHwnd = 0) =>
        TypeTextAsync(new TextAction(literal), ct, expectedForegroundHwnd);

    internal async Task<ToolExecutionResult> TypeTextAsync(TextAction text, CancellationToken ct, nint expectedForegroundHwnd = 0)
    {
        var (counter, scope) = CommandDispatchCounter.EnterOrReuseScope();
        using (scope)
        {
            try
            {
                ToolExecutionResult result = await TypeTextCoreAsync(text, ct, expectedForegroundHwnd).ConfigureAwait(false);
                return StampCounts(result, counter);
            }
            catch (PartiallyDispatchedOutcomeUnknownException ex)
                when ((ex.PostedEvents < counter.PostedEvents || ex.DeliveredUtf16Units < counter.DeliveredUtf16Units) &&
                      counter.HasDispatchedOutput)
            {
                throw new PartiallyDispatchedOutcomeUnknownException(
                    ex.Message,
                    Math.Max(ex.PostedEvents, counter.PostedEvents),
                    Math.Max(ex.DeliveredUtf16Units, counter.DeliveredUtf16Units));
            }
        }
    }

    private async Task<ToolExecutionResult> TypeTextCoreAsync(TextAction text, CancellationToken ct, nint expectedForegroundHwnd = 0)
    {
        ct.ThrowIfCancellationRequested();

        if (!TryDrainPendingReleasesBeforeDown(out var pendingReleaseFailure))
            return pendingReleaseFailure!;

        string literal = text.Literal;
        if (string.IsNullOrEmpty(literal))
            return ToolExecutionResult.Failure("input.invalid_text", "Text literal cannot be empty.");

        if (literal.Length > MaxTypeTextLength)
        {
            return ToolExecutionResult.Failure(
                "input.invalid_text",
                $"Text exceeds maximum length of {MaxTypeTextLength} UTF-16 code units.");
        }

        bool document = false;
        for (int i = 0; i < literal.Length; i++)
        {
            char c = literal[i];
            if (text.IsStructured && c is '\n' or '\t')
            {
                document = true;
                continue;
            }
            if (char.IsControl(c) || c is '\u2028' or '\u2029')
            {
                return ToolExecutionResult.Failure(
                    "input.invalid_text",
                    "Text cannot contain control characters or line separators. Use press return/tab instead.");
            }

            if (char.IsSurrogate(c))
            {
                if (!char.IsSurrogatePair(literal, i))
                    return ToolExecutionResult.Failure("input.invalid_text", "Text contains an unpaired UTF-16 surrogate.");
                i++;
            }
        }

        // Bind before the asynchronous UIA policy probe. Direct callers without an
        // ambient command permit must also keep the same target for every chunk.
        var textTarget = ExecutionPermit.CurrentGuardedFocus ?? ReadKeyboardFocus();
        if (textTarget is not { IsValid: true } target)
            return ToolExecutionResult.Failure("input.keyboard_target_changed", "No verified foreground text target.");

        nint documentEdit = 0;
        if (document)
        {
            // Multiline is never an alternative way to submit in search, terminals, browsers or chat.
            if (ExecutionPermit.CurrentApprovedRevision is null || ExecutionPermit.CurrentGuardedFocus is null ||
                expectedForegroundHwnd != 0 || HeldInputs.Count != 0 ||
                (SendInputInvokerForTesting is null &&
                 !ExternalAppTracker.ResolveProcessName(target.ProcessId).Equals("Notepad", StringComparison.OrdinalIgnoreCase)) ||
                (documentEdit = ReadDocumentEdit(target)) == 0 ||
                (target.KeyboardControl is { } control && control.Handle != documentEdit))
            {
                return ToolExecutionResult.Failure("input.document_target_required",
                    "Multiline text requires a verified writable document editor. Nothing was typed. Do not retry with Return, Tab or paste.");
            }
        }

        var gate = _actionGate.VerifyTextInputAllowed(target);
        if (!gate.Allowed)
            return ToolExecutionResult.Failure(gate.Code, gate.Message);

        if (expectedForegroundHwnd != 0 && !IsExpectedForegroundTargetActive(expectedForegroundHwnd))
            return ToolExecutionResult.Failure("launcher.focus_lost", "Target window lost foreground focus before text dispatch.");

        // Windows 11 UWP Calculator (CalculatorApp) listens to virtual keydowns rather than KEYEVENTF_UNICODE.
        // Dispatch calculator expressions via numpad/digit VKs (immune to Chinese IME) when Calculator is foreground.
        if (!text.IsStructured && IsCalculatorForeground() && TryTypeCalculatorKeys(literal, out var calcVks))
        {
            bool calcContainsReturn = calcVks.Contains(VoiceCommitRisk.VkReturn);
            ExecutionPermit.CheckDispatch(calcContainsReturn);
            ulong? permitRev = ExecutionPermit.CurrentApprovedRevision ?? ExecutionPermit.Current?.Revision;
            int sentCalcKeys = 0;
            foreach (ushort vk in calcVks)
            {
                try
                {
                    ct.ThrowIfCancellationRequested();
                    bool vkCommit = vk == VoiceCommitRisk.VkReturn;
                    SendKeyTap(vk, isExtended: false, gateWithPermit: true, commitRisk: vkCommit,
                        expectedRevision: vkCommit ? permitRev : null, keyboardTarget: textTarget);
                    sentCalcKeys++;
                    if (sentCalcKeys < calcVks.Count)
                        await Task.Delay(15, ct).ConfigureAwait(false);
                }
                catch (PartiallyDispatchedOutcomeUnknownException)
                {
                    throw;
                }
                catch (Exception) when (sentCalcKeys > 0)
                {
                    throw new PartiallyDispatchedOutcomeUnknownException(
                        $"calculator text interrupted after {sentCalcKeys}/{calcVks.Count} key(s)");
                }
            }
            return ToolExecutionResult.Success(
                JsonSerializer.Serialize(new { ok = true, length = literal.Length, mode = "calculator_vk" }),
                visualChange: true,
                mutatesDesktop: true);
        }

        // Windows 11 Chinese TSF IME swallows the KEYUP of VK_PACKET (KEYEVENTF_UNICODE) after full-width
        // CJK punctuation (，。？ etc.), corrupting Qt5/Qt6 (WeChat/Weixin, Telegram) IME state so the next
        // character is replaced by that punctuation (Issue #5). Post WM_CHAR directly to the verified focused
        // Qt HWND inside ExecutionPermit.PostInput (non-blocking, zero clipboard).
        if (!document && !text.IsStructured && target.KeyboardControl is { Handle: not 0 } qtControl &&
            IsQtWindowClass(ResolveWindowClassName(qtControl.Handle)))
        {
            ExecutionPermit.CheckDispatch(commit: false);
            const int maxQtUnitsPerChunk = 16;
            var qtChunk = new List<char>(maxQtUnitsPerChunk);
            int qtPos = 0;
            int qtSent = 0;
            while (qtPos < literal.Length)
            {
                qtChunk.Clear();
                while (qtPos < literal.Length && qtChunk.Count < maxQtUnitsPerChunk)
                {
                    if (char.IsSurrogatePair(literal, qtPos))
                    {
                        if (qtChunk.Count + 2 > maxQtUnitsPerChunk && qtChunk.Count > 0)
                            break;
                        qtChunk.Add(literal[qtPos]);
                        qtChunk.Add(literal[qtPos + 1]);
                        qtPos += 2;
                    }
                    else
                    {
                        qtChunk.Add(literal[qtPos]);
                        qtPos++;
                    }
                }

                try
                {
                    ct.ThrowIfCancellationRequested();
                    PostQtChars(qtControl.Handle, qtChunk, textTarget);
                    qtSent += qtChunk.Count;
                    if (qtPos < literal.Length)
                        await Task.Delay(5, ct).ConfigureAwait(false);
                }
                catch (PartiallyDispatchedOutcomeUnknownException)
                {
                    throw;
                }
                catch (Exception) when (qtSent > 0)
                {
                    throw new PartiallyDispatchedOutcomeUnknownException(
                        $"qt text interrupted after {qtSent}/{literal.Length} char(s)");
                }
            }

            return ToolExecutionResult.Success(
                JsonSerializer.Serialize(new { ok = true, length = literal.Length, mode = "qt_wm_char" }),
                visualChange: true,
                mutatesDesktop: true);
        }

        // Send UTF-16 code units via SendInput(KEYEVENTF_UNICODE) with zero clipboard usage.
        ExecutionPermit.CheckDispatch(commit: document);
        ulong? documentRevision = document ? ExecutionPermit.CurrentApprovedRevision : null;
        const int maxUnitsPerChunk = 32;
        var batch = new List<INPUT>(maxUnitsPerChunk * 2);
        int iPos = 0;
        int sentChars = 0;
        while (iPos < literal.Length)
        {
            batch.Clear();
            int chunkStart = iPos;

            while (iPos < literal.Length && batch.Count < maxUnitsPerChunk * 2)
            {
                if (char.IsSurrogatePair(literal, iPos))
                {
                    // Keep both halves of a surrogate pair together in the same SendInput call.
                    if (batch.Count + 4 > maxUnitsPerChunk * 2 && batch.Count > 0)
                        break;

                    AddUnicodeChar(batch, literal[iPos]);
                    AddUnicodeChar(batch, literal[iPos + 1]);
                    iPos += 2;
                }
                else
                {
                    // Edit/RichEdit take a CR character for a line break, not a Return key event.
                    AddUnicodeChar(batch, literal[iPos] == '\n' ? '\r' : literal[iPos]);
                    iPos++;
                }
            }

            try
            {
                ct.ThrowIfCancellationRequested();
                SendInputs(batch.ToArray(), gateWithPermit: true, commitRisk: document,
                    expectedRevision: documentRevision, keyboardTarget: textTarget, documentEdit: documentEdit);
                sentChars += (iPos - chunkStart);
                if (iPos < literal.Length)
                    await Task.Delay(5, ct).ConfigureAwait(false);
            }
            catch (PartiallyDispatchedOutcomeUnknownException)
            {
                throw;
            }
            catch (Exception) when (sentChars > 0)
            {
                throw new PartiallyDispatchedOutcomeUnknownException(
                    $"text interrupted after {sentChars}/{literal.Length} char(s)");
            }
        }

        return ToolExecutionResult.Success(
            JsonSerializer.Serialize(new { ok = true, length = literal.Length }),
            visualChange: true,
            mutatesDesktop: true);
    }

    private LiveFocusIdentity? VerifiedKeyboardTarget(nint expectedWindow) =>
        expectedWindow != 0 && ReadKeyboardFocus() is { IsValid: true } focus && focus.WindowHandle == expectedWindow
            ? focus : null;

    internal LiveFocusIdentity? ReadKeyboardFocus()
    {
        if ((SendInputInvokerForTesting is not null || PostCharInvokerForTesting is not null) &&
            KeyboardFocusForTesting is { } probe)
            return probe();

        nint hwnd = GetForegroundWindow();
        if (hwnd == 0 || !ActionGate.HasInteractiveDesktop())
            return null;
        uint threadId = GetWindowThreadProcessId(hwnd, out int pid);
        if (threadId == 0 || pid <= 0 || pid == Environment.ProcessId ||
            !ActionGate.TryCaptureKeyboardControl(hwnd, threadId, out var control))
            return null;
        nint monitor = ScreenCaptureService.GetActiveMonitorHandle(foregroundHwnd: hwnd);
        return monitor != 0 && GetForegroundWindow() == hwnd
            ? new LiveFocusIdentity(pid, hwnd, monitor) { KeyboardControl = control }
            : null;
    }

    internal static bool IsQtWindowClass(string? className) =>
        !string.IsNullOrWhiteSpace(className) &&
        (className.StartsWith("Qt5", StringComparison.OrdinalIgnoreCase) ||
         className.StartsWith("Qt6", StringComparison.OrdinalIgnoreCase)) &&
        className.Contains("QWindow", StringComparison.OrdinalIgnoreCase);

    private string? ResolveWindowClassName(nint hwnd)
    {
        if (WindowClassNameProviderForTesting is { } provider)
            return provider(hwnd);
        if (hwnd == 0)
            return null;
        var sb = new System.Text.StringBuilder(128);
        int len = GetClassNameW(hwnd, sb, sb.Capacity);
        return len > 0 ? sb.ToString(0, len) : null;
    }

    private void PostQtChars(nint targetHwnd, List<char> chunk, LiveFocusIdentity? keyboardTarget)
    {
        if (chunk.Count == 0)
            return;

        int err = 0;
        uint Post()
        {
            if (IsInputAborted?.Invoke() == true)
                throw new VoiceSupersededInputException("Physical takeover interrupted input dispatch.");
            if ((keyboardTarget ?? ExecutionPermit.CurrentGuardedFocus) is { } focus &&
                (ReadKeyboardFocus() is not { IsValid: true } live || !focus.MatchesKeyboard(live)))
                throw new VoiceSupersededInputException("The foreground input target changed.");
            if (ExecutionPermit.CurrentApprovedTarget is not null &&
                !ExecutionPermit.HasPostedInput && ReviewControls.HasHeldShortcut())
                throw new VoiceSupersededInputException("A physical modifier or review shortcut is still pressed.");

            uint posted = 0;
            for (int i = 0; i < chunk.Count; i++)
            {
                bool ok = PostCharInvokerForTesting is { } hook
                    ? hook(targetHwnd, chunk[i])
                    : PostMessageW(targetHwnd, WM_CHAR, chunk[i], 1);
                if (!ok)
                {
                    if (PostCharInvokerForTesting is null)
                        err = Marshal.GetLastWin32Error();
                    break;
                }
                posted++;
                CommandDispatchCounter.Current?.AddPostedEvents(1);
                CommandDispatchCounter.Current?.AddDeliveredUtf16Units(1);
            }
            return posted;
        }

        uint sent = ExecutionPermit.PostInput(ExecutionPermit.CurrentApprovedTarget is not null, Post);
        if (sent != (uint)chunk.Count)
        {
            if (sent > 0 || ExecutionPermit.HasPostedInput)
                throw CreatePartiallyDispatchedException(
                    $"PostMessageW(WM_CHAR) partially posted {sent}/{chunk.Count} char(s) (win32_err={err}).");
            if (err != 0)
                throw new Win32Exception(err);
            throw new InvalidOperationException($"PostMessageW(WM_CHAR) posted 0/{chunk.Count} char(s) (blocked by UIPI or closed target).");
        }
    }

    private nint ReadDocumentEdit(LiveFocusIdentity target) =>
        SendInputInvokerForTesting is not null ? DocumentEditForTesting?.Invoke() ?? 0 :
        ReviewControls.HasHeldShortcut() ? 0 : ActionGate.FocusedDocumentEdit(target);

    private bool IsCalculatorForeground()
    {
        if (SendInputInvokerForTesting is not null || PostCharInvokerForTesting is not null)
            return CalculatorForTesting;
        var fg = _appTracker.GetCurrentForegroundInfo();
        return string.Equals(fg.App, "CalculatorApp", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(fg.App, "Calculator", StringComparison.OrdinalIgnoreCase);
    }

    internal static bool TryTypeCalculatorKeys(string literal, out List<ushort> virtualKeys)
    {
        virtualKeys = new List<ushort>(literal.Length);
        foreach (char c in literal)
        {
            if (c == ' ') continue;
            ushort? vk = c switch
            {
                >= '0' and <= '9' => (ushort)(0x30 + (c - '0')), // Top-row '0'..'9' VKs (works even when NumLock is OFF on laptops/Surface)
                '*' or '×' or 'x' or 'X' => 0x6A,                // VK_MULTIPLY
                '+' => 0x6B,                                      // VK_ADD
                '-' or '−' => 0x6D,                               // VK_SUBTRACT
                '.' => 0x6E,                                      // VK_DECIMAL
                '/' or '÷' => 0x6F,                               // VK_DIVIDE
                '=' => 0x0D,                                      // VK_RETURN
                'c' or 'C' => 0x1B,                               // VK_ESCAPE (clear)
                _ => null
            };
            if (!vk.HasValue) return false;
            virtualKeys.Add(vk.Value);
        }
        return virtualKeys.Count > 0;
    }

    public async Task<ToolExecutionResult> PressKeyAsync(string key, int repeat, CancellationToken ct, nint expectedForegroundHwnd = 0)
    {
        ct.ThrowIfCancellationRequested();

        if (!TryDrainPendingReleasesBeforeDown(out var pendingReleaseFailure))
            return pendingReleaseFailure!;

        if (string.IsNullOrWhiteSpace(key))
            return ToolExecutionResult.Failure("input.unknown_key", "Key name cannot be empty.");

        if (repeat < 1 || repeat > 50)
            return ToolExecutionResult.Failure("input.invalid_repeat", "Key repeat count must be between 1 and 50.");

        string trimmed = key.Trim();
        if (SymbolicShortcuts.ContainsKey(trimmed))
        {
            ToolExecutionResult? last = null;
            for (int r = 0; r < repeat; r++)
            {
                last = await HotkeyAsync(trimmed, ct, expectedForegroundHwnd).ConfigureAwait(false);
                if (!last.Ok) return last;
                if (r + 1 < repeat)
                    await Task.Delay(25, ct).ConfigureAwait(false);
            }
            return last!;
        }

        if (!TryMapKey(trimmed, out var keySpec))
            return ToolExecutionResult.Failure("input.unknown_key", $"Unknown key '{key}'.");

        lock (_heldLock)
        {
            if (_heldKeys.Any(k => k.VirtualKey == keySpec.VirtualKey))
            {
                return ToolExecutionResult.Failure(
                    "input.key_currently_held",
                    $"Cannot tap key '{keySpec.CanonicalName}' while it is currently held.");
            }
        }

        var gate = _actionGate.VerifyTextInputAllowed();
        if (!gate.Allowed)
            return ToolExecutionResult.Failure(gate.Code, gate.Message);

        if (expectedForegroundHwnd != 0 && !IsExpectedForegroundTargetActive(expectedForegroundHwnd))
            return ToolExecutionResult.Failure("launcher.focus_lost", "Target window lost foreground focus before key dispatch.");

        VoiceCommitRisk.ModifierFlags heldMods;
        lock (_heldLock)
            heldMods = ExtractHeldModifierFlagsLocked();
        bool pressCommitRisk = VoiceCommitRisk.RequiresBarrierForVirtualKey(keySpec.VirtualKey, heldMods);
        ExecutionPermit.CheckDispatch(pressCommitRisk);
        ulong? pressPermitRev = ExecutionPermit.CurrentApprovedRevision ?? ExecutionPermit.Current?.Revision;

        // PR #36: Deduplicated ~25ms/key pacing (10ms hold + 15ms settle) for rapid unmodified regular keys
        // without double-sleeping in AgentSession, while preserving full ~42ms pacing (18ms + 24ms) for
        // UI-boundary keys (return/enter, tab, escape) and modified chords.
        var heldInputs = HeldInputs;
        PressPacingProfile pacing = PressPacingProfile.Resolve(keySpec.CanonicalName, heldInputs);
        var keyTarget = ExecutionPermit.CurrentGuardedFocus;
        bool canNavigate = repeat > 1 && keyTarget?.KeyboardControl is not null &&
            expectedForegroundHwnd == 0 && ExecutionPermit.CurrentApprovedTarget is null &&
            SessionCaptureCoordinator.IsFieldNavigationKey(keySpec.CanonicalName, heldInputs);
        // PR #189: Pre-allocate paired (down, up) INPUT buffers atomically BEFORE posting any keyDown
        // so scan-code lookup or event construction can never fail after keyDown has entered the OS queue!
        PreparedKeyPair preparedKey = PrepareKeyPair(keySpec);

        var (counter, scope) = CommandDispatchCounter.EnterOrReuseScope();
        using (scope)
        {
            int dispatchedTaps = 0;
            for (int i = 0; i < repeat; i++)
            {
                bool downPosted = false;
                try
                {
                    ct.ThrowIfCancellationRequested();
                    if (i > 0 && canNavigate && keyTarget is { } prior)
                    {
                        if (ReadKeyboardFocus() is not { } next || !prior.AllowsFieldNavigationTo(next))
                            throw CreatePartiallyDispatchedException("The keyboard destination changed during navigation.");
                        keyTarget = next;
                    }
                    SendInputs(preparedKey.DownInput, gateWithPermit: true,
                        commitRisk: pressCommitRisk, expectedRevision: pressCommitRisk ? pressPermitRev : null, keyboardTarget: keyTarget);
                    downPosted = true;
                    dispatchedTaps++;
                }
                catch (PartiallyDispatchedOutcomeUnknownException)
                {
                    throw;
                }
                catch (Exception) when (dispatchedTaps > 0)
                {
                    throw CreatePartiallyDispatchedException(
                        $"press {keySpec.CanonicalName} interrupted after {dispatchedTaps}/{repeat} tap(s)");
                }

                bool keyUpFailed = false;
                bool interruptedDuringHold = false;
                try
                {
                    await Task.Delay(pacing.KeyDownHoldMs, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (dispatchedTaps < repeat)
                {
                    interruptedDuringHold = true;
                }
                catch (OperationCanceledException)
                {
                    // Final tap already dispatched; finish single ungated UP in finally below.
                }
                finally
                {
                    // Single ungated key-up release point (eliminates duplicate UP between cancel catch & finally!).
                    if (downPosted)
                    {
                        try
                        {
                            SendInputs(preparedKey.UpInput, gateWithPermit: false);
                        }
                        catch
                        {
                            keyUpFailed = true;
                            RecordPendingReleaseKey(keySpec);
                        }
                    }
                }
                if (keyUpFailed)
                {
                    throw CreatePartiallyDispatchedException(
                        $"press {keySpec.CanonicalName} key-up failed after key-down {dispatchedTaps}/{repeat}");
                }
                if (interruptedDuringHold)
                {
                    throw CreatePartiallyDispatchedException(
                        $"press {keySpec.CanonicalName} interrupted during tap {dispatchedTaps}/{repeat}");
                }

                if (i + 1 < repeat)
                {
                    try
                    {
                        await Task.Delay(pacing.PostKeyUpSettleMs, ct).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        throw CreatePartiallyDispatchedException(
                            $"press {keySpec.CanonicalName} interrupted after {dispatchedTaps}/{repeat} tap(s)");
                    }
                }
                else if (pacing.PostKeyUpSettleMs > 0)
                {
                    // All requested taps have already been delivered; ignore post-final-tap settle cancel
                    // so a completed single/final press is NEVER misclassified as unexecuted!
                    try { await Task.Delay(pacing.PostKeyUpSettleMs, ct).ConfigureAwait(false); }
                    catch (OperationCanceledException) { }
                }
            }

            return StampCounts(
                ToolExecutionResult.Success(
                    JsonSerializer.Serialize(new { ok = true, key = keySpec.CanonicalName, repeat, rapid = pacing.IsRapidUnmodified }),
                    visualChange: true,
                    mutatesDesktop: true),
                counter);
        }
    }

    public async Task<ToolExecutionResult> HotkeyAsync(string chord, CancellationToken ct, nint expectedForegroundHwnd = 0)
    {
        ct.ThrowIfCancellationRequested();

        if (!TryDrainPendingReleasesBeforeDown(out var pendingReleaseFailure))
            return pendingReleaseFailure!;

        if (string.IsNullOrWhiteSpace(chord))
            return ToolExecutionResult.Failure("input.invalid_chord", "Hotkey chord cannot be empty.");

        string trimmed = chord.Trim();
        string resolvedChord = SymbolicShortcuts.TryGetValue(trimmed, out var mapped) ? mapped : trimmed;

        if (!TryParseChord(resolvedChord, out var keys, out var error))
            return ToolExecutionResult.Failure("input.unknown_key", error!);

        lock (_heldLock)
        {
            foreach (var k in keys)
            {
                if (_heldKeys.Any(h => h.VirtualKey == k.VirtualKey))
                {
                    return ToolExecutionResult.Failure(
                        "input.key_currently_held",
                        $"Cannot execute chord '{chord}' because key '{k.CanonicalName}' is currently held.");
                }
            }
        }

        var gate = _actionGate.VerifyHotkeyAllowed(resolvedChord);
        if (!gate.Allowed)
            return ToolExecutionResult.Failure(gate.Code, gate.Message);

        if (expectedForegroundHwnd != 0 && !IsExpectedForegroundTargetActive(expectedForegroundHwnd))
            return ToolExecutionResult.Failure("launcher.focus_lost", "Target window lost foreground focus before hotkey dispatch.");

        VoiceCommitRisk.ModifierFlags heldModsForChord;
        lock (_heldLock)
            heldModsForChord = ExtractHeldModifierFlagsLocked();
        // PR #120 Round-1 P1 #7: Compute chord commit risk directly from resolved VirtualKeys + held VKs so
        // left/right modifier aliases (`lalt+s`, `ralt`, `lctrl+lshift+d`) can NEVER bypass the commit barrier!
        var chordVirtualKeys = new ushort[keys.Count];
        for (int idx = 0; idx < keys.Count; idx++)
            chordVirtualKeys[idx] = keys[idx].VirtualKey;
        bool chordCommitRisk = VoiceCommitRisk.RequiresBarrierForVirtualKeys(chordVirtualKeys, heldModsForChord);
        ExecutionPermit.CheckDispatch(chordCommitRisk);
        ulong? chordPermitRev = ExecutionPermit.CurrentApprovedRevision ?? ExecutionPermit.Current?.Revision;

        // PR #189: Pre-allocate ALL chord (down, up) pairs atomically BEFORE posting the first keyDown!
        var preparedPairs = new PreparedKeyPair[keys.Count];
        for (int idx = 0; idx < keys.Count; idx++)
            preparedPairs[idx] = PrepareKeyPair(keys[idx]);

        var (counter, scope) = CommandDispatchCounter.EnterOrReuseScope();
        using (scope)
        {
            var pressed = new List<PreparedKeyPair>(preparedPairs.Length);
            bool chordReleaseFailed = false;
            string? partialInterruptDetail = null;
            try
            {
                foreach (var pair in preparedPairs)
                {
                    try
                    {
                        ct.ThrowIfCancellationRequested();
                        SendInputs(pair.DownInput, gateWithPermit: true, commitRisk: chordCommitRisk,
                            expectedRevision: chordCommitRisk ? chordPermitRev : null);
                        pressed.Add(pair);
                    }
                    catch (PartiallyDispatchedOutcomeUnknownException ex)
                    {
                        partialInterruptDetail = ex.Message;
                        break;
                    }
                    catch (Exception) when (pressed.Count > 0)
                    {
                        partialInterruptDetail = $"hotkey {trimmed} interrupted after {pressed.Count}/{preparedPairs.Length} key(s)";
                        break;
                    }
                }

                if (partialInterruptDetail is null)
                {
                    try { await Task.Delay(15, ct).ConfigureAwait(false); }
                    catch (OperationCanceledException) { /* All chord keys pressed; finish ungated release in finally. */ }
                }
            }
            finally
            {
                for (int i = pressed.Count - 1; i >= 0; i--)
                {
                    try
                    {
                        SendInputs(pressed[i].UpInput, gateWithPermit: false);
                    }
                    catch
                    {
                        chordReleaseFailed = true;
                        RecordPendingReleaseKey(pressed[i].Spec);
                    }
                }
            }
            // Codex R1 P2#5: Construct PartiallyDispatchedOutcomeUnknownException AFTER reverse ungated UPs
            // complete in finally so counter.PostedEvents accurately includes the released key-up events!
            if (chordReleaseFailed && pressed.Count > 0)
            {
                throw CreatePartiallyDispatchedException(
                    $"hotkey {trimmed} key-up failed after pressing {pressed.Count}/{preparedPairs.Length} key(s)");
            }
            if (partialInterruptDetail is not null)
            {
                throw CreatePartiallyDispatchedException(partialInterruptDetail);
            }

            return StampCounts(
                ToolExecutionResult.Success(
                    JsonSerializer.Serialize(new { ok = true, chord = trimmed, resolved = resolvedChord }),
                    visualChange: true,
                    mutatesDesktop: true),
                counter);
        }
    }

    public async Task<ToolExecutionResult> ScrollAsync(int dy, int dx, DesktopPixel? at, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        if (!TryDrainPendingReleasesBeforeDown(out var pendingReleaseFailure))
            return pendingReleaseFailure!;

        if (IsInputAborted?.Invoke() == true)
            return ToolExecutionResult.Failure("input.user_takeover", "Aborted scroll due to physical user takeover.");

        var target = at ?? GetCurrentCursorPixel();
        var gate = _actionGate.VerifyTargetAtPoint(target);
        if (!gate.Allowed)
            return ToolExecutionResult.Failure(gate.Code, gate.Message);

        if (at.HasValue)
        {
            SendTrackedAbsoluteMouseMove(target.X, target.Y);
            await Task.Delay(10, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (IsInputAborted?.Invoke() == true)
                return ToolExecutionResult.Failure("input.user_takeover", "Aborted scroll after cursor warp due to physical user takeover.");
            if (!TryGetCurrentCursorPixel(out var liveAtScroll) ||
                Math.Abs(liveAtScroll.X - target.X) > PhysicalMouseTakeoverTracker.ProgrammaticWarpMatchTolerancePx ||
                Math.Abs(liveAtScroll.Y - target.Y) > PhysicalMouseTakeoverTracker.ProgrammaticWarpMatchTolerancePx)
            {
                return ToolExecutionResult.Failure("input.cursor_drifted", "Aborted scroll because cursor position could not be verified on target before dispatch.");
            }
            var postScrollGate = _actionGate.VerifyTargetAtPoint(target);
            if (!postScrollGate.Allowed)
                return ToolExecutionResult.Failure(postScrollGate.Code, postScrollGate.Message);
            ct.ThrowIfCancellationRequested();
            if (IsInputAborted?.Invoke() == true)
                return ToolExecutionResult.Failure("input.user_takeover", "Aborted scroll right before dispatch due to physical user takeover or environment change.");
        }

        ExecutionPermit.CheckDispatch(commit: false);

        // macOS Wire convention: positive dy scrolls DOWN; Win32 MOUSEEVENTF_WHEEL negative delta scrolls DOWN.
        int wheelDeltaY = -ScaleWheelDelta(dy);
        int wheelDeltaX = ScaleWheelDelta(dx);

        if (wheelDeltaY != 0)
            SendMouseWheel(MOUSEEVENTF_WHEEL, wheelDeltaY, gateWithPermit: true);

        if (wheelDeltaX != 0)
            SendMouseWheel(MOUSEEVENTF_HWHEEL, wheelDeltaX, gateWithPermit: true);

        return ToolExecutionResult.Success(
            JsonSerializer.Serialize(new { ok = true, dy, dx, wheelDeltaY, wheelDeltaX, x = target.X, y = target.Y }),
            visualChange: wheelDeltaY != 0 || wheelDeltaX != 0,
            mutatesDesktop: wheelDeltaY != 0 || wheelDeltaX != 0,
            landedPixel: target);
    }

    public IReadOnlyList<WindowDescriptor> ListWindows()
    {
        nint fg = GetForegroundWindow();
        nint shell = GetShellWindow();
        var windows = new List<WindowDescriptor>();

        _ = EnumWindows((hwnd, _) =>
        {
            if (hwnd == 0 || hwnd == shell || !IsWindowVisible(hwnd))
                return true;

            int exStyle = GetWindowLongW(hwnd, GWL_EXSTYLE);
            if ((exStyle & WS_EX_TOOLWINDOW) != 0 && (exStyle & WS_EX_APPWINDOW) == 0)
                return true;

            if (DwmGetWindowAttribute(hwnd, DWMWA_CLOAKED, out int cloaked, sizeof(int)) == 0 && cloaked != 0)
                return true;

            if (GetWindowThreadProcessId(hwnd, out int outerPid) == 0 || outerPid <= 0 ||
                outerPid == Environment.ProcessId)
            {
                return true;
            }

            var (effectivePid, app) = ExternalAppTracker.ResolveEffectiveApp(hwnd, outerPid);
            if (effectivePid == Environment.ProcessId || string.IsNullOrWhiteSpace(app))
                return true;

            if (ActionGate.IsProcessForbidden(app))
                return true;

            string title = ExternalAppTracker.GetWindowTitle(hwnd);
            if (string.IsNullOrWhiteSpace(title))
                return true;

            // Exclude desktop shell host window ("Program Manager").
            if (string.Equals(app, "explorer", StringComparison.OrdinalIgnoreCase) &&
                string.Equals(title, "Program Manager", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            bool isMinimized = IsIconic(hwnd);
            var bounds = ExternalAppTracker.GetWindowBounds(hwnd);
            if (!isMinimized && !bounds.IsValid)
                return true;

            windows.Add(new WindowDescriptor(
                Handle: hwnd,
                ProcessId: effectivePid,
                App: app,
                Title: title,
                Bounds: bounds,
                IsMinimized: isMinimized,
                IsForeground: hwnd == fg));

            return true;
        }, 0);

        return windows;
    }

    public async Task<ToolExecutionResult> FocusWindowAsync(
        string appName,
        string? titleFilter,
        int? index,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        if (string.IsNullOrWhiteSpace(appName))
            return ToolExecutionResult.Failure("window.invalid_query", "App name cannot be empty.");

        var matches = FindMatchingWindows(appName.Trim(), titleFilter);
        if (matches.Count == 0)
        {
            return ToolExecutionResult.Failure(
                "window.not_found",
                $"No visible window found matching '{appName}'" +
                (string.IsNullOrWhiteSpace(titleFilter) ? "." : $" with title containing '{titleFilter}'."));
        }

        WindowDescriptor chosen;
        if (index.HasValue)
        {
            if (index.Value < 0 || index.Value >= matches.Count)
            {
                return ToolExecutionResult.Failure(
                    "window.index_out_of_range",
                    $"Window index {index.Value} is out of range (found {matches.Count}).");
            }
            chosen = matches[index.Value];
        }
        else
        {
            chosen = matches.FirstOrDefault(w => !w.IsMinimized) ?? matches[0];
        }

        var gate = _actionGate.VerifyWindowAllowed(chosen.Handle);
        if (!gate.Allowed)
            return ToolExecutionResult.Failure(gate.Code, gate.Message);

        bool focused = await FocusHwndAsync(chosen.Handle, ct).ConfigureAwait(false);
        if (!focused)
            return ToolExecutionResult.Failure("window.focus_failed", "The requested window did not take foreground focus.");
        return ToolExecutionResult.Success(
            JsonSerializer.Serialize(new
            {
                ok = true,
                app = chosen.App,
                title = chosen.Title,
                focused,
                wasMinimized = chosen.IsMinimized
            }),
            visualChange: true,
            mutatesDesktop: true) with { KeyboardTarget = VerifiedKeyboardTarget(chosen.Handle) };
    }

    public async Task<ToolExecutionResult> OpenAppAsync(string appName, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        if (string.IsNullOrWhiteSpace(appName))
            return ToolExecutionResult.Failure("app.invalid_name", "App name cannot be empty.");

        string trimmed = appName.Trim();
        if (trimmed.Length > 200)
            return ToolExecutionResult.Failure("app.invalid_name", "App name is too long.");

        if (trimmed.IndexOfAny(ForbiddenShellChars) >= 0)
        {
            return ToolExecutionResult.Failure(
                "app.invalid_name",
                "App name contains disallowed shell metacharacters.");
        }

        if (ActionGate.IsProcessForbidden(trimmed))
        {
            return ToolExecutionResult.Failure(
                "target.forbidden_process",
                $"Opening sensitive process '{trimmed}' is blocked for security.");
        }

        // Short-circuit: focus an existing running window if one is already open.
        var existing = FindMatchingWindows(trimmed, titleFilter: null);
        if (existing.Count > 0)
        {
            var chosen = existing.FirstOrDefault(w => !w.IsMinimized) ?? existing[0];
            var gate = _actionGate.VerifyWindowAllowed(chosen.Handle);
            if (!gate.Allowed)
                return ToolExecutionResult.Failure(gate.Code, gate.Message);

            bool focused = await FocusHwndAsync(chosen.Handle, ct).ConfigureAwait(false);
            return ToolExecutionResult.Success(
                JsonSerializer.Serialize(new
                {
                    ok = true,
                    app = chosen.App,
                    title = chosen.Title,
                    alreadyRunning = true,
                    focused
                }),
                visualChange: true,
                mutatesDesktop: true);
        }

        string launchTarget = FriendlyApps.TryGetValue(trimmed, out var alias)
            ? alias.LaunchTarget
            : trimmed;

        if (!FriendlyApps.ContainsKey(trimmed) && trimmed.Contains(':'))
        {
            return ToolExecutionResult.Failure(
                "app.invalid_name",
                "Arbitrary URI schemes or drive-qualified commands are not permitted in open_app. Use open_url for http/https URLs.");
        }

        if (ActionGate.IsProcessForbidden(launchTarget))
        {
            return ToolExecutionResult.Failure(
                "target.forbidden_process",
                $"Opening sensitive process '{launchTarget}' is blocked for security.");
        }

        try
        {
            using var proc = Process.Start(new ProcessStartInfo(launchTarget) { UseShellExecute = true });
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or FileNotFoundException)
        {
            return ToolExecutionResult.Failure("app.launch_failed", $"Could not launch '{trimmed}': {ex.Message}");
        }

        // Brief wait so the newly launched window appears before capture/next step.
        long start = Stopwatch.GetTimestamp();
        while (Stopwatch.GetElapsedTime(start) < TimeSpan.FromMilliseconds(500))
        {
            await Task.Delay(50, ct).ConfigureAwait(false);
            if (FindMatchingWindows(trimmed, titleFilter: null).Count > 0)
                break;
        }

        _appTracker.RememberCurrentForeground();
        return ToolExecutionResult.Success(
            JsonSerializer.Serialize(new { ok = true, app = trimmed, launched = launchTarget, alreadyRunning = false }),
            visualChange: true,
            mutatesDesktop: true);
    }

    public async Task<ToolExecutionResult> OpenUrlAsync(string url, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        if (string.IsNullOrWhiteSpace(url))
            return ToolExecutionResult.Failure("url.invalid", "URL cannot be empty.");

        string trimmed = url.Trim();
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) ||
            (!uri.Scheme.Equals("http", StringComparison.OrdinalIgnoreCase) &&
             !uri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase)) ||
            string.IsNullOrWhiteSpace(uri.Host))
        {
            return ToolExecutionResult.Failure(
                "url.invalid_scheme",
                "Only valid absolute http:// or https:// URLs are allowed.");
        }

        try
        {
            using var proc = Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        {
            return ToolExecutionResult.Failure("url.open_failed", $"Could not open URL: {ex.Message}");
        }

        await Task.Delay(250, ct).ConfigureAwait(false);
        _appTracker.RememberCurrentForeground();

        return ToolExecutionResult.Success(
            JsonSerializer.Serialize(new { ok = true, url = uri.AbsoluteUri }),
            visualChange: true,
            mutatesDesktop: true);
    }

    public Task<ToolExecutionResult> ReadClipboardAsync(CancellationToken ct)
    {
        return RunOnStaAsync(() =>
        {
            const int maxAttempts = 6;
            for (int attempt = 1; attempt <= maxAttempts; attempt++)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    uint seq = GetClipboardSequenceNumber();
                    if (!WpfClipboard.ContainsText())
                    {
                        return ToolExecutionResult.Success(
                            JsonSerializer.Serialize(new
                            {
                                ok = true,
                                hasText = false,
                                text = string.Empty,
                                sequenceNumber = seq
                            }),
                            mutatesDesktop: false);
                    }

                    string fullText = WpfClipboard.GetText();
                    bool truncated = fullText.Length > MaxClipboardReadLength;
                    string text = truncated ? fullText[..MaxClipboardReadLength] : fullText;

                    return ToolExecutionResult.Success(
                        JsonSerializer.Serialize(new
                        {
                            ok = true,
                            hasText = true,
                            text,
                            length = fullText.Length,
                            truncated,
                            sequenceNumber = seq
                        }),
                        mutatesDesktop: false);
                }
                catch (COMException) when (attempt < maxAttempts)
                {
                    Thread.Sleep(25);
                }
            }

            return ToolExecutionResult.Failure("clipboard.busy", "Clipboard is locked by another application.");
        }, ct);
    }

    public Task<ToolExecutionResult> WriteClipboardAsync(string text, CancellationToken ct)
    {
        if (text is null)
            return Task.FromResult(ToolExecutionResult.Failure("clipboard.invalid", "Clipboard text cannot be null."));

        if (text.Length > MaxClipboardWriteLength)
        {
            return Task.FromResult(ToolExecutionResult.Failure(
                "clipboard.too_large",
                $"Clipboard text exceeds {MaxClipboardWriteLength} characters."));
        }

        return RunOnStaAsync(() =>
        {
            const int maxAttempts = 6;
            for (int attempt = 1; attempt <= maxAttempts; attempt++)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    ExecutionPermit.CheckDispatch(commit: false);
                    uint beforeSeq = GetClipboardSequenceNumber();
                    WpfClipboard.SetDataObject(text, copy: true);
                    uint afterSeq = GetClipboardSequenceNumber();

                    return ToolExecutionResult.Success(
                        JsonSerializer.Serialize(new
                        {
                            ok = true,
                            length = text.Length,
                            beforeSequence = beforeSeq,
                            afterSequence = afterSeq
                        }),
                        visualChange: false,
                        mutatesDesktop: true);
                }
                catch (COMException) when (attempt < maxAttempts)
                {
                    Thread.Sleep(25);
                }
            }

            return ToolExecutionResult.Failure("clipboard.busy", "Clipboard is locked by another application.");
        }, ct);
    }

    internal static (int NormX, int NormY) NormalizeVirtualDesktopPoint(
        int x, int y, int vx, int vy, int vw, int vh)
    {
        int clampedX = vw > 0 ? Math.Clamp(x, vx, vx + vw - 1) : x;
        int clampedY = vh > 0 ? Math.Clamp(y, vy, vy + vh - 1) : y;

        int normX = vw > 0
            ? Math.Clamp((int)Math.Floor(((clampedX - vx + 0.5) * 65536.0) / vw), 0, 65535)
            : 0;
        int normY = vh > 0
            ? Math.Clamp((int)Math.Floor(((clampedY - vy + 0.5) * 65536.0) / vh), 0, 65535)
            : 0;

        return (normX, normY);
    }

    internal static int ScaleWheelDelta(int amount)
    {
        if (amount == 0)
            return 0;

        int sign = Math.Sign(amount);
        int mag = Math.Abs(amount);
        int scaled = (int)Math.Round(mag * 120.0 / 100.0);
        scaled = Math.Clamp(scaled, 120, 120 * 20);
        return sign * scaled;
    }

    private List<WindowDescriptor> FindMatchingWindows(string appName, string? titleFilter)
    {
        var all = ListWindows();
        string[]? aliasProcesses = FriendlyApps.TryGetValue(appName, out var alias) ? alias.ProcessNames : null;

        bool MatchesApp(WindowDescriptor w)
        {
            if (aliasProcesses is not null)
            {
                foreach (var procName in aliasProcesses)
                {
                    if (w.App.Equals(procName, StringComparison.OrdinalIgnoreCase))
                        return true;
                }
            }

            if (w.App.Equals(appName, StringComparison.OrdinalIgnoreCase) ||
                w.App.Contains(appName, StringComparison.OrdinalIgnoreCase) ||
                w.Title.Contains(appName, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            return false;
        }

        var results = new List<WindowDescriptor>();
        foreach (var w in all)
        {
            if (!MatchesApp(w))
                continue;

            if (!string.IsNullOrWhiteSpace(titleFilter) &&
                !w.Title.Contains(titleFilter, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            results.Add(w);
        }

        return results;
    }

    private async Task<bool> FocusHwndAsync(nint hwnd, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        ExecutionPermit.CheckDispatch(commit: false);
        if (IsIconic(hwnd))
            ShowWindow(hwnd, SW_RESTORE);

        _ = SetForegroundWindow(hwnd);

        long start = Stopwatch.GetTimestamp();
        while (Stopwatch.GetElapsedTime(start) < TimeSpan.FromMilliseconds(400))
        {
            if (GetForegroundWindow() == hwnd)
            {
                _appTracker.RememberWindow(hwnd);
                return true;
            }

            await Task.Delay(20, ct).ConfigureAwait(false);
        }

        _appTracker.RememberWindow(hwnd);
        return GetForegroundWindow() == hwnd;
    }

    private static DesktopPixel GetCurrentCursorPixel()
    {
        return GetCursorPos(out var pt) ? new DesktopPixel(pt.X, pt.Y) : new DesktopPixel(0, 0);
    }

    private void SendAbsoluteMouseMove(DesktopPixel target, bool restoring)
    {
        int vx = GetSystemMetrics(SM_XVIRTUALSCREEN);
        int vy = GetSystemMetrics(SM_YVIRTUALSCREEN);
        int vw = GetSystemMetrics(SM_CXVIRTUALSCREEN);
        int vh = GetSystemMetrics(SM_CYVIRTUALSCREEN);
        var (normX, normY) = NormalizeVirtualDesktopPoint(target.X, target.Y, vx, vy, vw, vh);

        var input = new INPUT
        {
            Type = INPUT_MOUSE,
            Union = new InputUnion
            {
                Mouse = new MOUSEINPUT
                {
                    Dx = normX,
                    Dy = normY,
                    Flags = MOUSEEVENTF_MOVE | MOUSEEVENTF_ABSOLUTE | MOUSEEVENTF_VIRTUALDESK
                }
            }
        };
        SendInputs([input], gateWithPermit: !restoring, warp: target);
    }

    private void SendMouseFlag(uint flag, bool gateWithPermit = false, bool commitRisk = false)
    {
        var input = new INPUT
        {
            Type = INPUT_MOUSE,
            Union = new InputUnion
            {
                Mouse = new MOUSEINPUT { Flags = flag }
            }
        };
        SendInputs([input], gateWithPermit, commitRisk);
    }

    private void SendMouseButtons(uint downFlag, uint upFlag, bool gateWithPermit = false, bool commitRisk = false)
    {
        var inputs = new INPUT[2];
        inputs[0] = new INPUT
        {
            Type = INPUT_MOUSE,
            Union = new InputUnion { Mouse = new MOUSEINPUT { Flags = downFlag } }
        };
        inputs[1] = new INPUT
        {
            Type = INPUT_MOUSE,
            Union = new InputUnion { Mouse = new MOUSEINPUT { Flags = upFlag } }
        };
        SendInputs(inputs, gateWithPermit, commitRisk);
    }

    private void SendMouseWheel(uint wheelFlag, int delta, bool gateWithPermit = false)
    {
        var input = new INPUT
        {
            Type = INPUT_MOUSE,
            Union = new InputUnion
            {
                Mouse = new MOUSEINPUT
                {
                    Flags = wheelFlag,
                    MouseData = unchecked((uint)delta)
                }
            }
        };
        SendInputs([input], gateWithPermit, commitRisk: false);
    }

    private PreparedKeyPair PrepareKeyPair(KeySpec spec)
    {
        if (spec.VirtualKey == 0)
            throw new ArgumentException($"Invalid virtual key for '{spec.CanonicalName}'.", nameof(spec));
        uint ext = spec.IsExtended ? KEYEVENTF_EXTENDEDKEY : 0;
        ushort scanCode = (ushort)MapVirtualKeyW(spec.VirtualKey, MAPVK_VK_TO_VSC);
        var down = new INPUT[]
        {
            new INPUT
            {
                Type = INPUT_KEYBOARD,
                Union = new InputUnion
                {
                    Keyboard = new KEYBDINPUT
                    {
                        VirtualKey = spec.VirtualKey,
                        ScanCode = scanCode,
                        Flags = ext
                    }
                }
            }
        };
        var up = new INPUT[]
        {
            new INPUT
            {
                Type = INPUT_KEYBOARD,
                Union = new InputUnion
                {
                    Keyboard = new KEYBDINPUT
                    {
                        VirtualKey = spec.VirtualKey,
                        ScanCode = scanCode,
                        Flags = ext | KEYEVENTF_KEYUP
                    }
                }
            }
        };
        return new PreparedKeyPair(spec, down, up);
    }

    private static ToolExecutionResult StampCounts(ToolExecutionResult result, CommandDispatchCounter counter) =>
        result with
        {
            PostedEvents = Math.Max(result.PostedEvents, counter.PostedEvents),
            DeliveredUtf16Units = Math.Max(result.DeliveredUtf16Units, counter.DeliveredUtf16Units)
        };

    private static PartiallyDispatchedOutcomeUnknownException CreatePartiallyDispatchedException(string detail) =>
        new(
            detail,
            CommandDispatchCounter.Current?.PostedEvents ?? 0,
            CommandDispatchCounter.Current?.DeliveredUtf16Units ?? 0);

    private static void RecordAcceptedSendInputs(INPUT[] inputs, uint sentCount)
    {
        if (sentCount == 0 || CommandDispatchCounter.Current is not { } counter)
            return;
        int accepted = (int)Math.Min(sentCount, (uint)inputs.Length);
        if (accepted <= 0)
            return;
        counter.AddPostedEvents(accepted);
        int unicodeDowns = 0;
        for (int i = 0; i < accepted; i++)
        {
            if (inputs[i].Type == INPUT_KEYBOARD)
            {
                uint flags = inputs[i].Union.Keyboard.Flags;
                if ((flags & KEYEVENTF_UNICODE) != 0 && (flags & KEYEVENTF_KEYUP) == 0)
                    unicodeDowns++;
            }
        }
        if (unicodeDowns > 0)
            counter.AddDeliveredUtf16Units(unicodeDowns);
    }

    private void SendKeyEvent(ushort vk, bool keyUp, bool isExtended, bool gateWithPermit = false, bool commitRisk = false,
        ulong? expectedRevision = null, LiveFocusIdentity? keyboardTarget = null)
    {
        uint flags = 0;
        if (isExtended) flags |= KEYEVENTF_EXTENDEDKEY;
        if (keyUp) flags |= KEYEVENTF_KEYUP;

        ushort scanCode = (ushort)MapVirtualKeyW(vk, MAPVK_VK_TO_VSC);
        var input = new INPUT
        {
            Type = INPUT_KEYBOARD,
            Union = new InputUnion
            {
                Keyboard = new KEYBDINPUT
                {
                    VirtualKey = vk,
                    ScanCode = scanCode,
                    Flags = flags
                }
            }
        };
        // Key-up events are NEVER gated by ExecutionPermit!
        SendInputs([input], gateWithPermit: !keyUp && gateWithPermit, commitRisk: !keyUp && commitRisk,
            expectedRevision: !keyUp ? expectedRevision : null, keyboardTarget: keyboardTarget);
    }

    private void SendKeyTap(ushort vk, bool isExtended, bool gateWithPermit = false, bool commitRisk = false,
        ulong? expectedRevision = null, LiveFocusIdentity? keyboardTarget = null)
    {
        uint ext = isExtended ? KEYEVENTF_EXTENDEDKEY : 0;
        ushort scanCode = (ushort)MapVirtualKeyW(vk, MAPVK_VK_TO_VSC);
        var inputs = new INPUT[2];
        inputs[0] = new INPUT
        {
            Type = INPUT_KEYBOARD,
            Union = new InputUnion
            {
                Keyboard = new KEYBDINPUT
                {
                    VirtualKey = vk,
                    ScanCode = scanCode,
                    Flags = ext
                }
            }
        };
        inputs[1] = new INPUT
        {
            Type = INPUT_KEYBOARD,
            Union = new InputUnion
            {
                Keyboard = new KEYBDINPUT
                {
                    VirtualKey = vk,
                    ScanCode = scanCode,
                    Flags = ext | KEYEVENTF_KEYUP
                }
            }
        };
        SendInputs(inputs, gateWithPermit, commitRisk, expectedRevision, keyboardTarget: keyboardTarget);
    }

    private static void AddUnicodeChar(List<INPUT> batch, char ch)
    {
        batch.Add(new INPUT
        {
            Type = INPUT_KEYBOARD,
            Union = new InputUnion
            {
                Keyboard = new KEYBDINPUT
                {
                    VirtualKey = 0,
                    ScanCode = ch,
                    Flags = KEYEVENTF_UNICODE
                }
            }
        });
        batch.Add(new INPUT
        {
            Type = INPUT_KEYBOARD,
            Union = new InputUnion
            {
                Keyboard = new KEYBDINPUT
                {
                    VirtualKey = 0,
                    ScanCode = ch,
                    Flags = KEYEVENTF_UNICODE | KEYEVENTF_KEYUP
                }
            }
        });
    }

    private VoiceCommitRisk.ModifierFlags ExtractHeldModifierFlagsLocked()
    {
        VoiceCommitRisk.ModifierFlags flags = VoiceCommitRisk.ModifierFlags.None;
        foreach (var k in _heldKeys)
        {
            flags |= VoiceCommitRisk.ModifierFlagFromVirtualKey(k.VirtualKey);
            if (VoiceCommitRisk.TryParseModifierToken(k.CanonicalName, out var byName))
                flags |= byName;
        }
        foreach (var k in _pendingReleaseKeys)
        {
            flags |= VoiceCommitRisk.ModifierFlagFromVirtualKey(k.VirtualKey);
            if (VoiceCommitRisk.TryParseModifierToken(k.CanonicalName, out var byName))
                flags |= byName;
        }
        return flags;
    }

    private uint InvokeSendInput(INPUT[] inputs)
    {
        // PR #91 + macOS #178: Unconditionally stamp Skydive's 32-bit magic tag at the sole SendInput exit
        // so normal inputs AND partial-dispatch compensation UPs can never enter the OS queue untagged.
        nuint tag = unchecked((nuint)PhysicalMouseTakeoverTracker.SkydiveInjectedExtraInfoTag);
        for (int i = 0; i < inputs.Length; i++)
        {
            if (inputs[i].Type == INPUT_MOUSE)
                inputs[i].Union.Mouse.ExtraInfo = tag;
            else if (inputs[i].Type == INPUT_KEYBOARD)
                inputs[i].Union.Keyboard.ExtraInfo = tag;
        }

        if (SendInputInvokerForTesting is { } hook)
        {
            var probes = new SyntheticInputProbe[inputs.Length];
            for (int i = 0; i < inputs.Length; i++)
            {
                bool isKb = inputs[i].Type == INPUT_KEYBOARD;
                probes[i] = isKb
                    ? new SyntheticInputProbe(true, inputs[i].Union.Keyboard.VirtualKey, (inputs[i].Union.Keyboard.Flags & KEYEVENTF_KEYUP) != 0, 0,
                        inputs[i].Union.Keyboard.ExtraInfo, inputs[i].Union.Keyboard.ScanCode,
                        (inputs[i].Union.Keyboard.Flags & KEYEVENTF_UNICODE) != 0)
                    : new SyntheticInputProbe(false, 0, false, inputs[i].Union.Mouse.Flags, inputs[i].Union.Mouse.ExtraInfo);
            }
            return hook(probes);
        }
        return SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<INPUT>());
    }

    private void SendInputs(INPUT[] inputs, bool gateWithPermit = false, bool commitRisk = false,
        ulong? expectedRevision = null, DesktopPixel? warp = null, LiveFocusIdentity? keyboardTarget = null,
        nint documentEdit = 0)
    {
        if (inputs.Length == 0) return;

        int err = 0;
        uint Send()
        {
            if (gateWithPermit && IsInputAborted?.Invoke() == true)
                throw new VoiceSupersededInputException("Physical takeover interrupted input dispatch.");
            if (gateWithPermit && (keyboardTarget ?? ExecutionPermit.CurrentGuardedFocus) is { } focus)
            {
                bool matches = inputs[0].Type == INPUT_KEYBOARD
                    ? ReadKeyboardFocus() is { IsValid: true } live && focus.MatchesKeyboard(live)
                    : GetForegroundWindow() == focus.WindowHandle &&
                      GetWindowThreadProcessId(focus.WindowHandle, out int pid) != 0 && pid == focus.ProcessId;
                if (!matches || (documentEdit != 0 && ReadDocumentEdit(focus) != documentEdit))
                    throw new VoiceSupersededInputException("The foreground input target changed.");
            }
            if (gateWithPermit && ExecutionPermit.CurrentApprovedTarget is not null &&
                !ExecutionPermit.HasPostedInput && ReviewControls.HasHeldShortcut())
                throw new VoiceSupersededInputException("A physical modifier or review shortcut is still pressed.");
            if (warp is { } target)
                OnProgrammaticWarp?.Invoke(target);
            uint count = InvokeSendInput(inputs);
            if (count != (uint)inputs.Length && SendInputInvokerForTesting is null)
                err = Marshal.GetLastWin32Error();
            RecordAcceptedSendInputs(inputs, count);
            return count;
        }

        uint sent = gateWithPermit
            ? ExecutionPermit.PostInput(commitRisk || ExecutionPermit.CurrentApprovedTarget is not null, Send, expectedRevision)
            : Send();
        if (sent != (uint)inputs.Length)
        {
            // PR #120 Round-1 P1 #9 + Round-3 P1 + PR #189: When a non-empty prefix (0 < sent < inputs.Length) was injected into the OS,
            // compensate any unpaired DOWN events (retaining any uncompensated UP — including Unicode VK=0 UPs — in _pendingRelease*!)
            // AND throw PartiallyDispatchedOutcomeUnknownException carrying exact PostedEvents/DeliveredUtf16Units!
            if (sent > 0)
            {
                TryCompensatePartialPrefixDownInputs(inputs, (int)Math.Min(sent, (uint)inputs.Length));
                throw CreatePartiallyDispatchedException(
                    $"SendInput partially injected {sent}/{inputs.Length} event(s) (win32_err={err}); compensated unpaired DOWNs.");
            }
            if (gateWithPermit && ExecutionPermit.HasPostedInput)
                throw CreatePartiallyDispatchedException($"SendInput stopped after an earlier post (win32_err={err}).");
            if (err != 0)
                throw new Win32Exception(err);
            throw new InvalidOperationException($"SendInput injected 0/{inputs.Length} events (blocked by UIPI or security boundary).");
        }
    }

    private void TryCompensatePartialPrefixDownInputs(INPUT[] inputs, int sentCount)
    {
        bool leftDown = false, rightDown = false, middleDown = false;
        var heldKeys = new List<(ushort Vk, ushort Scan, uint Flags)>();

        for (int i = 0; i < sentCount; i++)
        {
            if (inputs[i].Type == INPUT_MOUSE)
            {
                uint f = inputs[i].Union.Mouse.Flags;
                if ((f & MOUSEEVENTF_LEFTDOWN) != 0) leftDown = true;
                if ((f & MOUSEEVENTF_LEFTUP) != 0) leftDown = false;
                if ((f & MOUSEEVENTF_RIGHTDOWN) != 0) rightDown = true;
                if ((f & MOUSEEVENTF_RIGHTUP) != 0) rightDown = false;
                if ((f & MOUSEEVENTF_MIDDLEDOWN) != 0) middleDown = true;
                if ((f & MOUSEEVENTF_MIDDLEUP) != 0) middleDown = false;
            }
            else if (inputs[i].Type == INPUT_KEYBOARD)
            {
                var k = inputs[i].Union.Keyboard;
                bool isUp = (k.Flags & KEYEVENTF_KEYUP) != 0;
                if (!isUp)
                {
                    heldKeys.Add((k.VirtualKey, k.ScanCode, k.Flags));
                }
                else
                {
                    int idx = heldKeys.FindLastIndex(h => h.Vk == k.VirtualKey && h.Scan == k.ScanCode);
                    if (idx >= 0) heldKeys.RemoveAt(idx);
                }
            }
        }

        var compensations = new List<INPUT>();
        if (leftDown)
            compensations.Add(new INPUT { Type = INPUT_MOUSE, Union = new InputUnion { Mouse = new MOUSEINPUT { Flags = MOUSEEVENTF_LEFTUP } } });
        if (rightDown)
            compensations.Add(new INPUT { Type = INPUT_MOUSE, Union = new InputUnion { Mouse = new MOUSEINPUT { Flags = MOUSEEVENTF_RIGHTUP } } });
        if (middleDown)
            compensations.Add(new INPUT { Type = INPUT_MOUSE, Union = new InputUnion { Mouse = new MOUSEINPUT { Flags = MOUSEEVENTF_MIDDLEUP } } });

        for (int i = heldKeys.Count - 1; i >= 0; i--)
        {
            var (vk, scan, flags) = heldKeys[i];
            compensations.Add(new INPUT
            {
                Type = INPUT_KEYBOARD,
                Union = new InputUnion
                {
                    Keyboard = new KEYBDINPUT
                    {
                        VirtualKey = vk,
                        ScanCode = scan,
                        Flags = flags | KEYEVENTF_KEYUP
                    }
                }
            });
        }

        if (compensations.Count > 0)
        {
            var arr = compensations.ToArray();
            uint compSent = InvokeSendInput(arr);
            RecordAcceptedSendInputs(arr, compSent);
            if (compSent < (uint)arr.Length)
            {
                for (int i = (int)compSent; i < arr.Length; i++)
                {
                    if (arr[i].Type == INPUT_MOUSE)
                    {
                        uint f = arr[i].Union.Mouse.Flags;
                        if ((f & MOUSEEVENTF_LEFTUP) != 0) RecordPendingReleaseMouseButton("left");
                        else if ((f & MOUSEEVENTF_RIGHTUP) != 0) RecordPendingReleaseMouseButton("right");
                        else if ((f & MOUSEEVENTF_MIDDLEUP) != 0) RecordPendingReleaseMouseButton("middle");
                    }
                    else if (arr[i].Type == INPUT_KEYBOARD)
                    {
                        var k = arr[i].Union.Keyboard;
                        if (k.VirtualKey != 0)
                            RecordPendingReleaseKey(new KeySpec($"vk_{k.VirtualKey:X2}", k.VirtualKey, (k.Flags & KEYEVENTF_EXTENDEDKEY) != 0));
                        else if ((k.Flags & KEYEVENTF_UNICODE) != 0)
                            RecordPendingReleaseUnicodeInput(arr[i]);
                    }
                }
            }
        }
    }

    private static string NormalizeMouseButton(string? button)
    {
        if (string.IsNullOrWhiteSpace(button))
            return string.Empty;

        return button.Trim().ToLowerInvariant() switch
        {
            "left" or "primary" or "lmb" => "left",
            "right" or "secondary" or "rmb" => "right",
            "middle" or "mmb" => "middle",
            _ => string.Empty
        };
    }

    private static (uint DownFlag, uint UpFlag) GetMouseButtonFlags(string normalizedButton) =>
        normalizedButton switch
        {
            "left" => (MOUSEEVENTF_LEFTDOWN, MOUSEEVENTF_LEFTUP),
            "right" => (MOUSEEVENTF_RIGHTDOWN, MOUSEEVENTF_RIGHTUP),
            "middle" => (MOUSEEVENTF_MIDDLEDOWN, MOUSEEVENTF_MIDDLEUP),
            _ => throw new ArgumentOutOfRangeException(nameof(normalizedButton))
        };

    internal static ReviewActionKind? GuardedShortcut(WireAction action, string app, IReadOnlyList<string> held)
    {
        string? chord = action switch
        {
            HotkeyAction hotkey => hotkey.Chord,
            PressKeysAction press => press.Key,
            HoldAction hold => hold.Target,
            _ => null
        };
        if (chord is null || !TryParseChord(chord, out var keys, out _))
            return null;

        string process = app.ToLowerInvariant();
        bool outlook = process is "outlook" or "olk" or "hxoutlook";
        bool messaging = outlook || process is "teams" or "ms-teams" or "slack";
        ReviewActionKind? risk = null;
        var mods = VoiceCommitRisk.ExtractHeldModifiers(held);
        foreach (var key in keys)
        {
            mods |= VoiceCommitRisk.ModifierFlagFromVirtualKey(key.VirtualKey);
            if ((messaging && mods == VoiceCommitRisk.ModifierFlags.Control && key.VirtualKey == VoiceCommitRisk.VkReturn) ||
                (outlook && mods == VoiceCommitRisk.ModifierFlags.Alt && key.VirtualKey == VoiceCommitRisk.VkS))
                risk = ReviewActionKind.Send;
            if (process == "explorer" &&
                ((key.VirtualKey == VoiceCommitRisk.VkDelete && mods is VoiceCommitRisk.ModifierFlags.None or VoiceCommitRisk.ModifierFlags.Shift) ||
                 (key.VirtualKey == VoiceCommitRisk.VkD && mods == VoiceCommitRisk.ModifierFlags.Control)))
                risk = ReviewActionKind.Delete;
        }
        if (risk is not null && keys.Count(k => VoiceCommitRisk.ModifierFlagFromVirtualKey(k.VirtualKey) == 0) != 1)
            throw new AssistantException("需要确认的快捷键只能包含一个操作键。");
        return risk;
    }

    private static bool TryParseChord(string chord, out List<KeySpec> keys, out string? error)
    {
        keys = [];
        error = null;

        var tokens = new List<string>();
        int idx = 0;
        while (idx < chord.Length)
        {
            int plus = chord.IndexOf('+', idx);
            if (plus < 0)
            {
                tokens.Add(chord[idx..].Trim());
                break;
            }

            if (plus == idx)
            {
                // Literal '+' key (e.g. "ctrl++").
                tokens.Add("+");
                idx = plus + 1;
                if (idx < chord.Length && chord[idx] == '+')
                    idx++;
                continue;
            }

            tokens.Add(chord[idx..plus].Trim());
            idx = plus + 1;
            if (idx == chord.Length)
            {
                // Trailing '+' means literal '+' key (e.g. "ctrl++" -> ["ctrl", "+"]).
                tokens.Add("+");
            }
        }

        if (tokens.Count == 0)
        {
            error = "Hotkey chord contains no keys.";
            return false;
        }

        var seen = new HashSet<ushort>();
        foreach (var token in tokens)
        {
            if (string.IsNullOrWhiteSpace(token) || !TryMapKey(token, out var spec))
            {
                error = $"Unknown key '{token}' in hotkey chord '{chord}'.";
                return false;
            }

            if (seen.Add(spec.VirtualKey))
                keys.Add(spec);
        }

        return keys.Count > 0;
    }

    private static bool TryMapKey(string rawKey, out KeySpec spec)
    {
        spec = default;
        if (string.IsNullOrWhiteSpace(rawKey))
            return false;

        string k = rawKey.Trim().ToLowerInvariant();

        if (k.Length == 1)
        {
            char c = k[0];
            if (c is >= 'a' and <= 'z')
            {
                spec = new KeySpec(k, (ushort)char.ToUpperInvariant(c), false);
                return true;
            }
            if (c is >= '0' and <= '9')
            {
                spec = new KeySpec(k, (ushort)c, false);
                return true;
            }
            return c switch
            {
                '-' => Set("minus", 0xBD, false, out spec),
                '=' or '+' => Set("equal", 0xBB, false, out spec),
                '[' => Set("lbracket", 0xDB, false, out spec),
                ']' => Set("rbracket", 0xDD, false, out spec),
                '\\' => Set("backslash", 0xDC, false, out spec),
                ';' => Set("semicolon", 0xBA, false, out spec),
                '\'' => Set("quote", 0xDE, false, out spec),
                ',' => Set("comma", 0xBC, false, out spec),
                '.' => Set("period", 0xBE, false, out spec),
                '/' => Set("slash", 0xBF, false, out spec),
                '`' => Set("grave", 0xC0, false, out spec),
                ' ' => Set("space", 0x20, false, out spec),
                _ => false
            };
        }

        return k switch
        {
            "return" or "enter" => Set("return", 0x0D, false, out spec),
            "tab" => Set("tab", 0x09, false, out spec),
            "escape" or "esc" => Set("escape", 0x1B, false, out spec),
            "backspace" or "back" => Set("backspace", 0x08, false, out spec),
            "delete" or "del" or "forwarddelete" => Set("delete", 0x2E, true, out spec),
            "space" or "spacebar" => Set("space", 0x20, false, out spec),

            "up" or "arrowup" => Set("up", 0x26, true, out spec),
            "down" or "arrowdown" => Set("down", 0x28, true, out spec),
            "left" or "arrowleft" => Set("left", 0x25, true, out spec),
            "right" or "arrowright" => Set("right", 0x27, true, out spec),

            "home" => Set("home", 0x24, true, out spec),
            "end" => Set("end", 0x23, true, out spec),
            "pageup" or "pgup" or "page_up" => Set("pageup", 0x21, true, out spec),
            "pagedown" or "pgdn" or "page_down" => Set("pagedown", 0x22, true, out spec),
            "insert" or "ins" => Set("insert", 0x2D, true, out spec),
            "capslock" or "caps_lock" => Set("capslock", 0x14, false, out spec),
            "printscreen" or "prtsc" or "snapshot" => Set("printscreen", 0x2C, true, out spec),

            "ctrl" or "control" or "lctrl" or "lcontrol" => Set("ctrl", 0xA2, false, out spec),
            "rctrl" or "rcontrol" => Set("rctrl", 0xA3, true, out spec),
            "shift" or "lshift" => Set("shift", 0xA0, false, out spec),
            "rshift" => Set("rshift", 0xA1, false, out spec),
            "alt" or "option" or "opt" or "lalt" or "menu" => Set("alt", 0xA4, false, out spec),
            "ralt" or "roption" => Set("ralt", 0xA5, true, out spec),
            "win" or "windows" or "cmd" or "command" or "meta" or "super" or "lwin" => Set("win", 0x5B, true, out spec),
            "rwin" => Set("rwin", 0x5C, true, out spec),

            "minus" => Set("minus", 0xBD, false, out spec),
            "equal" or "equals" or "plus" => Set("equal", 0xBB, false, out spec),
            "comma" => Set("comma", 0xBC, false, out spec),
            "period" or "dot" => Set("period", 0xBE, false, out spec),
            "slash" => Set("slash", 0xBF, false, out spec),
            "backslash" => Set("backslash", 0xDC, false, out spec),
            "semicolon" => Set("semicolon", 0xBA, false, out spec),
            "quote" or "apostrophe" => Set("quote", 0xDE, false, out spec),
            "grave" or "backtick" => Set("grave", 0xC0, false, out spec),
            "lbracket" => Set("lbracket", 0xDB, false, out spec),
            "rbracket" => Set("rbracket", 0xDD, false, out spec),

            "f1" => Set("f1", 0x70, false, out spec),
            "f2" => Set("f2", 0x71, false, out spec),
            "f3" => Set("f3", 0x72, false, out spec),
            "f4" => Set("f4", 0x73, false, out spec),
            "f5" => Set("f5", 0x74, false, out spec),
            "f6" => Set("f6", 0x75, false, out spec),
            "f7" => Set("f7", 0x76, false, out spec),
            "f8" => Set("f8", 0x77, false, out spec),
            "f9" => Set("f9", 0x78, false, out spec),
            "f10" => Set("f10", 0x79, false, out spec),
            "f11" => Set("f11", 0x7A, false, out spec),
            "f12" => Set("f12", 0x7B, false, out spec),
            "f13" => Set("f13", 0x7C, false, out spec),
            "f14" => Set("f14", 0x7D, false, out spec),
            "f15" => Set("f15", 0x7E, false, out spec),
            "f16" => Set("f16", 0x7F, false, out spec),
            "f17" => Set("f17", 0x80, false, out spec),
            "f18" => Set("f18", 0x81, false, out spec),
            "f19" => Set("f19", 0x82, false, out spec),
            "f20" => Set("f20", 0x83, false, out spec),
            "f21" => Set("f21", 0x84, false, out spec),
            "f22" => Set("f22", 0x85, false, out spec),
            "f23" => Set("f23", 0x86, false, out spec),
            "f24" => Set("f24", 0x87, false, out spec),

            _ => false
        };

        static bool Set(string name, ushort vk, bool extended, out KeySpec s)
        {
            s = new KeySpec(name, vk, extended);
            return true;
        }
    }

    private static Task<T> RunOnStaAsync<T>(Func<T> work, CancellationToken ct)
    {
        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (ct.IsCancellationRequested)
        {
            tcs.TrySetCanceled(ct);
            return tcs.Task;
        }

        var thread = new Thread(() =>
        {
            try
            {
                tcs.TrySetResult(work());
            }
            catch (OperationCanceledException oce)
            {
                tcs.TrySetCanceled(oce.CancellationToken);
            }
            catch (Exception ex)
            {
                tcs.TrySetException(ex);
            }
        })
        {
            IsBackground = true,
            Name = "Skydive.ClipboardSta"
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return tcs.Task;
    }

    private delegate bool EnumWindowsCallback(nint hwnd, nint lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct LASTINPUTINFO
    {
        public uint cbSize;
        public uint dwTime;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct INPUT
    {
        public uint Type;
        public InputUnion Union;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct InputUnion
    {
        [FieldOffset(0)] public MOUSEINPUT Mouse;
        [FieldOffset(0)] public KEYBDINPUT Keyboard;
        [FieldOffset(0)] public HARDWAREINPUT Hardware;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MOUSEINPUT
    {
        public int Dx;
        public int Dy;
        public uint MouseData;
        public uint Flags;
        public uint Time;
        public nuint ExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KEYBDINPUT
    {
        public ushort VirtualKey;
        public ushort ScanCode;
        public uint Flags;
        public uint Time;
        public nuint ExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct HARDWAREINPUT
    {
        public uint Msg;
        public ushort ParamL;
        public ushort ParamH;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint cInputs, [MarshalAs(UnmanagedType.LPArray), In] INPUT[] pInputs, int cbSize);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int GetClassNameW(nint hWnd, System.Text.StringBuilder lpClassName, int nMaxCount);

    [DllImport("user32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern bool PostMessageW(nint hWnd, uint msg, nuint wParam, nint lParam);

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out NativePoint lpPoint);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int nIndex);

    [DllImport("user32.dll")]
    private static extern bool GetLastInputInfo(ref LASTINPUTINFO plii);

    [DllImport("user32.dll")]
    private static extern uint GetClipboardSequenceNumber();

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern uint MapVirtualKeyW(uint uCode, uint uMapType);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool EnumWindows(EnumWindowsCallback lpEnumFunc, nint lParam);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(nint hwnd);

    [DllImport("user32.dll")]
    private static extern bool IsIconic(nint hwnd);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(nint hwnd, int nCmdShow);

    [DllImport("user32.dll")]
    private static extern nint GetShellWindow();

    private const uint GA_ROOT = 2;

    private static bool IsExpectedForegroundTargetActive(nint expectedForegroundHwnd)
    {
        nint currentFg = GetForegroundWindow();
        nint currentRoot = currentFg != 0 ? GetAncestor(currentFg, GA_ROOT) : 0;
        return DesktopEnvironmentAdapter.IsForegroundMatchForSearchLauncher(expectedForegroundHwnd, currentFg, currentRoot);
    }

    [DllImport("user32.dll")]
    private static extern nint GetForegroundWindow();

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern nint GetAncestor(nint hwnd, uint gaFlags);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(nint hwnd);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern int GetWindowLongW(nint hwnd, int nIndex);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint hwnd, out int pid);

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(nint hwnd, int dwAttribute, out int pvAttribute, int cbAttribute);
}
