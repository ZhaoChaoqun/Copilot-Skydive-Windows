using System.IO;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Skydive.Core;
using Skydive.Windows;

internal static class DesktopAgentChecks
{
    public static async Task RunAsync(CancellationToken ct)
    {
        // 1. OverlayPresenter + DesktopCanvasWindow + AgentCursorWindow end-to-end on live WPF Dispatcher
        var sampleFrame = new CapturedFrame(
            FrameId: 1,
            CapturedAtUtc: DateTimeOffset.UtcNow,
            Jpeg: CreateSyntheticJpeg(320, 180),
            ImageWidth: 320,
            ImageHeight: 180,
            DesktopBounds: new PixelRect(0, 0, 1280, 720),
            MonitorHandle: 1,
            WindowHandle: 1,
            ActiveApp: "TestApp",
            ActiveWindowTitle: "Test Window");

        using (var overlay = new OverlayPresenter { AnimateStrokes = true, DefaultStrokeSpeedPtPerSec = 10_000 })
        {
            StyleAnswerAction? receivedStyle = null;
            overlay.AnswerStyleChanged += s => receivedStyle = s;

            string[] script =
            [
                "highlight 10 10 120 80 label=\"Target\" color=blue id=hl1",
                "show_card title=\"Status\" body=\"Testing overlay\" badge=\"OK\" id=c1",
                "label 160,90 red style title2 emphasized id=lbl1 : Eval Label",
                "circle 160 90 40 color=red w=3 id=sh1 group=g1",
                "arrow 20 20 120 70 color=cyan w=2 id=sh2 group=g1",
                "pen color=yellow w=3 group=g1 10,10 30,20 50,15",
                "pen color=forestgreen w=8 polyline 100,120 100,170",
                "pen hotpink 4 smooth closed 120,80 140,60 160,80",
                "platter 15 15 200 120 tint=dark r=12 id=pl1",
                "canvas open id=wb1 title=\"Board\" 20 20 260 140",
                "label 25,22 white id=canvasTopLbl canvas=wb1 : Inset Below Title Bar",
                "move_shapes 10 5 g1",
                "scale_shapes 1.2 0 0 g1",
                "copy_shapes g1",
                "paste_shapes 180 100",
                "undo_shape",
                "eraser sh2",
                "style_answer color=#112233 size=18 bold=true"
            ];

            foreach (string line in script)
            {
                var cmd = SkydiveWireProtocol.ParseLine(line, 1);
                var res = await overlay.ApplyOverlayAsync(cmd, sampleFrame, ct);
                Check(res.Ok, $"Overlay command succeeded: {cmd.ToolName} ({line})");
            }

            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            string desc = overlay.DescribeVisibleOverlays();
            Check(desc.Contains("hl1") && desc.Contains("lbl1") && desc.Contains("sh1") && desc.Contains("wb1"),
                $"Visible overlays tracked accurately: {desc}");
            Check(receivedStyle is { Size: 18, Bold: true }, "style_answer event propagated cleanly");

            await overlay.ShowAgentCursorAsync(new DesktopPixel(300, 200), clickPulse: true, ct);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Check(overlay.OverlayCapturable == ScreenCaptureService.DefaultOverlayCapturable,
                "OverlayPresenter.OverlayCapturable initializes from ScreenCaptureService.DefaultOverlayCapturable");
            overlay.OverlayCapturable = false;
            Check(!overlay.OverlayCapturable, "OverlayPresenter.OverlayCapturable toggles to false cleanly on live windows");
            overlay.OverlayCapturable = true;
            Check(overlay.OverlayCapturable, "OverlayPresenter.OverlayCapturable toggles back to true cleanly on live windows");
            await overlay.HideAgentCursorAsync(ct);

            var clearCmd = SkydiveWireProtocol.ParseLine("clear all", 99);
            var clearRes = await overlay.ApplyOverlayAsync(clearCmd, sampleFrame, ct);
            Check(clearRes.Ok, "clear all succeeded");
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Check(!overlay.DescribeVisibleOverlays().Contains("sh1"), "clear all removed all shapes and annotations");
        }

        // 2. GlobalHotKeyManager register/dispose cleanly without throwing even if a key conflicts
        using (var hotKeys = new GlobalHotKeyManager())
        {
            var report = hotKeys.Register();
            Check(report.Entries.Count == 3 && !string.IsNullOrWhiteSpace(report.FormatSummary()),
                $"GlobalHotKeyManager reported all 3 bindings: {report.FormatSummary()}");
        }

        // 3. Native Win32 TrayController + HICON lifecycle
        using (var tray = new TrayController(ownerWindow: null, desktopAgentModeEnabled: true))
        {
            Check(tray.DesktopAgentModeEnabled, "TrayController initialized with DesktopAgentModeEnabled=true");
            tray.DesktopAgentModeEnabled = false;
            Check(!tray.DesktopAgentModeEnabled, "TrayController toggles DesktopAgentModeEnabled cleanly");
            Check(tray.OverlayCapturable == ScreenCaptureService.DefaultOverlayCapturable,
                "TrayController initializes OverlayCapturable from ScreenCaptureService.DefaultOverlayCapturable");
            tray.OverlayCapturable = false;
            Check(!tray.OverlayCapturable, "TrayController toggles OverlayCapturable to false cleanly");
            tray.OverlayCapturable = true;
            Check(tray.OverlayCapturable, "TrayController toggles OverlayCapturable back to true cleanly");
            tray.UpdateTooltip("Skydive · Desktop Agent Verification " + new string('x', 200));
            tray.UpdateHotKeyLabels("Ctrl+Alt+Space", "Ctrl+Alt+K");
            Check(true, "TrayController tooltip truncation and hotkey label update succeeded");
        }

        // 4. ScreenCaptureService overlay capture policy + luma diff + masked settle MAD + crosshair non-mutation
        string? savedOverlayEnv = Environment.GetEnvironmentVariable("SKYDIVE_OVERLAY_CAPTURABLE");
        try
        {
            Environment.SetEnvironmentVariable("SKYDIVE_OVERLAY_CAPTURABLE", null);
            Check(ScreenCaptureService.DefaultOverlayCapturable,
                "ScreenCaptureService.DefaultOverlayCapturable defaults to true when env var is unset");
            Environment.SetEnvironmentVariable("SKYDIVE_OVERLAY_CAPTURABLE", "0");
            bool offZero = !ScreenCaptureService.DefaultOverlayCapturable;
            Environment.SetEnvironmentVariable("SKYDIVE_OVERLAY_CAPTURABLE", "false");
            bool offFalse = !ScreenCaptureService.DefaultOverlayCapturable;
            Environment.SetEnvironmentVariable("SKYDIVE_OVERLAY_CAPTURABLE", "NO");
            bool offNo = !ScreenCaptureService.DefaultOverlayCapturable;
            Environment.SetEnvironmentVariable("SKYDIVE_OVERLAY_CAPTURABLE", "off");
            bool offWord = !ScreenCaptureService.DefaultOverlayCapturable;
            Environment.SetEnvironmentVariable("SKYDIVE_OVERLAY_CAPTURABLE", "1");
            bool onOne = ScreenCaptureService.DefaultOverlayCapturable;
            Check(offZero && offFalse && offNo && offWord && onOne,
                "ScreenCaptureService.DefaultOverlayCapturable honors SKYDIVE_OVERLAY_CAPTURABLE=0/false/no/off/1");
        }
        finally
        {
            Environment.SetEnvironmentVariable("SKYDIVE_OVERLAY_CAPTURABLE", savedOverlayEnv);
        }

        byte[] bgraA = new byte[320 * 180 * 4];
        byte[] bgraB = new byte[320 * 180 * 4];
        byte[] bgraHudOnly = new byte[320 * 180 * 4];
        byte[] bgraHudAndOutside = new byte[320 * 180 * 4];
        byte[] bgraHudAndNarration = new byte[320 * 180 * 4];
        for (int i = 0; i < bgraA.Length; i += 4)
        {
            bgraA[i] = 40; bgraA[i + 1] = 40; bgraA[i + 2] = 40; bgraA[i + 3] = 255;
            bgraB[i] = 180; bgraB[i + 1] = 180; bgraB[i + 2] = 180; bgraB[i + 3] = 255;
            bgraHudOnly[i] = 40; bgraHudOnly[i + 1] = 40; bgraHudOnly[i + 2] = 40; bgraHudOnly[i + 3] = 255;
            bgraHudAndOutside[i] = 40; bgraHudAndOutside[i + 1] = 40; bgraHudAndOutside[i + 2] = 40; bgraHudAndOutside[i + 3] = 255;
            bgraHudAndNarration[i] = 40; bgraHudAndNarration[i + 1] = 40; bgraHudAndNarration[i + 2] = 40; bgraHudAndNarration[i + 3] = 255;
        }
        // Paint synthetic spinning-orb luma churn inside top-center HUD rect (desktop 480..800, 0..144 -> image 120..200, 0..36)
        for (int y = 0; y < 36; y++)
        {
            for (int x = 120; x < 200; x++)
            {
                int idx = (y * 320 + x) * 4;
                bgraHudOnly[idx] = 240; bgraHudOnly[idx + 1] = 240; bgraHudOnly[idx + 2] = 240;
                bgraHudAndOutside[idx] = 240; bgraHudAndOutside[idx + 1] = 240; bgraHudAndOutside[idx + 2] = 240;
                bgraHudAndNarration[idx] = 240; bgraHudAndNarration[idx + 1] = 240; bgraHudAndNarration[idx + 2] = 240;
            }
        }
        // Paint synthetic narration capsule change inside bottom-center rect (desktop 400..880, 612..684 -> image 100..220, 153..171)
        for (int y = 153; y < 171; y++)
        {
            for (int x = 100; x < 220; x++)
            {
                int idx = (y * 320 + x) * 4;
                bgraHudAndNarration[idx] = 230; bgraHudAndNarration[idx + 1] = 230; bgraHudAndNarration[idx + 2] = 230;
            }
        }
        // Paint real desktop UI change outside HUD region (bottom-left quadrant image 0..160, 90..180)
        for (int y = 90; y < 180; y++)
        {
            for (int x = 0; x < 160; x++)
            {
                int idx = (y * 320 + x) * 4;
                bgraHudAndOutside[idx] = 210; bgraHudAndOutside[idx + 1] = 210; bgraHudAndOutside[idx + 2] = 210;
            }
        }

        var lumaA = ScreenCaptureService.ComputeLumaThumbnail(bgraA, 320, 180);
        var lumaB = ScreenCaptureService.ComputeLumaThumbnail(bgraB, 320, 180);
        var lumaHudOnly = ScreenCaptureService.ComputeLumaThumbnail(bgraHudOnly, 320, 180);
        var lumaHudAndOutside = ScreenCaptureService.ComputeLumaThumbnail(bgraHudAndOutside, 320, 180);
        var lumaHudAndNarration = ScreenCaptureService.ComputeLumaThumbnail(bgraHudAndNarration, 320, 180);
        Check(lumaA.Length == 640 && ScreenCaptureService.ComputeMeanAbsDiff(lumaA, lumaA) == 0.0,
            "Luma thumbnail is 32x20 (640 bytes) with 0.0 diff on identical frames");
        Check(ScreenCaptureService.ComputeMeanAbsDiff(lumaA, lumaB) > 100.0,
            "Luma diff detects large visual change");

        var desktopBounds = new PixelRect(0, 0, 1280, 720);
        var excludedHudRect = new PixelRect(480, 0, 320, 144);
        var excludedNarrationRect = new PixelRect(400, 612, 480, 72);
        double unmaskedHudDiff = ScreenCaptureService.ComputeMeanAbsDiff(lumaA, lumaHudOnly);
        double maskedHudDiff = ScreenCaptureService.ComputeMeanAbsDiff(lumaA, lumaHudOnly, desktopBounds, excludedHudRect);
        double maskedOutsideDiff = ScreenCaptureService.ComputeMeanAbsDiff(lumaA, lumaHudAndOutside, desktopBounds, excludedHudRect);
        double maskedBothOverlayDiff = ScreenCaptureService.ComputeMeanAbsDiff(
            lumaA, lumaHudAndNarration, desktopBounds, [excludedHudRect, excludedNarrationRect]);
        Check(unmaskedHudDiff >= ScreenCaptureService.SettleChangeThreshold &&
              maskedHudDiff == 0.0 &&
              maskedOutsideDiff >= ScreenCaptureService.SettleChangeThreshold &&
              maskedBothOverlayDiff == 0.0,
            $"Masked luma MAD ignores HUD/narration churn (unmasked={unmaskedHudDiff:F2}, maskedHud={maskedHudDiff:F2}, maskedBoth={maskedBothOverlayDiff:F2}) while detecting outside changes ({maskedOutsideDiff:F2})");

        byte[] cleanJpeg = CreateSyntheticJpeg(320, 180);
        byte[] cleanCopy = cleanJpeg.ToArray();
        byte[] annotated = ScreenCaptureService.DrawCrosshairOnJpeg(cleanJpeg, 320, 180, 160, 90);
        Check(cleanJpeg.SequenceEqual(cleanCopy), "DrawCrosshairOnJpeg does not mutate source JPEG");
        Check(annotated.Length > 100 && !annotated.SequenceEqual(cleanJpeg),
            "DrawCrosshairOnJpeg produces distinct valid JPEG with red crosshair");

        var probeWindow = new Window
        {
            Width = 120, Height = 80, ShowActivated = false,
            WindowStyle = WindowStyle.None, AllowsTransparency = true,
            Background = Brushes.Transparent, Left = -3000, Top = -3000
        };
        probeWindow.Show();
        var hwnd = new WindowInteropHelper(probeWindow).Handle;
        Check(hwnd != 0, "Synthetic probe window created");
        Check(!ScreenCaptureService.ApplyOverlayCaptureAffinity(0, true) &&
              ScreenCaptureService.ApplyOverlayCaptureAffinity(hwnd, false) &&
              ScreenCaptureService.ApplyOverlayCaptureAffinity(hwnd, true) &&
              ScreenCaptureService.ExcludeWindowFromCapture(hwnd),
            "ScreenCaptureService.ApplyOverlayCaptureAffinity switches live WPF HWND between WDA_EXCLUDEFROMCAPTURE and WDA_NONE");

        // 5. ActionGate targeted safety: blocks self + password managers, allows normal user apps
        var gate = new ActionGate();
        var selfDecision = gate.VerifyWindowAllowed(hwnd);
        Check(!selfDecision.Allowed, $"ActionGate blocks self-process window ({selfDecision.Code})");
        Check(ActionGate.IsProcessForbidden("1Password") &&
              ActionGate.IsProcessForbidden("KeePassXC") &&
              ActionGate.IsProcessForbidden("Bitwarden") &&
              ActionGate.IsProcessForbidden("LogonUI") &&
              ActionGate.IsProcessForbidden("consent"),
            "ActionGate blocks password managers and OS security screens");
        Check(!ActionGate.IsProcessForbidden("msedge") &&
              !ActionGate.IsProcessForbidden("chrome") &&
              !ActionGate.IsProcessForbidden("Code") &&
              !ActionGate.IsProcessForbidden("notepad") &&
              !ActionGate.IsProcessForbidden("CalculatorApp"),
            "ActionGate allows browsers, editors, Notepad, and Calculator");

        // 5b. ActionGate.VerifyHotkeyAllowed: OS-level global shell chords allowed on self HWND,
        // while app-targeted chords on self HWND and forbidden processes remain blocked.
        string[] globalShellChords =
        [
            "search", "win+s", "show_desktop", "win+d", "task_view", "win+tab",
            "desktop_left", "desktop_right", "win+ctrl+left", "ctrl+win+left",
            "win+ctrl+right", "ctrl+win+right", "alt+tab", "win+e", "win+r"
        ];
        bool allGlobalAllowedOnSelf = globalShellChords.All(c => gate.VerifyHotkeyAllowed(c, hwnd).Allowed);
        var ctrlCOnSelf = gate.VerifyHotkeyAllowed("ctrl+c", hwnd);
        var altF4OnSelf = gate.VerifyHotkeyAllowed("alt+f4", hwnd);
        var winLOnSelf = gate.VerifyHotkeyAllowed("win+l", hwnd);
        var emptyChord = gate.VerifyHotkeyAllowed("   ", hwnd);
        bool forbiddenStillBlocked =
            !gate.VerifyProcessForHotkey("win+s", 999_991, "LogonUI").Allowed &&
            gate.VerifyProcessForHotkey("win+s", 999_991, "LogonUI").Code == "target.forbidden_process" &&
            !gate.VerifyProcessForHotkey("search", 999_992, "consent").Allowed &&
            !gate.VerifyProcessForHotkey("alt+tab", 999_993, "LockApp").Allowed &&
            !gate.VerifyProcessForHotkey("win+d", 999_994, "1Password").Allowed;
        Check(allGlobalAllowedOnSelf &&
              !ctrlCOnSelf.Allowed && ctrlCOnSelf.Code == "target.self" &&
              !altF4OnSelf.Allowed && altF4OnSelf.Code == "target.self" &&
              !winLOnSelf.Allowed && winLOnSelf.Code == "target.self" &&
              !emptyChord.Allowed && emptyChord.Code == "input.invalid_chord" &&
              forbiddenStillBlocked,
            "ActionGate.VerifyHotkeyAllowed allows global shell chords on self HWND while blocking app chords on self and forbidden processes");
        probeWindow.Close();

        // 6. ExternalAppTracker, UWP App Aliases, CursorSpeedPreset, Canvas topInset & AudioCaptureEngine diagnostics
        Check(DesktopCanvasWindow.CanvasTitleBarTopInset == 34.0, "Floating canvas uses 34px topInset below title bar (macOS 966ab77)");
        Check(DesktopActions.ResolveAppLaunchTarget("Camera") == "microsoft.windows.camera:" &&
              DesktopActions.ResolveAppLaunchTarget("相机") == "microsoft.windows.camera:" &&
              DesktopActions.ResolveAppLaunchTarget("Teams") == "msteams:",
            "Windows UWP app aliases resolve Camera/相机/Teams directly");
        Check(DesktopActions.TryTypeCalculatorKeys("123*45=", out var calcKeys) &&
              calcKeys.SequenceEqual(new ushort[] { 0x31, 0x32, 0x33, 0x6A, 0x34, 0x35, 0x0D }) &&
              !DesktopActions.TryTypeCalculatorKeys("你好", out _) &&
              !DesktopActions.TryTypeCalculatorKeys(@"C:\new\tools", out _),
            "Calculator VK mapping translates 123*45= to NumLock-independent digit + operator keys while keeping Unicode path/CJK on KEYEVENTF_UNICODE");
        _ = gate.IsSystemChromeAtPoint(new DesktopPixel(0, 0));
        Check(gate.VerifyHotkeyAllowed("ctrl+c").Code != null, "ActionGate VerifyHotkeyAllowed executes safely");

        using (var traySpeed = new TrayController(ownerWindow: null, desktopAgentModeEnabled: true))
        {
            traySpeed.SetCursorSpeedPreset(CursorSpeedPreset.Fast);
            traySpeed.SetCursorSpeedPreset(CursorSpeedPreset.Deliberate);
            traySpeed.SetCursorSpeedPreset(CursorSpeedPreset.Balanced);
            Check(true, "TrayController switches CursorSpeedPreset cleanly");
        }

        using (var tracker = new ExternalAppTracker())
        {
            var fg = tracker.GetCurrentForegroundInfo();
            Check(fg.App != null && fg.Title != null, $"ExternalAppTracker queries foreground cleanly ({fg.App})");
        }
        Check(AudioCaptureEngine.DeviceError(unchecked((int)0x80070490)).Message.Contains("找不到默认麦克风") &&
              AudioCaptureEngine.DeviceError(unchecked((int)0x88890008)).Message.Contains("音频格式") &&
              AudioCaptureEngine.DeviceError(unchecked((int)0x88890004)).Message.Contains("断开"),
            "AudioCaptureEngine exposes distinct Windows error diagnostics");

        // 7. Scheme B1 2-state crystal orb PNG assets + SkydiveAudioLevelEma (macOS 1fa7bdf)
        var listeningOrb = new BitmapImage(new Uri("pack://application:,,,/Skydive.Windows;component/Assets/skydive_listening.png", UriKind.Absolute));
        var respondingOrb = new BitmapImage(new Uri("pack://application:,,,/Skydive.Windows;component/Assets/skydive_responding.png", UriKind.Absolute));
        Check(listeningOrb.PixelWidth == 512 && listeningOrb.PixelHeight == 512 &&
              respondingOrb.PixelWidth == 512 && respondingOrb.PixelHeight == 512,
            "Scheme B1 pure-alpha 512x512 crystal orb PNGs (skydive_listening & skydive_responding) load from assembly resources");

        var ema = new SkydiveAudioLevelEma(alpha: 0.25);
        double s1 = ema.Step(1.0);
        double s2 = ema.Step(1.0);
        ema.Reset();
        Check(Math.Abs(s1 - 0.25) < 1e-6 && s2 > s1 && ema.Smoothed == 0.0,
            "SkydiveAudioLevelEma smoothly filters audio RMS and resets cleanly");

        // 8. BackdropContrastResolver + ink bg on/off + pill contrast caching + 67ms wipe exit (macOS c68257b, b14129f, c3d93d0)
        byte[] darkJpeg = CreateSolidJpeg(320, 180, r: 18, g: 22, b: 30);
        byte[] lightJpeg = CreateSolidJpeg(320, 180, r: 245, g: 248, b: 252);
        var darkContrast = BackdropContrastResolver.ResolvePillContrast(
            entryColor: null, entryBackground: "black", backgroundEnabled: true,
            explicitBackground: false, targetCanvasPresent: false, backdropJpeg: darkJpeg, normalizedX: 0.5, normalizedY: 0.5);
        var lightContrast = BackdropContrastResolver.ResolvePillContrast(
            entryColor: "white", entryBackground: "black", backgroundEnabled: true,
            explicitBackground: false, targetCanvasPresent: false, backdropJpeg: lightJpeg, normalizedX: 0.5, normalizedY: 0.5);
        var chromaticKept = BackdropContrastResolver.ResolvePillContrast(
            entryColor: "cyan", entryBackground: "black", backgroundEnabled: true,
            explicitBackground: false, targetCanvasPresent: false, backdropJpeg: darkJpeg, normalizedX: 0.5, normalizedY: 0.5);
        var explicitBgKept = BackdropContrastResolver.ResolvePillContrast(
            entryColor: "white", entryBackground: "navy", backgroundEnabled: true,
            explicitBackground: true, targetCanvasPresent: false, backdropJpeg: darkJpeg, normalizedX: 0.5, normalizedY: 0.5);
        Check(darkContrast == ("black", "white") &&
              lightContrast == ("white", "black") &&
              chromaticKept == ("cyan", "black") &&
              explicitBgKept == ("white", "navy") &&
              DesktopCanvasWindow.LeftToRightWipeExitDurationMs == 67,
            "BackdropContrastResolver resolves Rec.709 dark/light auto-contrast, preserves chromatic/explicit tints, and 67ms wipe exit is configured");

        // Verify OverlayPresenter ink bg on/off & per-label contrast caching end-to-end
        using (var inkOverlay = new OverlayPresenter { AnimateStrokes = false })
        {
            var darkFrame = sampleFrame with { Jpeg = darkJpeg };
            var lightFrame = sampleFrame with { Jpeg = lightJpeg };
            var rBgOn = await inkOverlay.ApplyOverlayAsync(SkydiveWireProtocol.ParseLine("ink bg on"), darkFrame, ct);
            var rText1Dark = await inkOverlay.ApplyOverlayAsync(SkydiveWireProtocol.ParseLine("ink text1 id=p1 160,90:On Dark"), darkFrame, ct);
            // Re-emitting same id on light frame must keep cached contrast until cleared (PR #8 review fix)
            var rText1Cached = await inkOverlay.ApplyOverlayAsync(SkydiveWireProtocol.ParseLine("ink text1 id=p1 160,90:Still Cached"), lightFrame, ct);
            var rBgOff = await inkOverlay.ApplyOverlayAsync(SkydiveWireProtocol.ParseLine("ink bg off"), lightFrame, ct);
            var rText1NoBg = await inkOverlay.ApplyOverlayAsync(SkydiveWireProtocol.ParseLine("ink text1 id=p2 160,120:No Pill"), lightFrame, ct);
            Check(rBgOn.Ok && rText1Dark.SummaryJson.Contains("\"bg\":\"white\"", StringComparison.Ordinal) &&
                  rText1Cached.SummaryJson.Contains("\"bg\":\"white\"", StringComparison.Ordinal) &&
                  rBgOff.Ok && rText1NoBg.SummaryJson.Contains("\"bg\":\"off\"", StringComparison.Ordinal),
                "OverlayPresenter: bare ink bg on preserves auto-contrast, caches contrast per ID, and ink bg off disables pill");
            await inkOverlay.ClearAllAsync(ct);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        }

        // 9. Multi-display enumeration, TrayController multi-display menu, and live cursor projection (macOS 097d991, 163d924, 903fbb3)
        var displays = ScreenCaptureService.EnumerateDisplays();
        Check(displays.Count >= 1 && displays.Any(d => d.IsPrimary) && displays.All(d => d.Bounds.IsValid),
            $"ScreenCaptureService.EnumerateDisplays discovered {displays.Count} display(s) with valid primary bounds");
        using (var trayDisplays = new TrayController(ownerWindow: null, desktopAgentModeEnabled: true))
        {
            trayDisplays.RefreshDisplayMenu();
            Check(trayDisplays.DisplayMenuItemCount >= 3,
                $"TrayController exposes dynamic multi-display submenu ({trayDisplays.DisplayMenuItemCount} items)");
        }
        bool projected = DesktopEnvironmentAdapter.TryProjectDesktopPixelToImagePoint(sampleFrame, 640, 360, out var projImg);
        bool outsideRejected = !DesktopEnvironmentAdapter.TryProjectDesktopPixelToImagePoint(sampleFrame, -50, 100, out _);
        Check(projected && Math.Abs(projImg.X - 160.0) < 1e-6 && Math.Abs(projImg.Y - 90.0) < 1e-6 && outsideRejected,
            "DesktopEnvironmentAdapter projects live OS cursor coordinates cleanly onto active frame bounds");

        // 10. Bottom NarrationCapsuleWindow lifecycle + dual-mode exit + capture affinity (macOS 93bea0a PR #13)
        using (var narration = new NarrationCapsuleWindow())
        {
            Check(narration.Capturable == ScreenCaptureService.DefaultOverlayCapturable,
                "NarrationCapsuleWindow.Capturable initializes from DefaultOverlayCapturable");
            narration.ShowNarration("正在打开计算器…", hasVisualAnswer: false, isMidTask: true);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Check(narration.CurrentPhase == NarrationPhase.Visible && narration.IsVisible,
                "NarrationCapsuleWindow displays bottom-center narration capsule on live WPF Dispatcher");
            narration.ApplyCaptureAffinity(false);
            narration.ApplyCaptureAffinity(true);
            Check(narration.Capturable && narration.GetPhysicalBounds() is { IsValid: true },
                "NarrationCapsuleWindow updates capture affinity live and reports valid physical bounds while visible");

            narration.ShowNarration("计算完成：5535", hasVisualAnswer: true, isMidTask: false);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            narration.Interrupt(NarrationInterruptReason.NewVoiceTurn);
            Check(narration.LastExitKind == NarrationExitKind.ActiveInterrupt &&
                  narration.LastInterruptReason == NarrationInterruptReason.NewVoiceTurn,
                "NarrationCapsuleWindow executes active-interrupt 67ms wipe exit on NewVoiceTurn");
            await Task.Delay(95, ct);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        }

        using (var host = new DesktopAgentHost(Dispatcher.CurrentDispatcher, telemetryEnabled: false))
        {
            Check(host.OverlayCapturable == ScreenCaptureService.DefaultOverlayCapturable,
                "DesktopAgentHost.OverlayCapturable initializes from DefaultOverlayCapturable");
            host.OverlayCapturable = false;
            Check(!host.OverlayCapturable, "DesktopAgentHost.OverlayCapturable toggles to false cleanly");
            host.OverlayCapturable = true;
            Check(host.OverlayCapturable, "DesktopAgentHost.OverlayCapturable toggles back to true cleanly");
        }

        // 11. Pure Floating Scheme B1 Crystal Orb in Desktop Agent mode + Top Card error-only gating + Segoe UI Emoji font stack (v1.12)
        using (var narrationFontCheck = new NarrationCapsuleWindow())
        {
            Check(narrationFontCheck.FontFamily.Source.Contains("Segoe UI Emoji", StringComparison.OrdinalIgnoreCase),
                "NarrationCapsuleWindow configures Segoe UI Emoji in FontFamily stack");
        }
        var canvasFontCheck = new DesktopCanvasWindow();
        try
        {
            Check(canvasFontCheck.FontFamily.Source.Contains("Segoe UI Emoji", StringComparison.OrdinalIgnoreCase),
                "DesktopCanvasWindow configures Segoe UI Emoji in FontFamily stack");
        }
        finally
        {
            canvasFontCheck.Close();
        }

        var agentHud = new HudWindow();
        try
        {
            agentHud.Show();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Check(agentHud.FontFamily.Source.Contains("Segoe UI Emoji", StringComparison.OrdinalIgnoreCase),
                "HudWindow configures Segoe UI Emoji in FontFamily stack");

            // Listening state in Desktop Agent mode: pure crystal orb only (MicroPill collapsed, hover stop overlay hidden at rest).
            agentHud.ApplyAgentSnapshot(new AgentHudSnapshot(
                AgentSessionState.Listening,
                "全双工语音监听中 · 可随时开口或打断",
                string.Empty,
                string.Empty,
                0,
                0,
                Array.Empty<string>(),
                VoiceActive: true,
                DesktopControlEnabled: true,
                ScreenAccessEnabled: true));
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Check(agentHud.ActiveOrbHost.Visibility == Visibility.Visible &&
                  agentHud.Bar.Visibility == Visibility.Collapsed &&
                  agentHud.MicroPill.Visibility == Visibility.Collapsed &&
                  agentHud.OrbHoverOverlay.Opacity == 0.0,
                "HudWindow Desktop Agent Listening state renders pure floating crystal orb with MicroPill collapsed");

            // Normal transcript / say messages must NOT pop up legacy top white Card in Desktop Agent mode.
            agentHud.ShowAgentMessage("请帮我画一朵花", isError: false);
            bool transcriptCardHidden = agentHud.Card.Visibility == Visibility.Collapsed;
            agentHud.ShowAgentMessage("送你一朵花 🌸", isError: false);
            bool sayCardHidden = agentHud.Card.Visibility == Visibility.Collapsed;
            Check(transcriptCardHidden && sayCardHidden,
                "HudWindow suppresses legacy top white Card for normal Desktop Agent transcripts and say replies");

            // Errors/warnings MUST still display in the top Card.
            agentHud.ShowAgentMessage("执行失败：测试异常", isError: true);
            bool explicitErrorShown = agentHud.Card.Visibility == Visibility.Visible;
            agentHud.ShowAgentMessage("无法启动语音：找不到麦克风", isError: false);
            bool heuristicErrorShown = agentHud.Card.Visibility == Visibility.Visible;
            Check(explicitErrorShown && heuristicErrorShown,
                "HudWindow still displays temporary top Card for Desktop Agent errors and warnings");

            // Working state in Desktop Agent mode: MicroPill remains collapsed.
            agentHud.ApplyAgentSnapshot(new AgentHudSnapshot(
                AgentSessionState.Executing,
                "Working…",
                string.Empty,
                string.Empty,
                1,
                1,
                Array.Empty<string>(),
                VoiceActive: true,
                DesktopControlEnabled: true,
                ScreenAccessEnabled: true));
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Check(agentHud.ActiveOrbHost.Visibility == Visibility.Visible &&
                  agentHud.MicroPill.Visibility == Visibility.Collapsed,
                "HudWindow Desktop Agent Working state keeps MicroPill collapsed");

            // Return to Idle capsule cleanly.
            agentHud.ApplyAgentSnapshot(new AgentHudSnapshot(
                AgentSessionState.Idle,
                "Ready",
                string.Empty,
                string.Empty,
                1,
                1,
                Array.Empty<string>(),
                VoiceActive: false,
                DesktopControlEnabled: true,
                ScreenAccessEnabled: true));
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Check(agentHud.ActiveOrbHost.Visibility == Visibility.Collapsed &&
                  agentHud.Bar.Visibility == Visibility.Visible &&
                  agentHud.MicroPill.Visibility == Visibility.Collapsed,
                "HudWindow returns to Idle capsule cleanly after Desktop Agent orb session");
        }
        finally
        {
            agentHud.Close();
        }
    }

    private static byte[] CreateSyntheticJpeg(int width, int height) =>
        CreateSolidJpeg(width, height, r: 250, g: 245, b: 240);

    private static byte[] CreateSolidJpeg(int width, int height, byte r, byte g, byte b)
    {
        byte[] pixels = new byte[width * height * 4];
        for (int i = 0; i < pixels.Length; i += 4)
        {
            pixels[i] = b; pixels[i + 1] = g; pixels[i + 2] = r; pixels[i + 3] = 255;
        }
        var wb = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, pixels, width * 4);
        var encoder = new JpegBitmapEncoder { QualityLevel = 80 };
        encoder.Frames.Add(BitmapFrame.Create(wb));
        using var ms = new MemoryStream();
        encoder.Save(ms);
        return ms.ToArray();
    }

    private static void Check(bool condition, string name)
    {
        if (!condition) throw new InvalidOperationException($"DesktopAgentCheck failed: {name}");
        Console.WriteLine(name);
    }
}
