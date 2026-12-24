using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text.Json;
using Skydive.Core;

namespace Skydive.Windows;

public sealed class DesktopEnvironmentAdapter : IDesktopEnvironment, IDisposable
{
    private readonly bool _ownsServices;
    private int _disposed;

    public ExternalAppTracker AppTracker { get; }
    public ActionGate ActionGate { get; }
    public ScreenCaptureService CaptureService { get; }
    public DesktopActions Actions { get; }

    public DesktopEnvironmentAdapter()
    {
        AppTracker = new ExternalAppTracker();
        ActionGate = new ActionGate();
        CaptureService = new ScreenCaptureService(ActionGate, AppTracker);
        Actions = new DesktopActions(ActionGate, AppTracker);
        _ownsServices = true;
    }

    public DesktopEnvironmentAdapter(
        ScreenCaptureService captureService,
        DesktopActions actions,
        ActionGate actionGate,
        ExternalAppTracker appTracker,
        bool ownsServices = false)
    {
        CaptureService = captureService ?? throw new ArgumentNullException(nameof(captureService));
        Actions = actions ?? throw new ArgumentNullException(nameof(actions));
        ActionGate = actionGate ?? throw new ArgumentNullException(nameof(actionGate));
        AppTracker = appTracker ?? throw new ArgumentNullException(nameof(appTracker));
        _ownsServices = ownsServices;
    }

    private readonly SemaphoreSlim _inspectGate = new(1, 1);

    public string ActiveAppName => AppTracker.GetCurrentForegroundInfo().App;

    public string ActiveWindowTitle => AppTracker.GetCurrentForegroundInfo().Title;

    public int ActiveExternalProcessId => AppTracker.GetActiveExternalAppPid() ?? 0;

    public bool IsForegroundSelf => AppTracker.IsSelfForeground();

    public IReadOnlyList<string> HeldInputs => Actions.HeldInputs;

    /// <summary>Optional deterministic override for Windows Search launcher visibility tests (PR #32 Issue #29).</summary>
    public Func<bool>? SearchLauncherVisibleOverride { get; set; }

    public CursorSpeedPreset CursorSpeed
    {
        get => Actions.SpeedPreset;
        set => Actions.SpeedPreset = value;
    }

    public nint? TargetMonitorHandle
    {
        get => CaptureService.TargetMonitorHandle;
        set => CaptureService.TargetMonitorHandle = value;
    }

    public Func<PixelRect?>? ComposerBoundsProvider { get; set; }

    public PixelRect? GetComposerExclusionRect() => ComposerBoundsProvider?.Invoke();

    public string? DescribeMultiDisplayTopology() =>
        ScreenCaptureService.DescribeMultiDisplayTopology(CaptureService.TargetMonitorHandle);

    public bool? CheckSearchLauncherVisible() =>
        SearchLauncherVisibleOverride is not null
            ? SearchLauncherVisibleOverride()
            : IsWindowsSearchOverlayVisibleLive();

    public StreamThumbnailSample? GetLatestStreamThumbnail() =>
        CaptureService.GetLatestStreamThumbnailSample(CaptureService.TargetMonitorHandle);

    public uint GetLastInputTick() => Actions.GetLastInputTick();

    public Task<bool> RestoreExternalFocusAsync(CancellationToken ct) =>
        AppTracker.RestoreExternalFocusAsync(ct);

    public Task<CapturedFrame> CaptureScreenAsync(bool highDetail, PixelRect? roiOnFullImage, CancellationToken ct) =>
        CaptureService.CaptureScreenAsync(highDetail, roiOnFullImage, ct);

    public Task<(CapturedFrame Frame, bool Changed, bool Settled)> WaitForSettleAsync(
        CapturedFrame baseline,
        int maxWaitMs,
        CancellationToken ct) =>
        CaptureService.WaitForSettleAsync(baseline, maxWaitMs, ct);

    public Task<(CapturedFrame Frame, bool Changed, bool Settled)> WaitForEarlyExitAsync(
        CapturedFrame baseline,
        int waitMs,
        CancellationToken ct) =>
        CaptureService.WaitForEarlyExitAsync(baseline, waitMs, ct);

    public async Task<string> InspectFocusedUiAsync(CancellationToken ct)
    {
        if (!_inspectGate.Wait(0))
            return string.Empty;

        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromMilliseconds(120));
            return await Task.Run(() => ReadFocusedUiSummary(timeoutCts.Token), timeoutCts.Token)
                .WaitAsync(timeoutCts.Token)
                .ConfigureAwait(false);
        }
        catch
        {
            return string.Empty;
        }
        finally
        {
            _inspectGate.Release();
        }
    }

    private string ReadFocusedUiSummary(CancellationToken ct)
    {
        var fg = AppTracker.GetCurrentForegroundInfo();
        if (fg.Hwnd == 0 || fg.Pid == Environment.ProcessId || ActionGate.IsProcessForbidden(fg.App))
            return string.Empty;

        var sb = new System.Text.StringBuilder(512);
        sb.Append($"App: {fg.App} | Window: {fg.Title}");

        try
        {
            var focused = System.Windows.Automation.AutomationElement.FocusedElement;
            if (focused != null)
            {
                var cur = focused.Current;
                if (!cur.IsPassword && cur.ProcessId != Environment.ProcessId)
                {
                    string role = cur.ControlType?.ProgrammaticName?.Replace("ControlType.", "", StringComparison.Ordinal) ?? "Control";
                    string name = cur.Name ?? string.Empty;
                    if (name.Length > 60) name = name[..60];
                    var rect = cur.BoundingRectangle;
                    sb.AppendLine();
                    sb.Append($"Focused: {role} \"{name}\"");
                    if (!rect.IsEmpty && double.IsFinite(rect.X) && double.IsFinite(rect.Y))
                        sb.Append($" @({(int)rect.X},{(int)rect.Y},{(int)rect.Width}x{(int)rect.Height})");
                }
            }

            var root = System.Windows.Automation.AutomationElement.FromHandle(fg.Hwnd);
            if (root != null)
            {
                var walker = System.Windows.Automation.TreeWalker.ControlViewWalker;
                var items = new List<string>(24);
                int visited = 0;
                WalkControls(root, walker, items, ref visited, 0, ct);
                if (items.Count > 0)
                {
                    sb.AppendLine();
                    sb.Append("Controls: ").Append(string.Join(", ", items));
                }
            }
        }
        catch
        {
            // Return app/window header gracefully if UIA provider times out.
        }

        return sb.ToString();
    }

    private static void WalkControls(
        System.Windows.Automation.AutomationElement node,
        System.Windows.Automation.TreeWalker walker,
        List<string> items,
        ref int visited,
        int depth,
        CancellationToken ct)
    {
        if (ct.IsCancellationRequested || visited >= 120 || items.Count >= 24 || depth > 8)
            return;

        visited++;
        try
        {
            var cur = node.Current;
            if (cur.IsPassword || cur.IsOffscreen || !cur.IsEnabled)
                return;

            var type = cur.ControlType;
            bool interesting =
                type == System.Windows.Automation.ControlType.Button ||
                type == System.Windows.Automation.ControlType.Edit ||
                type == System.Windows.Automation.ControlType.TabItem ||
                type == System.Windows.Automation.ControlType.MenuItem ||
                type == System.Windows.Automation.ControlType.CheckBox ||
                type == System.Windows.Automation.ControlType.ComboBox ||
                type == System.Windows.Automation.ControlType.Hyperlink ||
                type == System.Windows.Automation.ControlType.ListItem;

            if (interesting && !string.IsNullOrWhiteSpace(cur.Name))
            {
                string role = type.ProgrammaticName.Replace("ControlType.", "", StringComparison.Ordinal);
                string name = cur.Name.Length > 32 ? cur.Name[..32] : cur.Name;
                var r = cur.BoundingRectangle;
                if (!r.IsEmpty && double.IsFinite(r.X) && double.IsFinite(r.Y) && r.Width > 0 && r.Height > 0)
                    items.Add($"{role} \"{name}\" @({(int)(r.X + r.Width / 2)},{(int)(r.Y + r.Height / 2)})");
            }

            var child = walker.GetFirstChild(node);
            while (child != null && visited < 120 && items.Count < 24 && !ct.IsCancellationRequested)
            {
                WalkControls(child, walker, items, ref visited, depth + 1, ct);
                child = walker.GetNextSibling(child);
            }
        }
        catch { }
    }

    public Task<int> ReleaseAllHeldInputsAsync() => Actions.ReleaseAllHeldInputsAsync();

    public Task<IReadOnlyList<WindowDescriptor>> ListWindowsAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(Actions.ListWindows());
    }

    public async Task<ToolExecutionResult> ExecuteDesktopActionAsync(
        WireCommand command,
        CapturedFrame activeFrame,
        DesktopPixel? anchoredPixel,
        (double X, double Y)? anchoredImagePoint,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(activeFrame);
        ct.ThrowIfCancellationRequested();

        try
        {
            switch (command.Action)
            {
                case MoveAction move:
                {
                    // Prefer live OS cursor ahead of stale cached anchor for relative moves in live mode (macOS 903fbb3).
                    (double X, double Y)? effectiveAnchor = anchoredImagePoint;
                    if ((move.RelativeX || move.RelativeY) && TryGetLiveCursorImagePoint(activeFrame, out var liveCursorImg))
                        effectiveAnchor = liveCursorImg;

                    if (!TryMapImagePointToDesktop(
                            activeFrame,
                            move.X,
                            move.Y,
                            move.RelativeX,
                            move.RelativeY,
                            move.Normalized,
                            effectiveAnchor,
                            out var pixel,
                            out var imgPoint,
                            out var errCode,
                            out var errMsg))
                    {
                        return ToolExecutionResult.Failure(errCode, errMsg);
                    }

                    var res = await Actions.MoveMouseAsync(pixel, move.Speed, ct).ConfigureAwait(false);
                    return res.Ok
                        ? res with { LandedPixel = pixel, LandedImagePoint = imgPoint }
                        : res;
                }

                case ClickAction click:
                {
                    DesktopPixel targetPixel;
                    (double X, double Y)? targetImgPoint = anchoredImagePoint;

                    if (anchoredPixel is { } existingPixel)
                    {
                        targetPixel = existingPixel;
                    }
                    else if (anchoredImagePoint is { } anchorImg)
                    {
                        if (!TryMapImagePointToDesktop(
                                activeFrame,
                                anchorImg.X,
                                anchorImg.Y,
                                relativeX: false,
                                relativeY: false,
                                normalized: false,
                                anchoredImagePoint: null,
                                out targetPixel,
                                out var resolvedImg,
                                out var errCode,
                                out var errMsg))
                        {
                            return ToolExecutionResult.Failure(errCode, errMsg);
                        }
                        targetImgPoint = resolvedImg;
                    }
                    else
                    {
                        return ToolExecutionResult.Failure(
                            "click.missing_anchor",
                            "Must move to a coordinate on the active frame before clicking.");
                    }

                    var res = await Actions.ClickAsync(targetPixel, click.Button, ct).ConfigureAwait(false);
                    return res.Ok
                        ? res with { LandedPixel = targetPixel, LandedImagePoint = targetImgPoint }
                        : res;
                }

                case HoldAction hold:
                {
                    DesktopPixel? targetPixel = null;
                    (double X, double Y)? targetImgPoint = anchoredImagePoint;

                    if (hold.X.HasValue && hold.Y.HasValue)
                    {
                        bool inferredNormalized =
                            !hold.RelativeX && !hold.RelativeY &&
                            IsImplicitNormalized(hold.X.Value, hold.Y.Value);

                        if (!TryMapImagePointToDesktop(
                                activeFrame,
                                hold.X.Value,
                                hold.Y.Value,
                                hold.RelativeX,
                                hold.RelativeY,
                                inferredNormalized,
                                anchoredImagePoint,
                                out var resolvedPixel,
                                out var resolvedImg,
                                out var errCode,
                                out var errMsg))
                        {
                            return ToolExecutionResult.Failure(errCode, errMsg);
                        }

                        targetPixel = resolvedPixel;
                        targetImgPoint = resolvedImg;
                    }
                    else if (IsMouseHoldTarget(hold.Target))
                    {
                        targetPixel = anchoredPixel;
                    }

                    var res = await Actions.HoldAsync(hold.Target, targetPixel, ct).ConfigureAwait(false);
                    if (!res.Ok)
                        return res;

                    return targetPixel.HasValue || IsMouseHoldTarget(hold.Target)
                        ? res with { LandedPixel = res.LandedPixel ?? targetPixel, LandedImagePoint = targetImgPoint }
                        : res;
                }

                case ReleaseAction:
                    return await Actions.ReleaseAsync(ct).ConfigureAwait(false);

                case TextAction text:
                    return await Actions.TypeTextAsync(text.Literal, ct).ConfigureAwait(false);

                case PressKeysAction press:
                    return await Actions.PressKeyAsync(press.Key, press.Repeat, ct).ConfigureAwait(false);

                case HotkeyAction hotkey:
                    return await Actions.HotkeyAsync(hotkey.Chord, ct).ConfigureAwait(false);

                case ScrollAction scroll:
                {
                    DesktopPixel? atPixel = anchoredPixel;
                    (double X, double Y)? atImgPoint = anchoredImagePoint;

                    if (scroll.AtX.HasValue && scroll.AtY.HasValue)
                    {
                        bool inferredNormalized = IsImplicitNormalized(scroll.AtX.Value, scroll.AtY.Value);
                        if (!TryMapImagePointToDesktop(
                                activeFrame,
                                scroll.AtX.Value,
                                scroll.AtY.Value,
                                relativeX: false,
                                relativeY: false,
                                normalized: inferredNormalized,
                                anchoredImagePoint,
                                out var resolvedPixel,
                                out var resolvedImg,
                                out var errCode,
                                out var errMsg))
                        {
                            return ToolExecutionResult.Failure(errCode, errMsg);
                        }

                        atPixel = resolvedPixel;
                        atImgPoint = resolvedImg;
                    }

                    var res = await Actions.ScrollAsync(scroll.Dy, scroll.Dx, atPixel, ct).ConfigureAwait(false);
                    return res.Ok && (scroll.AtX.HasValue || atPixel.HasValue)
                        ? res with { LandedPixel = res.LandedPixel ?? atPixel, LandedImagePoint = atImgPoint }
                        : res;
                }

                case OpenAppAction openApp:
                    return await Actions.OpenAppAsync(openApp.AppName, ct).ConfigureAwait(false);

                case OpenUrlAction openUrl:
                    return await Actions.OpenUrlAsync(openUrl.Url, ct).ConfigureAwait(false);

                case ListWindowsAction:
                {
                    var windows = Actions.ListWindows();
                    var summary = windows.Select((w, i) => new
                    {
                        index = i,
                        app = w.App,
                        title = w.Title,
                        minimized = w.IsMinimized,
                        foreground = w.IsForeground,
                        bounds = new { left = w.Bounds.Left, top = w.Bounds.Top, width = w.Bounds.Width, height = w.Bounds.Height }
                    });
                    return ToolExecutionResult.Success(
                        JsonSerializer.Serialize(new { ok = true, count = windows.Count, windows = summary }),
                        visualChange: false,
                        mutatesDesktop: false);
                }

                case FocusWindowAction focus:
                    return await Actions.FocusWindowAsync(focus.AppName, focus.TitleFilter, focus.Index, ct)
                        .ConfigureAwait(false);

                case ReadClipboardAction:
                    return await Actions.ReadClipboardAsync(ct).ConfigureAwait(false);

                case WriteClipboardAction writeClip:
                    return await Actions.WriteClipboardAsync(writeClip.Text, ct).ConfigureAwait(false);

                default:
                    return ToolExecutionResult.Failure(
                        "action.unsupported",
                        $"DesktopEnvironmentAdapter does not handle command '{command.ToolName}'.");
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        {
            return ToolExecutionResult.Failure("desktop.action_failed", ex.Message);
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        try
        {
            _ = Actions.ReleaseAllHeldInputsAsync().GetAwaiter().GetResult();
        }
        catch
        {
            // Best-effort cleanup of held inputs on shutdown.
        }

        if (_ownsServices)
        {
            CaptureService.Dispose();
            AppTracker.Dispose();
        }
    }

    internal static bool TryMapImagePointToDesktop(
        CapturedFrame frame,
        double x,
        double y,
        bool relativeX,
        bool relativeY,
        bool normalized,
        (double X, double Y)? anchoredImagePoint,
        out DesktopPixel desktopPixel,
        out (double X, double Y) resolvedImagePoint,
        out string errorCode,
        out string errorMessage)
    {
        desktopPixel = default;
        resolvedImagePoint = default;
        errorCode = string.Empty;
        errorMessage = string.Empty;

        if (!double.IsFinite(x) || !double.IsFinite(y))
        {
            errorCode = "coordinate.invalid";
            errorMessage = "Coordinates must be finite numbers.";
            return false;
        }

        if (frame.ImageWidth <= 0 || frame.ImageHeight <= 0 || !frame.DesktopBounds.IsValid)
        {
            errorCode = "frame.invalid";
            errorMessage = "Active frame has invalid dimensions or desktop bounds.";
            return false;
        }

        double imgX;
        double imgY;

        if (relativeX || relativeY)
        {
            if (anchoredImagePoint is not { } anchor)
            {
                errorCode = "coordinate.missing_anchor";
                errorMessage = "Relative coordinates require a previous move anchor on the active frame.";
                return false;
            }

            imgX = relativeX ? anchor.X + x : (normalized ? x * frame.ImageWidth : x);
            imgY = relativeY ? anchor.Y + y : (normalized ? y * frame.ImageHeight : y);
        }
        else if (normalized)
        {
            if (x < 0 || x > 1 || y < 0 || y > 1)
            {
                errorCode = "coordinate.out_of_bounds";
                errorMessage = $"Normalized coordinate ({x}, {y}) must be within [0, 1].";
                return false;
            }

            imgX = x * frame.ImageWidth;
            imgY = y * frame.ImageHeight;
        }
        else
        {
            imgX = x;
            imgY = y;
        }

        if (!double.IsFinite(imgX) || !double.IsFinite(imgY) ||
            imgX < 0 || imgX > frame.ImageWidth ||
            imgY < 0 || imgY > frame.ImageHeight)
        {
            errorCode = "coordinate.out_of_bounds";
            errorMessage = $"Image coordinate ({imgX:F1}, {imgY:F1}) is outside frame bounds ({frame.ImageWidth}x{frame.ImageHeight}).";
            return false;
        }

        double clampedX = imgX >= frame.ImageWidth ? Math.BitDecrement(frame.ImageWidth) : imgX;
        double clampedY = imgY >= frame.ImageHeight ? Math.BitDecrement(frame.ImageHeight) : imgY;

        if (frame.IsZoomed && frame.ZoomRegionInFullImage is { } roi && roi.IsValid)
        {
            int fullW = frame.EffectiveFullWidth;
            int fullH = frame.EffectiveFullHeight;
            double fullX = roi.Left + (clampedX / frame.ImageWidth) * roi.Width;
            double fullY = roi.Top + (clampedY / frame.ImageHeight) * roi.Height;

            if (fullX >= fullW && fullX <= fullW + 1e-6)
                fullX = Math.BitDecrement(fullW);
            if (fullY >= fullH && fullY <= fullH + 1e-6)
                fullY = Math.BitDecrement(fullH);

            var fullMap = new ScreenshotMap(
                fullW,
                fullH,
                frame.DesktopBounds.Left,
                frame.DesktopBounds.Top,
                frame.DesktopBounds.Width,
                frame.DesktopBounds.Height);

            if (!fullMap.TryMap(fullX, fullY, out desktopPixel))
            {
                errorCode = "coordinate.mapping_failed";
                errorMessage = $"Could not map zoomed coordinate ({clampedX:F1}, {clampedY:F1}) onto desktop.";
                return false;
            }
        }
        else
        {
            var map = frame.ToScreenshotMap();
            if (!map.TryMap(clampedX, clampedY, out desktopPixel))
            {
                errorCode = "coordinate.mapping_failed";
                errorMessage = $"Could not map image coordinate ({clampedX:F1}, {clampedY:F1}) onto desktop.";
                return false;
            }
        }

        resolvedImagePoint = (clampedX, clampedY);
        return true;
    }

    private static bool IsImplicitNormalized(double x, double y) =>
        x is >= 0 and <= 1 && y is >= 0 and <= 1 && ((x > 0 && x < 1) || (y > 0 && y < 1));

    private static bool IsMouseHoldTarget(string? target)
    {
        if (string.IsNullOrWhiteSpace(target))
            return false;

        return target.Trim().ToLowerInvariant() is "left" or "right" or "middle" or "primary" or "secondary" or "lmb" or "rmb" or "mmb";
    }

    internal static bool TryGetLiveCursorImagePoint(CapturedFrame frame, out (double X, double Y) imagePoint)
    {
        imagePoint = default;
        if (frame.ImageWidth <= 0 || frame.ImageHeight <= 0 || !frame.DesktopBounds.IsValid)
            return false;
        if (!GetCursorPos(out var pt))
            return false;
        return TryProjectDesktopPixelToImagePoint(frame, pt.X, pt.Y, out imagePoint);
    }

    internal static bool TryProjectDesktopPixelToImagePoint(
        CapturedFrame frame,
        int desktopX,
        int desktopY,
        out (double X, double Y) imagePoint)
    {
        imagePoint = default;
        var b = frame.DesktopBounds;
        if (frame.ImageWidth <= 0 || frame.ImageHeight <= 0 || !b.IsValid)
            return false;
        if (desktopX < b.Left || desktopX >= b.Right || desktopY < b.Top || desktopY >= b.Bottom)
            return false;

        double ix = (desktopX - b.Left) * (double)frame.ImageWidth / b.Width;
        double iy = (desktopY - b.Top) * (double)frame.ImageHeight / b.Height;
        imagePoint = (ix, iy);
        return true;
    }

    private static readonly HashSet<string> WindowsSearchLauncherProcessNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "SearchHost",
        "SearchApp",
        "SearchUI",
        "StartMenuExperienceHost"
    };

    /// <summary>
    /// Pure classifier for whether a top-level Windows window represents an actively open Windows Search /
    /// Start launcher overlay (equivalent to macOS PR #32 `isSpotlightWindowEntry`).
    /// Fails closed on cloaked, invisible, invalid, or tiny helper windows (&lt; 200x40).
    /// </summary>
    public static bool IsSearchLauncherWindowEntry(string? processName, bool isVisible, bool isCloaked, PixelRect bounds)
    {
        if (string.IsNullOrWhiteSpace(processName) || !isVisible || isCloaked)
            return false;
        if (!WindowsSearchLauncherProcessNames.Contains(processName.Trim()))
            return false;
        return bounds.IsValid && bounds.Width >= 200 && bounds.Height >= 40;
    }

    /// <summary>
    /// Queries live Win32 window state for an on-screen Windows Search / Start Menu overlay window.
    /// </summary>
    public static bool IsWindowsSearchOverlayVisibleLive()
    {
        nint fg = GetForegroundWindow();
        if (fg != 0 && CheckHwndIsSearchLauncher(fg))
            return true;

        bool found = false;
        _ = EnumWindows((hwnd, _) =>
        {
            if (CheckHwndIsSearchLauncher(hwnd))
            {
                found = true;
                return false;
            }
            return true;
        }, 0);
        return found;
    }

    private static bool CheckHwndIsSearchLauncher(nint hwnd)
    {
        if (hwnd == 0 || !IsWindowVisible(hwnd))
            return false;
        if (DwmGetWindowAttribute(hwnd, DWMWA_CLOAKED, out int cloaked, sizeof(int)) == 0 && cloaked != 0)
            return false;
        if (GetWindowThreadProcessId(hwnd, out int pid) == 0 || pid <= 0 || pid == Environment.ProcessId)
            return false;

        string procName = ExternalAppTracker.ResolveProcessName(pid);
        if (!WindowsSearchLauncherProcessNames.Contains(procName))
            return false;

        PixelRect bounds = ExternalAppTracker.GetWindowBounds(hwnd);
        return IsSearchLauncherWindowEntry(procName, isVisible: true, isCloaked: false, bounds);
    }

    private const int DWMWA_CLOAKED = 14;
    private delegate bool EnumWindowsCallback(nint hwnd, nint lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint
    {
        public int X;
        public int Y;
    }

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern bool GetCursorPos(out NativePoint lpPoint);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern nint GetForegroundWindow();

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern bool IsWindowVisible(nint hwnd);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern uint GetWindowThreadProcessId(nint hwnd, out int pid);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern bool EnumWindows(EnumWindowsCallback lpEnumFunc, nint lParam);

    [DllImport("dwmapi.dll", ExactSpelling = true)]
    private static extern int DwmGetWindowAttribute(nint hwnd, int dwAttribute, out int pvAttribute, int cbAttribute);
}
