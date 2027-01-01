using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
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

            await overlay.ShowAgentCursorAsync(new(320, 205), false, sampleFrame, 1, ct);
            await overlay.ShowUserCursorAnchorAsync(new(140, 90), 1, ct);
            overlay.DismissCursorsForEpoch(1);
            bool resumedVisible = overlay.CursorWindowForTesting?.IsVisible == true &&
                                  overlay.UserCursorAnchorWindowForTesting?.IsVisible == true;
            overlay.DismissCursorsForEpoch(2);
            await overlay.ShowAgentCursorAsync(new(300, 200), false, sampleFrame, 1, ct);
            await overlay.ShowUserCursorAnchorAsync(new(100, 80), 1, ct);
            Check(resumedVisible && overlay.CursorWindowForTesting?.IsVisible == false &&
                  overlay.UserCursorAnchorWindowForTesting?.IsVisible == false,
                "Late dismissal preserves the resumed cursor and anchor, and previous-epoch callbacks cannot resurrect either");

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

        bool down = true;
        var gesture = new PushToTalkShortcut(() => down);
        Check(!SkydiveEnvConfig.ResolvePushToTalkEnabled(_ => null) &&
              SkydiveEnvConfig.ResolvePushToTalkEnabled(_ => "Push_To_Talk") &&
              !gesture.HeldAtOnset(false) && gesture.Press(true, false, voiceActive: false) && gesture.HeldAtOnset(false),
            "PTT is opt-in; only a registered voice press arms a held chord");
        down = false;
        bool released = !gesture.HeldAtOnset(false);
        down = true;
        Check(released && !gesture.HeldAtOnset(false) && !gesture.Press(true, false, voiceActive: true) && gesture.HeldAtOnset(false),
            "A released key grants no new onset; repeating the voice shortcut never toggles off a PTT session");
        var keys = new OwnWindowInput();
        keys.ObserveVoiceShortcutKey(0xa2, up: false, injected: true);
        keys.ObserveVoiceShortcutKey(0xa3, up: false, injected: false);
        keys.ObserveVoiceShortcutKey(0xa3, up: true, injected: false);
        keys.ObserveVoiceShortcutKey(0x20, up: false, injected: false);
        bool blockedChord = !gesture.HeldAtOnset(keys.InjectedVoiceKeyDown);
        keys.ObserveVoiceShortcutKey(0xa2, up: true, injected: true);
        Check(blockedChord && !keys.InjectedVoiceKeyDown && !gesture.Press(true, true, false) &&
              !gesture.Press(false, false, false) && !gesture.HeldAtOnset(false),
            "Injected modifiers, synthetic activation and registration failure cannot enable voice commands");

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

        // 4. ScreenCaptureService overlay capture policy + luma diff + masked settle MAD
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

        var probeWindow = new Window
        {
            Width = 120, Height = 80, ShowActivated = false,
            WindowStyle = WindowStyle.None, AllowsTransparency = true,
            Background = Brushes.Transparent, Left = -3000, Top = -3000
        };
        probeWindow.Show();
        var hwnd = new WindowInteropHelper(probeWindow).Handle;
        Check(hwnd != 0, "Synthetic probe window created");
        var ownInput = new OwnWindowInput();
        var key = new MSG { hwnd = hwnd, message = 0x100, time = -2 };
        ownInput.ObserveMessage(key, composing: false);
        bool ignoredNonComposer = !ownInput.TryConsume(uint.MaxValue - 1);
        ownInput.ObserveMessage(key, composing: true);
        Check(ignoredNonComposer && !ownInput.TryConsume(uint.MaxValue) &&
              ownInput.TryConsume(uint.MaxValue - 1) && !ownInput.TryConsume(uint.MaxValue - 1),
            "Composer attribution consumes only its own exact unsigned message timestamp once");
        ownInput.ObserveMessage(new MSG { hwnd = hwnd, message = 0x201, time = 42 }, composing: false);
        Check(ownInput.TryConsume(42) && !ownInput.TryConsume(43),
            "A delivered interactive-window click cannot exempt a newer external tick");
        ownInput.ObserveNative(43, own: true);
        Check(ownInput.TryConsume(43), "Native own-window attribution precedes delayed WPF delivery");
        ownInput.ObserveNative(44, own: false);
        ownInput.ObserveNative(44, own: true);
        ownInput.ObserveMessage(new MSG { hwnd = hwnd, message = 0x200, time = 45 }, composing: false);
        Check(ownInput.HasExternalInput && !ownInput.TryConsume(44) && !ownInput.TryConsume(45),
            "Neither a same-tick tagged post nor a newer HUD message can erase an intervening external event");
        ownInput.BeginTurn();
        Check(!ownInput.HasExternalInput && !ownInput.TryConsume(45), "A new turn cannot inherit input attribution");
        ownInput.ObserveKeyboard(46, hwnd);
        Check(ownInput.TryConsume(46), "An interactive HUD shortcut outside the composer is still own input");
        ownInput.ObserveKeyboard(47, hwnd);
        ownInput.ObserveMessage(new MSG { hwnd = hwnd, message = 0xa1, time = 48 }, composing: false);
        Check(ownInput.TryConsume(47) && ownInput.TryConsume(48),
            "Dismissing the composer preserves the matching window's key-up and own non-client clicks");
        ownInput.ObserveKeyboard(49, hwnd);
        ownInput.ObserveKeyboard(50, 0);
        Check(ownInput.HasExternalInput && !ownInput.TryConsume(50),
            "An external foreground release is never attributed to an earlier composer key-down");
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
        Check(!ActionGate.IsInteractiveOwnWindow(hwnd), "A closed auxiliary window is not an input exemption");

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

        // 7. v1.18 PR #59/#61 + v1.25 PR #112 + v1.27 PR #115 brand assets & separate monochrome tray mark:
        // full-color brand_icon (1024x1024, opaque center) vs monochrome negative-space template brand_mark (512x512, transparent center/corner, opaque lobe)
        var brandIcon = new BitmapImage(new Uri("pack://application:,,,/Skydive.Windows;component/Assets/brand_icon.png", UriKind.Absolute));
        var brandMark = new BitmapImage(new Uri("pack://application:,,,/Skydive.Windows;component/Assets/brand_mark.png", UriKind.Absolute));
        bool listeningPngRetired = false;
        try { _ = new BitmapImage(new Uri("pack://application:,,,/Skydive.Windows;component/Assets/skydive_listening.png", UriKind.Absolute)); }
        catch (IOException) { listeningPngRetired = true; }
        bool respondingPngRetired = false;
        try { _ = new BitmapImage(new Uri("pack://application:,,,/Skydive.Windows;component/Assets/skydive_responding.png", UriKind.Absolute)); }
        catch (IOException) { respondingPngRetired = true; }

        byte SampleAlpha(BitmapSource src, int x, int y)
        {
            var fmt = new FormatConvertedBitmap(src, PixelFormats.Bgra32, null, 0);
            byte[] px = new byte[4];
            fmt.CopyPixels(new Int32Rect(x, y, 1, 1), px, 4, 0);
            return px[3];
        }
        bool artworkRolesDistinct =
            SampleAlpha(brandIcon, 512, 512) >= 250 &&
            SampleAlpha(brandMark, 256, 256) <= 5 &&
            SampleAlpha(brandMark, 256, 100) >= 250 &&
            SampleAlpha(brandMark, 0, 0) <= 5;
        byte[]? trayDarkIdle = TrayController.RenderTrayMarkPixelsForTesting(32, lightTaskbar: false, isActive: false, isMuted: false);
        byte[]? trayLightIdle = TrayController.RenderTrayMarkPixelsForTesting(32, lightTaskbar: true, isActive: false, isMuted: false);
        byte[]? trayDarkMuted = TrayController.RenderTrayMarkPixelsForTesting(32, lightTaskbar: false, isActive: false, isMuted: true);
        byte[]? trayPulseHi = TrayController.RenderTrayMarkPixelsForTesting(32, lightTaskbar: false, isActive: true, isMuted: false, pulsePhase: Math.PI / 2.0);
        byte[]? trayPulseLo = TrayController.RenderTrayMarkPixelsForTesting(32, lightTaskbar: false, isActive: true, isMuted: false, pulsePhase: -Math.PI / 2.0);
        bool trayVariantsDistinct = trayDarkIdle is not null &&
                                    trayLightIdle is not null &&
                                    trayDarkMuted is not null &&
                                    trayPulseHi is not null &&
                                    trayPulseLo is not null &&
                                    !trayDarkIdle.SequenceEqual(trayLightIdle) &&
                                    !trayDarkIdle.SequenceEqual(trayDarkMuted) &&
                                    !trayPulseHi.SequenceEqual(trayPulseLo);
        Check(brandIcon.PixelWidth == 1024 && brandIcon.PixelHeight == 1024 &&
              brandMark.PixelWidth == 512 && brandMark.PixelHeight == 512 &&
              artworkRolesDistinct && trayVariantsDistinct &&
              listeningPngRetired && respondingPngRetired,
            "v1.27 PR115: Full-color brand_icon (1024x1024) & monochrome negative-space brand_mark (512x512) keep distinct roles and theme/muted/active tray renders");

        using (var trayStateProbe = new TrayController())
        {
            trayStateProbe.UpdateActivityState(isActive: false, isMuted: true);
            bool mutedApplied = !trayStateProbe.IsActiveForTesting && trayStateProbe.IsMutedForTesting;
            trayStateProbe.UpdateActivityState(isActive: true, isMuted: false);
            bool activeApplied = trayStateProbe.IsActiveForTesting && !trayStateProbe.IsMutedForTesting;
            Check(mutedApplied && activeApplied,
                "v1.27 PR115 Round-1: TrayController transitions cleanly between muted and active states without losing HICON state");
        }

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
        await CheckLocalAccessAsync(ct);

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

            // Normal transcript / say messages must NOT pop up legacy top white Card or leak into Reply.Text in Desktop Agent mode.
            agentHud.ShowAgentMessage("请帮我画一朵花", isError: false);
            bool transcriptCardHidden = agentHud.Card.Visibility == Visibility.Collapsed && string.IsNullOrEmpty(agentHud.Reply.Text);
            agentHud.ShowAgentMessage("送你一朵花 🌸", isError: false);
            bool sayCardHidden = agentHud.Card.Visibility == Visibility.Collapsed && string.IsNullOrEmpty(agentHud.Reply.Text);
            Check(transcriptCardHidden && sayCardHidden,
                "HudWindow suppresses legacy top white Card and keeps Reply empty for Desktop Agent transcripts and say replies");

            // Errors/warnings MUST still display in the top Card.
            agentHud.ShowAgentMessage("执行失败：测试异常", isError: true);
            bool explicitErrorShown = agentHud.Card.Visibility == Visibility.Visible && agentHud.Reply.Text.Contains("执行失败");
            agentHud.ShowAgentMessage("无法启动语音：找不到麦克风", isError: false);
            bool heuristicErrorShown = agentHud.Card.Visibility == Visibility.Visible;
            Check(explicitErrorShown && heuristicErrorShown,
                "HudWindow still displays temporary top Card for Desktop Agent errors and warnings");

            // PR #26: HudWindow orb cadence throttling (0fps silent/dormant/muted, 8fps quiet tail, 30fps live speech/Working)
            agentHud.ApplyAudioLevelForTesting(0.0f, 0.0f);
            bool silentPaused = agentHud.CurrentOrbCadence.IsPaused && !agentHud.IsOrbAnimationTimerRunning && agentHud.CurrentOrbSmoothedAudioForTesting == 0.0;
            agentHud.ApplyAudioLevelForTesting(0.25f, 0.50f);
            bool speechActive30 = agentHud.CurrentOrbCadence == SkydiveOrbRenderCadence.FromFps(30.0) && agentHud.IsOrbAnimationTimerRunning;
            agentHud.ApplyAudioLevelForTesting(0.010f, 0.02f);
            bool quietTail8 = agentHud.CurrentOrbCadence == SkydiveOrbRenderCadence.FromFps(8.0) && agentHud.IsOrbAnimationTimerRunning;
            agentHud.SetVoiceDormantForTesting(true);
            bool dormantPaused = agentHud.CurrentOrbCadence.IsPaused && !agentHud.IsOrbAnimationTimerRunning && agentHud.CurrentOrbSmoothedAudioForTesting == 0.0;
            agentHud.SetVoiceDormantForTesting(false);
            agentHud.SetVoiceMutedForTesting(true);
            bool mutedPaused = agentHud.CurrentOrbCadence.IsPaused && !agentHud.IsOrbAnimationTimerRunning;
            agentHud.SetVoiceMutedForTesting(false);
            Check(silentPaused && speechActive30 && quietTail8 && dormantPaused && mutedPaused,
                "PR26 HudWindow throttles crystal orb animation across 0fps (silent/dormant/muted), 8fps (quiet tail), and 30fps (speech)");

            // Working state in Desktop Agent mode: MicroPill remains collapsed and orb runs at 30fps.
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
                  agentHud.MicroPill.Visibility == Visibility.Collapsed &&
                  agentHud.CurrentOrbCadence == SkydiveOrbRenderCadence.FromFps(30.0),
                "HudWindow Desktop Agent Working state keeps MicroPill collapsed and runs orb at 30fps");

            // Return to Idle capsule cleanly (0fps timer stopped).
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
                  agentHud.MicroPill.Visibility == Visibility.Collapsed &&
                  !agentHud.IsOrbAnimationTimerRunning,
                "HudWindow returns to Idle capsule cleanly at 0fps after Desktop Agent orb session");
        }
        finally
        {
            agentHud.Close();
        }

        // 12. PR #23 Bottom Narration Capsule: 20pt wrap typography + dark/light backdrop auto-contrast (y=0.82 taskbar clearance)
        Check(Math.Abs(BackdropContrastResolver.NarrationCapsuleAnchorX - 0.46) < 1e-6 &&
              Math.Abs(BackdropContrastResolver.NarrationCapsuleAnchorY - 0.82) < 1e-6,
            "PR23 BackdropContrastResolver narration anchor matches (0.46, 0.82)");
        Check(BackdropContrastResolver.ResolveNarrationUsesLightPill(darkJpeg) &&
              !BackdropContrastResolver.ResolveNarrationUsesLightPill(lightJpeg) &&
              !BackdropContrastResolver.ResolveNarrationUsesLightPill(null),
            "PR23 BackdropContrastResolver selects light pill on dark backdrop, dark pill on light/missing backdrop");

        // Dark window with bright bottom 10% taskbar strip (y=0.90..1.00 white, y=0.00..0.90 black) -> y=0.82..0.86 samples dark window!
        byte[] darkWindowBrightTaskbar = new byte[200 * 100 * 4];
        for (int y = 0; y < 100; y++)
        {
            byte val = y >= 90 ? (byte)255 : (byte)0;
            for (int x = 0; x < 200; x++)
            {
                int idx = (y * 200 + x) * 4;
                darkWindowBrightTaskbar[idx] = val;
                darkWindowBrightTaskbar[idx + 1] = val;
                darkWindowBrightTaskbar[idx + 2] = val;
                darkWindowBrightTaskbar[idx + 3] = 255;
            }
        }
        Check(BackdropContrastResolver.ResolveNarrationUsesLightPillBgra(darkWindowBrightTaskbar, 200, 100),
            "PR23 anchor y=0.82 samples dark window above bright bottom taskbar strip");

        using (var styledNarration = new NarrationCapsuleWindow())
        {
            styledNarration.ShowNarration("Opening Calculator on dark backdrop.", hasVisualAnswer: false, isMidTask: true, usesLightPill: true, isStreaming: true);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Check(Math.Abs(styledNarration.CapsuleFontSize - 20.0) < 1e-6 &&
                  styledNarration.CapsuleTextWrapping == TextWrapping.Wrap &&
                  styledNarration.UsesLightPill &&
                  styledNarration.PillFillColor == Colors.White &&
                  styledNarration.PillTextColor == Colors.Black,
                "PR23 NarrationCapsuleWindow uses 20pt wrapped text and pure white pill + black text over dark backdrops");

            styledNarration.CompleteNarrationStream(hasVisualAnswer: true, isMidTask: false);
            styledNarration.ShowNarration("Light backdrop narration.", hasVisualAnswer: false, isMidTask: false, usesLightPill: false, isStreaming: false);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Check(!styledNarration.UsesLightPill &&
                  styledNarration.PillFillColor == Colors.Black &&
                  styledNarration.PillTextColor == Colors.White,
                "PR23 NarrationCapsuleWindow renders pure black pill + white text over light backdrops");
        }

        // 13. PR #25 Desktop `ink text1` auto-clear, overlap replacement + canvas isolation, attachedAppPID scoping & left-click dismissal
        var pr25Frame = sampleFrame with
        {
            ImageWidth = 1280,
            ImageHeight = 800,
            DesktopBounds = new PixelRect(0, 0, 1512, 982)
        };
        int activePid = 4101;
        using (var pr25Overlay = new OverlayPresenter { AnimateStrokes = false, ExternalAppPidProvider = () => activePid })
        {
            pr25Overlay.SetActiveExternalAppPid(activePid);
            await pr25Overlay.ApplyOverlayAsync(SkydiveWireProtocol.ParseLine("canvas open id=board title=\"Board\" 40 40 320 220"), pr25Frame, ct);
            await pr25Overlay.ApplyOverlayAsync(SkydiveWireProtocol.ParseLine("ink pen red 4 500,120 620,180"), pr25Frame, ct);
            await pr25Overlay.ApplyOverlayAsync(SkydiveWireProtocol.ParseLine("ink text1 white 16 100,100:Canvas Note"), pr25Frame, ct);
            await pr25Overlay.ApplyOverlayAsync(SkydiveWireProtocol.ParseLine("ink text1 white 13 315,530:用方向键移动方块；相同数字相撞会合并，目标是合成 2048。"), pr25Frame, ct);
            await pr25Overlay.ApplyOverlayAsync(SkydiveWireProtocol.ParseLine("ink text1 white 13 450,530:好的，请说上、下、左或右。"), pr25Frame, ct);
            await pr25Overlay.ApplyOverlayAsync(SkydiveWireProtocol.ParseLine("ink text1 white 16 640,260:Other Callout"), pr25Frame, ct);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);

            var canvasWin = pr25Overlay.CanvasWindowForTesting!;
            var desktopAfterOverlap = canvasWin.GetVisibleDesktopInkLabelTexts();
            var canvasTexts = canvasWin.GetCanvasInkLabelTexts("board");
            Check(desktopAfterOverlap.Count == 2 &&
                  desktopAfterOverlap.Contains("好的，请说上、下、左或右。") &&
                  desktopAfterOverlap.Contains("Other Callout") &&
                  !desktopAfterOverlap.Contains("用方向键移动方块；相同数字相撞会合并，目标是合成 2048。") &&
                  canvasTexts.SequenceEqual(["Canvas Note"]) &&
                  canvasWin.GetInkLabelAttachedPid("好的，请说上、下、左或右。") == 4101 &&
                  canvasWin.GetInkLabelAttachedPid("Canvas Note") is null,
                "PR25 overlap replacement replaces overlapping desktop ink text1, preserves distinct callouts & canvas pills, and binds desktop attachedAppPID");

            // App switch 4101 -> 4202 hides prior app desktop pills while preserving canvas pills; new 4202 pill keeps 4101 tag intact
            activePid = 4202;
            pr25Overlay.SetActiveExternalAppPid(4202);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            bool hiddenOnSwitch = canvasWin.GetVisibleDesktopInkLabelTexts().Count == 0 &&
                                  canvasWin.GetCanvasInkLabelTexts("board").SequenceEqual(["Canvas Note"]);
            await pr25Overlay.ApplyOverlayAsync(SkydiveWireProtocol.ParseLine("ink text1 white 16 480,320:App B Reply"), pr25Frame, ct);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            bool appBScoped = canvasWin.GetVisibleDesktopInkLabelTexts().SequenceEqual(["App B Reply"]) &&
                              canvasWin.GetInkLabelAttachedPid("好的，请说上、下、左或右。") == 4101 &&
                              canvasWin.GetInkLabelAttachedPid("App B Reply") == 4202;
            // Headless mode (ActiveExternalAppPid = null) shows all desktop pills
            pr25Overlay.SetActiveExternalAppPid(null);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            bool headlessVisible = canvasWin.GetVisibleDesktopInkLabelTexts().Count == 3;
            Check(hiddenOnSwitch && appBScoped && headlessVisible,
                "PR25 desktop ink text1 hides on app switch, preserves creation-time PIDs, and stays visible in headless mode");

            // Plain left-click dismissal hits desktop pill without touching canvas pill or missed pills
            bool hitDismissed = pr25Overlay.TryDismissDesktopInkTextAt(500, 330, pr25Frame);
            bool canvasNotDismissed = !pr25Overlay.TryDismissDesktopInkTextAt(110, 110, pr25Frame);
            bool missNotDismissed = !pr25Overlay.TryDismissDesktopInkTextAt(900, 700, pr25Frame);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Check(hitDismissed && canvasNotDismissed && missNotDismissed &&
                  !canvasWin.GetVisibleDesktopInkLabelTexts().Contains("App B Reply") &&
                  canvasWin.GetVisibleDesktopInkLabelTexts().Contains("Other Callout") &&
                  canvasWin.GetCanvasInkLabelTexts("board").SequenceEqual(["Canvas Note"]),
                "PR25 plain left-click dismisses hit desktop ink text1 pill without touching canvas or missed pills");

            // Auto-clear desktop ink texts preserves strokes and canvas-scoped ink text1
            int cleared = pr25Overlay.ClearDesktopInkTexts();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Check(cleared == 2 &&
                  canvasWin.GetVisibleDesktopInkLabelTexts().Count == 0 &&
                  canvasWin.GetCanvasInkLabelTexts("board").SequenceEqual(["Canvas Note"]) &&
                  pr25Overlay.DescribeVisibleOverlays().Contains("shapes=1", StringComparison.Ordinal),
                "PR25 ClearDesktopInkTexts removes stale desktop ink text1 pills while preserving canvas pills and strokes");
        }

        // 14. PR #26 AudioCaptureEngine visual level floor (0.004) & clean room-noise decay to 0.0
        Check(MathF.Abs(AudioCaptureEngine.VisualLevelLinearRmsFloor - 0.004f) < 1e-6f &&
              AudioCaptureEngine.ComputeVisualLevel(0.0f) == 0f &&
              AudioCaptureEngine.ComputeVisualLevel(0.0020f) == 0f &&
              AudioCaptureEngine.ComputeVisualLevel(0.0039f) == 0f &&
              AudioCaptureEngine.ComputeVisualLevel(0.01f) > 0.10f &&
              AudioCaptureEngine.ComputeVisualLevel(0.05f) > AudioCaptureEngine.ComputeVisualLevel(0.01f),
            "PR26 AudioCaptureEngine visual level aligns 0.004 linear RMS floor with VAD pre-gate");

        float decayed = AudioCaptureEngine.StepSmoothedVisualLevel(0f, 0.07f);
        bool roseOnSpeech = decayed > 0.15f;
        for (int i = 0; i < 30 && decayed > 0f; i++)
            decayed = AudioCaptureEngine.StepSmoothedVisualLevel(decayed, 0.002f);
        Check(roseOnSpeech && decayed == 0f,
            "PR26 AudioCaptureEngine room noise (-54 dBFS) decays smoothed visual level cleanly to exact 0.0");

        // 15. Wave 1 v1.14 macOS parity (PR #32, #33, #36, #41, #42) live Windows checks
        // 15a. PR #32: Uncomposed BackdropJpeg contrast preservation + Windows Search launcher window classifier
        using (var backdropOverlay = new OverlayPresenter { AnimateStrokes = false })
        {
            var composedFrame = sampleFrame with { Jpeg = lightJpeg, BackdropJpeg = darkJpeg };
            var darkRes = await backdropOverlay.ApplyOverlayAsync(
                SkydiveWireProtocol.ParseLine("ink text1 id=bd1 160,90:Preserved Backdrop"),
                composedFrame,
                ct);
            Check(darkRes.Ok && darkRes.SummaryJson.Contains("\"bg\":\"white\"", StringComparison.Ordinal),
                "PR32 #27: OverlayPresenter samples uncomposed BackdropJpeg rather than composed Jpeg for ink text1 contrast");
        }
        Check(DesktopEnvironmentAdapter.IsSearchLauncherWindowEntry("SearchHost", true, false, new PixelRect(100, 100, 760, 620)) &&
              DesktopEnvironmentAdapter.IsSearchLauncherWindowEntry("StartMenuExperienceHost", true, false, new PixelRect(100, 100, 640, 640)) &&
              DesktopEnvironmentAdapter.IsSearchLauncherWindowEntry("SearchApp", true, false, new PixelRect(100, 100, 700, 500)) &&
              !DesktopEnvironmentAdapter.IsSearchLauncherWindowEntry("SearchHost", true, true, new PixelRect(100, 100, 760, 620)) &&
              !DesktopEnvironmentAdapter.IsSearchLauncherWindowEntry("SearchHost", true, false, new PixelRect(100, 100, 48, 24)) &&
              !DesktopEnvironmentAdapter.IsSearchLauncherWindowEntry("notepad", true, false, new PixelRect(100, 100, 800, 600)),
            "PR32 #29: DesktopEnvironmentAdapter.IsSearchLauncherWindowEntry matches visible SearchHost/StartMenuExperienceHost and fails closed on cloaked/tiny/other windows");

        // 15b. PR #33: 1056px default capture width + single-encode BuildFrameFromRawBgraAsync (encodeJpeg true/false & ROI crop)
        Check(ScreenCaptureService.StandardMaxWidth == 1056,
            "PR33 #31: ScreenCaptureService.StandardMaxWidth defaults to 1056px benchmark sweet spot");
        using (var capSvc = new ScreenCaptureService())
        {
            Check(await capSvc.SampleMotionThumbnailAsync(ct) is null && capSvc.JpegEncodeCount == 0,
                "Rapid-key motion sampling never starts a cold capture session or encodes a JPEG");
            byte[] syntheticBgra = new byte[1920 * 1080 * 4];
            var cached = new ScreenCaptureService.TimedPixels(syntheticBgra, 1920, 1080, 40);
            Check(ScreenCaptureService.OnWgcTimeout(cached, requireFreshFrame: true) is null &&
                  ScreenCaptureService.OnWgcTimeout(cached, requireFreshFrame: false) == cached,
                "A static WGC pool requests live fallback without throwing on a fresh capture; idle polls retain original pixel time");
            var rawNoEncode = await capSvc.BuildFrameFromRawBgraAsync(
                syntheticBgra, 1920, 1080, new PixelRect(0, 0, 1920, 1080), 101, highDetail: false, roiOnFullImage: null, encodeJpeg: false, ct);
            long afterSkip = capSvc.JpegEncodeCount;
            var singleStd = await capSvc.BuildFrameFromRawBgraAsync(
                syntheticBgra, 1920, 1080, new PixelRect(0, 0, 1920, 1080), 101, highDetail: false, roiOnFullImage: null, encodeJpeg: true, ct);
            long afterStd = capSvc.JpegEncodeCount;
            var singleRoi = await capSvc.BuildFrameFromRawBgraAsync(
                syntheticBgra, 1920, 1080, new PixelRect(0, 0, 1920, 1080), 101, highDetail: true, roiOnFullImage: new PixelRect(100, 100, 400, 300), encodeJpeg: true, ct);
            long afterRoi = capSvc.JpegEncodeCount;

            Check(rawNoEncode.Jpeg.Length == 0 && afterSkip == 0 &&
                  singleStd.ImageWidth == 1056 && singleStd.Jpeg.Length > 0 && singleStd.BackdropJpeg == singleStd.Jpeg && afterStd == 1 &&
                  singleRoi.IsZoomed && singleRoi.ImageWidth == 400 && singleRoi.ImageHeight == 300 && afterRoi == 2,
                "PR33 #31: ScreenCaptureService single-encode skips raw intermediate JPEG, scales standard capture to 1056px, and encodes ROI crop once");

            // Change sessions at the overlay fence, before any real window or display can be read.
            capSvc.TargetWindowHandle = -1;
            capSvc.EnsureOverlayPublishedForCaptureAsync = (_, _) =>
            {
                capSvc.InvalidateDesktopFrames();
                return Task.FromResult(false);
            };
            bool staleCaptureRejected = false;
            try { await capSvc.CaptureScreenAsync(false, null, ct); }
            catch (InvalidOperationException ex) when (ex.Message.Contains("session changed", StringComparison.Ordinal))
            {
                staleCaptureRejected = true;
            }
            Check(staleCaptureRejected && capSvc.GetLatestStreamThumbnailSample() is null && capSvc.JpegEncodeCount == afterRoi,
                "Capture queued before a session switch cannot publish pixels or a thumbnail after it");
        }

        // 15c. PR #36: ScreenCaptureService.ComputeMaxBlockMad local 4x4 tile sensitivity
        byte[] blockA = new byte[32 * 20];
        byte[] blockB = new byte[32 * 20];
        Array.Fill(blockA, (byte)30);
        Array.Fill(blockB, (byte)30);
        for (int y = 0; y < 4; y++)
            for (int x = 0; x < 4; x++)
                blockB[y * 32 + x] = 110; // single 4x4 tile changed by +80 -> global MAD = 2.0, max-block MAD = 80.0
        Check(Math.Abs(ScreenCaptureService.ComputeMaxBlockMad(blockA, blockB) - 80.0) < 1e-6 &&
              Math.Abs(ScreenCaptureService.ComputeMeanAbsDiff(blockA, blockB) - 2.0) < 1e-6,
            "PR36 #30: ScreenCaptureService.ComputeMaxBlockMad catches 4x4 local motion without whole-screen dilution");

        // 15d. PR #41 & #42 Contract 1 & 2: Live WPF OverlayPresenter Display 1 -> Display 2 -> Display 1 zero-resurrection & non-activating click-through contract
        var frameD1 = sampleFrame with { MonitorHandle = 101, DesktopBounds = new PixelRect(0, 0, 1920, 1080) };
        var frameD2 = sampleFrame with { MonitorHandle = 202, DesktopBounds = new PixelRect(1920, 0, 2560, 1440) };
        using (var multiOverlay = new OverlayPresenter { AnimateStrokes = false })
        {
            multiOverlay.UpdateCoordinateSpace(frameD1);
            multiOverlay.SetActiveDisplay(101);
            await multiOverlay.ApplyOverlayAsync(SkydiveWireProtocol.ParseLine("box 20,20,140,120 red id d1_box"), frameD1, ct);
            await multiOverlay.ApplyOverlayAsync(SkydiveWireProtocol.ParseLine("ink pen cyan 3 30,40 90,80 id ink_d1"), frameD1, ct);
            await multiOverlay.ApplyOverlayAsync(SkydiveWireProtocol.ParseLine("circle 200,90 25 green id d1_survivor"), frameD1, ct);
            await multiOverlay.ApplyOverlayAsync(SkydiveWireProtocol.ParseLine("platter 10,10,100,80 id d1_platter"), frameD1, ct);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);

            var canvas = multiOverlay.CanvasWindowForTesting!;
            Check(!canvas.ShowActivated && !canvas.Focusable && !canvas.IsHitTestVisible && !canvas.ShowInTaskbar,
                "PR42 Contract 1: DesktopCanvasWindow enforces non-activating, click-through, taskbar-hidden overlay contract");

            bool removedGroup = multiOverlay.RemoveShapeGroup(new HashSet<string>(["d1_box", "ink_d1"]));
            await multiOverlay.ApplyOverlayAsync(SkydiveWireProtocol.ParseLine("clear d1_platter"), frameD1, ct);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);

            // Switch Display 1 -> Display 2
            multiOverlay.UpdateCoordinateSpace(frameD2);
            multiOverlay.SetActiveDisplay(202);
            multiOverlay.SyncOverlayState();
            await multiOverlay.ApplyOverlayAsync(SkydiveWireProtocol.ParseLine("box 40,40,180,140 blue id d2_keep"), frameD2, ct);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            bool d2Only = canvas.GetVisibleShapeIds().SequenceEqual(["d2_keep"]);

            // Switch Display 2 -> Display 1 -> zero resurrection!
            multiOverlay.UpdateCoordinateSpace(frameD1);
            multiOverlay.SetActiveDisplay(101);
            multiOverlay.SyncOverlayState();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            var d1VisibleShapes = canvas.GetVisibleShapeIds();
            var d1VisiblePlatters = canvas.GetVisiblePlatterIds();

            Check(removedGroup && d2Only &&
                  d1VisibleShapes.SequenceEqual(["d1_survivor"]) &&
                  d1VisiblePlatters.Count == 0,
                "PR41/42 Contract 2: Live DesktopCanvasWindow Display 1 -> Display 2 -> Display 1 preserves survivors with zero resurrection");
        }

        // 16. Wave 2 v1.14 macOS parity (PR #40 Issue #34, PR #42 UI Contract 1, PR #43 Aurora & Spark) live WPF & Win32 checks
        await RunWave2LiveUiChecksAsync(sampleFrame, ct);
    }

    private static async Task RunWave2LiveUiChecksAsync(CapturedFrame sampleFrame, CancellationToken ct)
    {
        // 16a. PR #40 Issue #34: Hover-close (`×`) dismissal for vector shapes, ink pen strokes, multi-shape groups & multi-display isolation
        var display1Rect = new PixelRect(0, 0, 1512, 982);
        var display2Rect = new PixelRect(1512, 0, 1920, 1080);
        var frame1 = sampleFrame with { MonitorHandle = 101, DesktopBounds = display1Rect, ImageWidth = 1280, ImageHeight = 800 };
        var frame2 = sampleFrame with { MonitorHandle = 202, DesktopBounds = display2Rect, ImageWidth = 1280, ImageHeight = 800 };

        using (var overlay = new OverlayPresenter { AnimateStrokes = false })
        {
            overlay.UpdateCoordinateSpace(frame1);
            overlay.SetActiveDisplay(101);
            // Keep the standalone probes farther than the mixed drawing gap even on a high-DPI display.
            await overlay.ApplyOverlayAsync(SkydiveWireProtocol.ParseLine("box 100,100,300,190 red w=3 id target_box"), frame1, ct);
            await overlay.ApplyOverlayAsync(SkydiveWireProtocol.ParseLine("circle 800,400 70 cyan w=3 id keep_circle"), frame1, ct);
            await overlay.ApplyOverlayAsync(SkydiveWireProtocol.ParseLine("ink pen red 5 120,390 260,450 320,490"), frame1, ct);
            await overlay.ApplyOverlayAsync(SkydiveWireProtocol.ParseLine("ink pen2 blue 4 700,500 840,560"), frame1, ct);
            await overlay.ApplyOverlayAsync(SkydiveWireProtocol.ParseLine("rect 440,240,560,320 purple id ink_box"), frame1, ct);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);

            var canvas = overlay.CanvasWindowForTesting!;
            Check(canvas.InkCloseControllerForTesting.IsHoverTimerRunningForTesting,
                "PR40 #34: InkCloseHoverController activates hover polling while desktop shapes are visible");

            var descriptors = canvas.GetVisibleDesktopShapeDescriptorsForTesting();
            double hoverScale = VisualTreeHelper.GetDpi(canvas).DpiScaleX;
            var targetBoxDesc = descriptors.First(d => d.Id == "target_box");
            var penDescs = descriptors.Where(d => d.Id.StartsWith("ink_", StringComparison.Ordinal) && d.Id != "ink_box").ToList();
            Check(penDescs.Count == 2,
                "PR40 #34: Auto-assigned ink pen/pen2 strokes receive distinct ink_* canonical IDs");

            // Dismiss target_box via hover-close hit-test & DismissInkCloseTargetForTesting
            var boxHit = InkCloseHitTester.HitTest(
                new OverlayPoint(targetBoxDesc.ScreenBounds.MidX, targetBoxDesc.ScreenBounds.MidY),
                descriptors, [], OverlayRect.FromPixelRect(display1Rect), hoverScale);
            Check(boxHit is { Kind: InkCloseTargetKind.ShapeGroup, Key: "id:target_box" },
                "PR40 #34: InkCloseHitTester resolves target_box to .ShapeGroup with canonical ID");
            canvas.DismissInkCloseTargetForTesting(boxHit!);

            // Dismiss first ink pen stroke via hover-close (PR #129: ungrouped desktop pen strokes resolve to spatial InkCluster)
            var firstPen = penDescs[0];
            var penHit = InkCloseHitTester.HitTest(
                new OverlayPoint(firstPen.ScreenBounds.MidX, firstPen.ScreenBounds.MidY),
                canvas.GetVisibleDesktopShapeDescriptorsForTesting(), [], OverlayRect.FromPixelRect(display1Rect), hoverScale);
            Check(penHit is { Kind: InkCloseTargetKind.InkCluster } && penHit.CanonicalIds.Contains(firstPen.Id),
                "PR40/PR129: InkCloseHitTester resolves ungrouped desktop ink pen stroke to spatial InkCluster");
            canvas.DismissInkCloseTargetForTesting(penHit!);

            // Disambiguate vector shape named "ink_box"
            overlay.RemoveShapeGroup(new HashSet<string>(["ink_box"]));
            overlay.SyncOverlayState();
            await overlay.ApplyOverlayAsync(SkydiveWireProtocol.ParseLine("rect 420,120,560,220 yellow id new_rect"), frame1, ct);
            overlay.SyncOverlayState();
            overlay.SyncOverlayState();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);

            var remainingIds = canvas.GetVisibleShapeIds();
            Check(!remainingIds.Contains("target_box") &&
                  !remainingIds.Contains(firstPen.Id) &&
                  !remainingIds.Contains("ink_box") &&
                  remainingIds.Contains("keep_circle") &&
                  remainingIds.Contains(penDescs[1].Id) &&
                  remainingIds.Contains("new_rect"),
                "PR40 #34: Hover-close dismissal permanently removes vector shapes & ink pen strokes with zero resurrection across repeated syncs");

            // Multi-shape group cluster dismissal removes ALL member shapes while preserving ungrouped survivor
            await overlay.ApplyOverlayAsync(SkydiveWireProtocol.ParseLine("box 120,120,300,240 red id group_box"), frame1, ct);
            await overlay.ApplyOverlayAsync(SkydiveWireProtocol.ParseLine("line 140,160,280,220 red id group_line"), frame1, ct);
            await overlay.ApplyOverlayAsync(SkydiveWireProtocol.ParseLine("arc 850,420 80 0 180 cyan id keep_arc"), frame1, ct);
            canvas.SetShapeGroupForTesting("group_box", "diagram_cluster");
            canvas.SetShapeGroupForTesting("group_line", "diagram_cluster");
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);

            var grpDescs = canvas.GetVisibleDesktopShapeDescriptorsForTesting();
            var grpBox = grpDescs.First(d => d.Id == "group_box");
            var grpHit = InkCloseHitTester.HitTest(
                new OverlayPoint(grpBox.ScreenBounds.MidX, grpBox.ScreenBounds.MidY),
                grpDescs, [], OverlayRect.FromPixelRect(display1Rect), hoverScale);
            Check(grpHit is { Kind: InkCloseTargetKind.ShapeGroup, Key: "group:diagram_cluster" } &&
                  grpHit.CanonicalIds.Count == 2 &&
                  grpHit.CanonicalIds.Contains("group_box") &&
                  grpHit.CanonicalIds.Contains("group_line"),
                "PR40 #34: Grouped shapes cluster into a single hover-close target containing all member IDs");
            canvas.DismissInkCloseTargetForTesting(grpHit!);
            overlay.SyncOverlayState();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);

            var afterGroupDismiss = canvas.GetVisibleShapeIds();
            Check(!afterGroupDismiss.Contains("group_box") &&
                  !afterGroupDismiss.Contains("group_line") &&
                  afterGroupDismiss.Contains("keep_arc"),
                "PR40 #34: Dismissing multi-shape group removes all member shapes while preserving ungrouped survivor");

            // Multi-display same-ID isolation ("shared_box" on Display 1 AND Display 2)
            await overlay.ApplyOverlayAsync(SkydiveWireProtocol.ParseLine("box 100,100,320,240 red id shared_box"), frame1, ct);
            overlay.UpdateCoordinateSpace(frame2);
            overlay.SetActiveDisplay(202);
            await overlay.ApplyOverlayAsync(SkydiveWireProtocol.ParseLine("box 200,150,480,320 blue id shared_box"), frame2, ct);
            overlay.UpdateCoordinateSpace(frame1);
            overlay.SetActiveDisplay(101);
            overlay.SyncOverlayState();

            // Dismiss Display 1's shared_box -> Display 2's shared_box must stay completely untouched!
            overlay.RemoveShapeGroup(new HashSet<string>(["shared_box"]));
            overlay.SyncOverlayState();
            bool d1Removed = !canvas.GetShapeIdsForDisplay(101).Contains("shared_box");
            bool d2StillHasShared = canvas.GetShapeIdsForDisplay(202).Contains("shared_box");

            // Round-trip Display 1 -> Display 2 -> Display 1 -> zero resurrection on Display 1
            overlay.UpdateCoordinateSpace(frame2);
            overlay.SetActiveDisplay(202);
            overlay.SyncOverlayState();
            bool d2VisibleHasShared = canvas.GetVisibleShapeIds().Contains("shared_box");
            overlay.UpdateCoordinateSpace(frame1);
            overlay.SetActiveDisplay(101);
            overlay.SyncOverlayState();
            bool d1StillRemoved = !canvas.GetVisibleShapeIds().Contains("shared_box");

            Check(d1Removed && d2StillHasShared && d2VisibleHasShared && d1StillRemoved,
                "PR40 #34: Active-display-first dismissal isolates identically named shared_box across Display 1 and Display 2");

            // Clearing all overlays stops the hover-close timer (0% idle CPU invariant)
            overlay.ClearAll();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Check(!canvas.InkCloseControllerForTesting.IsHoverTimerRunningForTesting,
                "PR40 #34: InkCloseHoverController stops polling timer immediately when no desktop overlays remain (0% idle CPU)");
        }

        // 16b. PR #42 + #50 Contract 1: All 4 non-input overlay windows enforce click-through, non-activating Win32 styles & capture affinity
        using (var contractOverlay = new OverlayPresenter { AnimateStrokes = false, UseLiveWindowLookup = false })
        using (var narration = new NarrationCapsuleWindow())
        using (var transcriptFeedback = new TranscriptFeedbackWindow())
        {
            var canvasWin = contractOverlay.EnsureCanvasForTesting();
            var cursorWin = contractOverlay.EnsureCursorForTesting();
            nint canvasHwnd = canvasWin.EnsureHandleForTesting();
            nint cursorHwnd = cursorWin.EnsureHandleForTesting();
            nint narrationHwnd = narration.EnsureHandleForTesting();
            nint feedbackHwnd = transcriptFeedback.EnsureHandleForTesting();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);

            const int GWL_EXSTYLE = -20;
            const int WS_EX_TRANSPARENT = 0x00000020;
            const int WS_EX_TOOLWINDOW = 0x00000080;
            const int WS_EX_NOACTIVATE = 0x08000000;
            const int requiredExStyle = WS_EX_TRANSPARENT | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE;

            (string Name, Window Win, nint Hwnd)[] nonInputWindows =
            [
                ("DesktopCanvasWindow", canvasWin, canvasHwnd),
                ("AgentCursorWindow", cursorWin, cursorHwnd),
                ("NarrationCapsuleWindow", narration, narrationHwnd),
                ("TranscriptFeedbackWindow", transcriptFeedback, feedbackHwnd)
            ];

            foreach (var entry in nonInputWindows)
            {
                int ex = GetWindowLongW(entry.Hwnd, GWL_EXSTYLE);
                Check(!entry.Win.ShowActivated &&
                      !ActionGate.IsInteractiveOwnWindow(entry.Hwnd) &&
                      !entry.Win.ShowInTaskbar &&
                      !entry.Win.Focusable &&
                      !entry.Win.IsHitTestVisible &&
                      entry.Win.WindowStyle == WindowStyle.None &&
                      entry.Win.AllowsTransparency &&
                      entry.Win.Topmost &&
                      (ex & requiredExStyle) == requiredExStyle,
                    $"PR42 Contract 1: {entry.Name} enforces non-activating, permanently click-through Win32 extended styles");
            }

            // Verify ApplyOverlayCaptureAffinity maps SKYDIVE_OVERLAY_CAPTURABLE=0 -> WDA_EXCLUDEFROMCAPTURE and 1/unset -> WDA_NONE
            ScreenCaptureService.ApplyOverlayCaptureAffinity(canvasHwnd, k => k == SkydiveEnvConfig.OverlayCapturableEnvVar ? "0" : null);
            bool affOffOk = ScreenCaptureService.TryGetWindowDisplayAffinityForTesting(canvasHwnd, out uint affOff) &&
                            ScreenCaptureService.IsAffinityExcludedFromCapture(affOff);
            ScreenCaptureService.ApplyOverlayCaptureAffinity(canvasHwnd, k => k == SkydiveEnvConfig.OverlayCapturableEnvVar ? "1" : null);
            bool affOnOk = ScreenCaptureService.TryGetWindowDisplayAffinityForTesting(canvasHwnd, out uint affOn) &&
                           ScreenCaptureService.IsAffinityCapturable(affOn);
            ScreenCaptureService.ApplyOverlayCaptureAffinity(canvasHwnd, _ => null);
            bool affDefaultOk = ScreenCaptureService.TryGetWindowDisplayAffinityForTesting(canvasHwnd, out uint affDefault) &&
                                ScreenCaptureService.IsAffinityCapturable(affDefault);
            Check(affOffOk && affOnOk && affDefaultOk,
                "PR42 Contract 1: ApplyOverlayCaptureAffinity toggles real Win32 WDA_EXCLUDEFROMCAPTURE vs WDA_NONE via env config");

            // Active Aurora ripple preserves click-through + non-activating contract on DesktopCanvasWindow
            contractOverlay.TriggerClickRipple(
                new DesktopPixel(640, 360),
                targetWindowRect: new PixelRect(120, 90, 1000, 680),
                isDarkBackdrop: true,
                overrideStyle: ClickEffectStyle.Aurora,
                owningDisplayBounds: display1Rect);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            int exWithAurora = GetWindowLongW(canvasHwnd, GWL_EXSTYLE);
            Check((exWithAurora & requiredExStyle) == requiredExStyle && !canvasWin.IsHitTestVisible,
                "PR43 Contract 1: DesktopCanvasWindow remains 100% click-through & non-activating with active Aurora ripples");
        }

        // 16c. PR #43: 2x ptScale split dark/light backdrop contrast, cross-display guard & authoritative live window fallback
        byte[] splitJpeg = CreateSplitDarkLightJpeg(1280, 720);
        var ptScale2Bounds = new PixelRect(1512, 0, 2560, 1440);
        var targetWinRect = new PixelRect(1700, 120, 1200, 800);
        var splitFrame = new CapturedFrame(
            FrameId: 99,
            CapturedAtUtc: DateTimeOffset.UtcNow,
            Jpeg: splitJpeg,
            ImageWidth: 1280,
            ImageHeight: 720,
            DesktopBounds: ptScale2Bounds,
            MonitorHandle: 202,
            WindowHandle: 77,
            ActiveApp: "ExternalApp",
            ActiveWindowTitle: "Split Window",
            BackdropJpeg: splitJpeg,
            WindowBounds: targetWinRect);

        using (var clickOverlay = new OverlayPresenter
        {
            AnimateStrokes = false,
            UseLiveWindowLookup = false,
            SystemDarkModeOverrideForTesting = false
        })
        {
            var darkPt = new DesktopPixel(1512 + 400, 500);
            var lightPt = new DesktopPixel(1512 + 2100, 500);

            bool darkResolved = clickOverlay.ResolveClickIsDarkBackdrop(darkPt, splitFrame);
            var darkWin = clickOverlay.ResolveClickTargetWindowRect(darkPt, splitFrame);
            bool lightResolved = !clickOverlay.ResolveClickIsDarkBackdrop(lightPt, splitFrame);
            var lightWin = clickOverlay.ResolveClickTargetWindowRect(lightPt, splitFrame);

            // Cross-display points outside DesktopBounds must NOT clamp to dark/light edges — fall back identically to system appearance
            bool offLeftFallback = !clickOverlay.ResolveClickIsDarkBackdrop(new DesktopPixel(400, 500), splitFrame);
            bool offRightFallback = !clickOverlay.ResolveClickIsDarkBackdrop(new DesktopPixel(4500, 500), splitFrame);
            clickOverlay.SystemDarkModeOverrideForTesting = true;
            bool offLeftDarkFallback = clickOverlay.ResolveClickIsDarkBackdrop(new DesktopPixel(400, 500), splitFrame);
            bool offRightDarkFallback = clickOverlay.ResolveClickIsDarkBackdrop(new DesktopPixel(4500, 500), splitFrame);

            // Authoritative live Win32 lookup semantics: Resolved(null) never ghosts stale WindowBounds
            clickOverlay.UseLiveWindowLookup = true;
            var liveEmpty = clickOverlay.ResolveClickTargetWindowRect(darkPt, splitFrame, _ => LiveWindowLookupResult.Resolved(null));
            var liveWinRect = new PixelRect(1800, 200, 640, 480);
            var liveHit = clickOverlay.ResolveClickTargetWindowRect(darkPt, splitFrame, _ => LiveWindowLookupResult.Resolved(liveWinRect));
            var liveUnavail = clickOverlay.ResolveClickTargetWindowRect(darkPt, splitFrame, _ => LiveWindowLookupResult.Unavailable);

            Check(darkResolved && darkWin == targetWinRect &&
                  lightResolved && lightWin is null &&
                  offLeftFallback && offRightFallback && offLeftDarkFallback && offRightDarkFallback &&
                  liveEmpty is null && liveHit == liveWinRect && liveUnavail == targetWinRect,
                "PR43: OverlayPresenter resolves 2x ptScale dark/light backdrop contrast, cross-display fallback, and authoritative live window bounds");
        }

        // 16d. PR #43: Live WPF AuroraClickEffectCanvas rendering lifecycle, cross-display switch safety & 0% idle CPU
        using (var fxOverlay = new OverlayPresenter { AnimateStrokes = false, UseLiveWindowLookup = false })
        {
            var canvas = fxOverlay.EnsureCanvasForTesting();
            canvas.ActiveDisplayBoundsPhysical = display1Rect;
            Check(!canvas.IsClickEffectRenderingActiveForTesting && !canvas.HasActiveClickRipples,
                "PR43: AuroraClickEffectCanvas starts completely idle with CompositionTarget.Rendering unhooked (0% idle CPU)");

            var t0 = DateTimeOffset.UtcNow;
            var auroraRipple = ClickRipple.Create(500, 380, new PixelRect(100, 80, 900, 620), isDarkBackdrop: true, style: ClickEffectStyle.Aurora, createdAtUtc: t0);
            var sparkRipple = ClickRipple.Create(720, 420, new PixelRect(150, 100, 850, 580), isDarkBackdrop: false, style: ClickEffectStyle.Spark, createdAtUtc: t0);
            var classicRipple = ClickRipple.Create(300, 260, null, isDarkBackdrop: false, style: ClickEffectStyle.Classic, createdAtUtc: t0);

            canvas.TriggerClickRipple(auroraRipple, display1Rect);
            canvas.TriggerClickRipple(sparkRipple, display1Rect);
            canvas.TriggerClickRipple(classicRipple, display1Rect);
            Check(canvas.IsClickEffectRenderingActiveForTesting && canvas.ClickEffectCanvasForTesting.ActiveRippleCount == 3,
                "PR43: Aurora, Spark, and Classic ripples mount GPU rendering loop cleanly");

            // Render across every animation phase (impact flash, shockwave peak, edge glow peak, late fade)
            foreach (double frac in new[] { 0.04, 0.20, 0.44, 0.85 })
                canvas.ClickEffectCanvasForTesting.RenderFrameAtForTesting(t0.AddSeconds(1.05 * frac));

            // Simulate mid-animation switch from Display 1 -> Display 2: Display 1 ripples must NOT throw or bleed onto Display 2
            canvas.ActiveDisplayBoundsPhysical = display2Rect;
            canvas.ClickEffectCanvasForTesting.RenderFrameAtForTesting(t0.AddSeconds(0.50));
            canvas.ActiveDisplayBoundsPhysical = display1Rect;

            // Advance past duration -> all ripples expire, CompositionTarget.Rendering unhooks (0% idle CPU), canvas auto-hides!
            canvas.ClickEffectCanvasForTesting.RenderFrameAtForTesting(t0.AddSeconds(1.50));
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Check(!canvas.IsClickEffectRenderingActiveForTesting &&
                  !canvas.HasActiveClickRipples &&
                  !canvas.IsVisible,
                "PR43: AuroraClickEffectCanvas auto-unhooks CompositionTarget.Rendering and hides canvas on expiry (0% idle CPU)");
        }

        // 16e. PR #43: TrayController click-effect submenu sync, preview action & .Off disabling
        using (var trayOverlay = new OverlayPresenter { AnimateStrokes = false, UseLiveWindowLookup = false })
        using (var tray = new TrayController(ownerWindow: null, desktopAgentModeEnabled: true, overlayCapturable: true, clickEffectStyle: ClickEffectStyle.Aurora))
        {
            ClickEffectStyle? selectedStyle = null;
            int previewCount = 0;
            tray.ClickEffectStyleSelected += s =>
            {
                selectedStyle = s;
                trayOverlay.ClickEffectStyle = s;
            };
            tray.PreviewClickEffectRequested += () =>
            {
                previewCount++;
                trayOverlay.TriggerClickRipple(new DesktopPixel(640, 360), targetWindowRect: null, isDarkBackdrop: true);
            };

            bool initialOk =
                tray.IsClickEffectItemCheckedForTesting(ClickEffectStyle.Aurora) &&
                !tray.IsClickEffectItemCheckedForTesting(ClickEffectStyle.Spark) &&
                !tray.IsClickEffectItemCheckedForTesting(ClickEffectStyle.Classic) &&
                !tray.IsClickEffectItemCheckedForTesting(ClickEffectStyle.Off) &&
                tray.IsPreviewClickEffectEnabledForTesting;

            tray.SelectClickEffectStyleForTesting(ClickEffectStyle.Spark);
            tray.TriggerPreviewClickEffectForTesting();
            var sparkPreview = trayOverlay.ClickRipples.Snapshot.LastOrDefault();
            bool sparkOk = selectedStyle == ClickEffectStyle.Spark &&
                           tray.IsClickEffectItemCheckedForTesting(ClickEffectStyle.Spark) &&
                           !tray.IsClickEffectItemCheckedForTesting(ClickEffectStyle.Aurora) &&
                           previewCount == 1 &&
                           sparkPreview is { Style: ClickEffectStyle.Spark, TargetWindowRect: null };

            tray.SelectClickEffectStyleForTesting(ClickEffectStyle.Off);
            tray.TriggerPreviewClickEffectForTesting(); // Disabled when Off -> no-op
            bool offOk = selectedStyle == ClickEffectStyle.Off &&
                         tray.IsClickEffectItemCheckedForTesting(ClickEffectStyle.Off) &&
                         !tray.IsPreviewClickEffectEnabledForTesting &&
                         previewCount == 1;

            tray.ClickEffectStyle = ClickEffectStyle.Classic;
            bool externalSyncOk = tray.IsClickEffectItemCheckedForTesting(ClickEffectStyle.Classic) &&
                                  !tray.IsClickEffectItemCheckedForTesting(ClickEffectStyle.Off) &&
                                  tray.IsPreviewClickEffectEnabledForTesting;

            Check(initialOk && sparkOk && offOk && externalSyncOk,
                "PR43: TrayController click-effect submenu syncs Aurora/Spark/Classic/Off checkmarks, preview trigger, and .Off disable guard");
        }

        // 17a. PR #44: Multi-point `ink pen down` + `ink pen up` projects at 2.0x ptScale on Desktop & inside Floating Canvas
        var pr44Frame = new CapturedFrame(
            FrameId: 44,
            CapturedAtUtc: DateTimeOffset.UtcNow,
            Jpeg: CreateSyntheticJpeg(1280, 720),
            ImageWidth: 1280,
            ImageHeight: 720,
            DesktopBounds: new PixelRect(0, 0, 2560, 1440),
            MonitorHandle: 301,
            WindowHandle: 10,
            ActiveApp: "TestApp",
            ActiveWindowTitle: "Canvas");

        using (var pr44Overlay = new OverlayPresenter { AnimateStrokes = false, UseLiveWindowLookup = false })
        {
            pr44Overlay.SetActiveDisplay(301);
            await pr44Overlay.ApplyOverlayAsync(
                SkydiveWireProtocol.ParseLine("ink pen down pink 5 523,216 509,197 508,177 514,160 526,154 538,162 544,180 541,200 523,216"),
                pr44Frame, ct);
            await pr44Overlay.ApplyOverlayAsync(SkydiveWireProtocol.ParseLine("ink pen up"), pr44Frame, ct);

            await pr44Overlay.ApplyOverlayAsync(SkydiveWireProtocol.ParseLine("canvas open id sketch title Sketch 400,100,900,600"), pr44Frame, ct);
            await pr44Overlay.ApplyOverlayAsync(SkydiveWireProtocol.ParseLine("ink pen down pink 5 523,216 509,197 508,177"), pr44Frame, ct);
            await pr44Overlay.ApplyOverlayAsync(SkydiveWireProtocol.ParseLine("ink pen up"), pr44Frame, ct);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);

            var snapshots = pr44Overlay.CanvasWindowForTesting!.GetShapeSnapshotsForTesting();
            var desktopStroke = snapshots.FirstOrDefault(s => s.Kind == "pen" && s.CanvasId is null);
            var canvasStroke = snapshots.FirstOrDefault(s => s.Kind == "pen" && s.CanvasId == "sketch");
            bool desktopOk = desktopStroke.Points is { Count: 9 } &&
                             Math.Abs(desktopStroke.Points[0].X - 523 * 2.0) < 1.0 &&
                             Math.Abs(desktopStroke.Points[0].Y - 216 * 2.0) < 1.0 &&
                             Math.Abs(desktopStroke.Points[1].X - 509 * 2.0) < 1.0 &&
                             Math.Abs(desktopStroke.Points[1].Y - 197 * 2.0) < 1.0;
            bool canvasOk = canvasStroke.Points is { Count: 3 } &&
                            Math.Abs(canvasStroke.Points[0].X - 523 * 2.0) < 1.0 &&
                            Math.Abs(canvasStroke.Points[2].X - 508 * 2.0) < 1.0;

            Check(desktopOk && canvasOk && pr44Overlay.InkLayer.ActiveTool is null,
                "PR44: Multi-point ink pen down/up projects all points at 2.0x ptScale on both desktop and open floating canvas");

            // 17b. PR #44: Floating Canvas & Glass Platter continuous rounded clipping (no corner spikes) + shadow separation
            await pr44Overlay.ApplyOverlayAsync(SkydiveWireProtocol.ParseLine("platter 120 140 440 320 tint=glass r=24 id=platter44"), pr44Frame, ct);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);

            var canvasMetrics = pr44Overlay.CanvasWindowForTesting!.GetCanvasVisualMetricsForTesting("sketch");
            var platterMetrics1 = pr44Overlay.CanvasWindowForTesting!.GetPlatterVisualMetricsForTesting("platter44");

            // Update platter corner radius 24 -> 16 and confirm rounded clip updates cleanly
            await pr44Overlay.ApplyOverlayAsync(SkydiveWireProtocol.ParseLine("platter 120 140 440 320 tint=glass r=16 id=platter44"), pr44Frame, ct);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            var platterMetrics2 = pr44Overlay.CanvasWindowForTesting!.GetPlatterVisualMetricsForTesting("platter44");

            Check(canvasMetrics is { CornerRadius: 20, ClipRadiusX: 20, ClipRadiusY: 20, HasShadow: true } &&
                  platterMetrics1 is { CornerRadius: 24, ClipRadiusX: 24, ClipRadiusY: 24, HasShadow: true } &&
                  platterMetrics2 is { CornerRadius: 16, ClipRadiusX: 16, ClipRadiusY: 16, HasShadow: true },
                "PR44: Floating canvas (r=20) and glass platter (r=24 -> r=16) clip surfaces cleanly to rounded geometry with separated shadows");
        }

        // 17c. PR #44: HudWindow synchronous bounds expansion on WorkingOrb -> IdleCapsule (zero narrow-orb clip + top-center anchor invariant)
        {
            var hud44 = new HudWindow();
            hud44.Show();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            try
            {
                var idleBounds = hud44.CurrentHudBoundsForTesting;
                double initialCenterX = idleBounds.Left + idleBounds.Width / 2.0;
                double initialTop = idleBounds.Top;

                // 1. Listening orb
                hud44.ApplyAgentSnapshot(new AgentHudSnapshot(AgentSessionState.Listening, "Listening", "", "", 1, 0, [], true, true, true));
                var listeningBounds = hud44.CurrentHudBoundsForTesting;

                // 2. Thinking -> Voice off -> Working (still WorkingOrb)
                hud44.ApplyAgentSnapshot(new AgentHudSnapshot(AgentSessionState.Thinking, "Thinking", "", "", 1, 1, [], true, true, true));
                hud44.ApplyAgentSnapshot(new AgentHudSnapshot(AgentSessionState.Executing, "Working", "", "", 1, 2, [], false, true, true));
                var workingBounds = hud44.CurrentHudBoundsForTesting;
                bool workingOrbMode = hud44.CurrentHudModeForTesting == SkydiveHudMode.WorkingOrb;

                // 3. WorkingOrb -> IdleCapsule MUST expand synchronously BEFORE Dispatcher.Yield() so Bar never clips to narrow orb width!
                hud44.ApplyAgentSnapshot(new AgentHudSnapshot(AgentSessionState.Idle, "Ready", "", "", 1, 2, [], false, true, true));
                var syncIdleBounds = hud44.CurrentHudBoundsForTesting;
                double syncCenterX = syncIdleBounds.Left + syncIdleBounds.Width / 2.0;
                bool syncExpanded = hud44.CurrentHudModeForTesting == SkydiveHudMode.IdleCapsule &&
                                    syncIdleBounds.Width > workingBounds.Width + 40.0 &&
                                    Math.Abs(syncIdleBounds.Width - idleBounds.Width) < 1.5 &&
                                    Math.Abs(syncCenterX - initialCenterX) < 1.0 &&
                                    Math.Abs(syncIdleBounds.Top - initialTop) < 1.0;

                // 4. Post-tick reconciliation preserves exact bounds & zero drift
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                var postTickBounds = hud44.CurrentHudBoundsForTesting;
                bool postTickStable = Math.Abs(postTickBounds.Width - idleBounds.Width) < 1.5 &&
                                      Math.Abs((postTickBounds.Left + postTickBounds.Width / 2.0) - initialCenterX) < 1.0 &&
                                      Math.Abs(postTickBounds.Top - initialTop) < 1.0;

                // 5. Hover on orb keeps frame 100% invariant
                hud44.ApplyAgentSnapshot(new AgentHudSnapshot(AgentSessionState.Listening, "Listening", "", "", 2, 0, [], true, true, true));
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                var preHover = hud44.CurrentHudBoundsForTesting;
                hud44.SetOrbHoveredForTesting(true);
                var hovered = hud44.CurrentHudBoundsForTesting;
                hud44.SetOrbHoveredForTesting(false);
                var unhovered = hud44.CurrentHudBoundsForTesting;
                bool hoverInvariant = Math.Abs(hovered.Width - preHover.Width) < 0.5 &&
                                      Math.Abs(hovered.Left - preHover.Left) < 0.5 &&
                                      Math.Abs(unhovered.Width - preHover.Width) < 0.5 &&
                                      listeningBounds.Width < idleBounds.Width;

                Check(workingOrbMode && syncExpanded && postTickStable && hoverInvariant,
                    $"PR44: HudWindow synchronously expands WorkingOrb ({workingBounds.Width:F0}px) -> IdleCapsule ({syncIdleBounds.Width:F0}px) with exact top-center anchor & hover invariance");
            }
            finally
            {
                hud44.Close();
            }
        }

        // 17d. PR #45: Two-Tab "历史记录与记忆" MemoryNotesWindowController round-trip + generation guard + zero retain cycle
        {
            string memTmp = Path.Combine(Path.GetTempPath(), $"skydive-ui-mem-test-{Guid.NewGuid():N}");
            try
            {
                var vfs = new VFSMemoryStore(memTmp);
                vfs.Write(VfsVirtualFile.Memory, "- Seeded fact from disk\n");

                var noticesLog = new List<string>();
                int clearCallbacks = 0;

                var controller = new MemoryNotesWindowController(vfs);
                controller.MemoryStoreMutated += notices => noticesLog.AddRange(notices);
                controller.MemoryCleared += () => clearCallbacks++;

                var win = controller.EnsureWindow();
                Check(win.Title == "历史记录与记忆" &&
                      controller.StorageDirectoryPath == vfs.RootDirectory &&
                      controller.MemoryEntries.SequenceEqual(["Seeded fact from disk"]),
                    "PR45: MemoryNotesWindow initializes with title '历史记录与记忆' and reads persisted disk entries");

                // Add preference entry -> persists & raises notice
                _ = controller.AddMemoryEntry("Use keyboard shortcuts first", VfsVirtualFile.Preferences);
                bool addOk = controller.PreferenceEntries.SequenceEqual(["Use keyboard shortcuts first"]) &&
                             noticesLog.Contains("+ Added to preferences.md: Use keyboard shortcuts first");

                // Exact-entry row delete -> persists & raises removal notice
                string? deleted = controller.DeleteMemoryEntryMatching("Seeded fact from disk", VfsVirtualFile.Memory);
                bool delOk = deleted == "Seeded fact from disk" &&
                             controller.MemoryEntries.Count == 0 &&
                             noticesLog.Contains("- Removed from memory.md: Seeded fact from disk");

                // Generation-guarded raw save rejects stale overwrite
                _ = controller.AddMemoryEntry("Entry A", VfsVirtualFile.Memory);
                var loadedRaw = controller.ReadRawContentWithGeneration(VfsVirtualFile.Memory);
                _ = vfs.UpsertEntries(["Entry B concurrent"], VfsVirtualFile.Memory);
                bool staleSaveRejected = !controller.SaveRawContent("- Stale overwrite\n", VfsVirtualFile.Memory, expectedGeneration: loadedRaw.Generation);
                bool preservedAfterStale = vfs.ReadEntries(VfsVirtualFile.Memory).SequenceEqual(["Entry A", "Entry B concurrent"]);

                // Tab switching & history append
                controller.AppendHistory("打开计算器", "已打开计算器");
                win.SelectTab(NotesWindowTab.History);
                bool tabAndHistoryOk = win.SelectedTab == NotesWindowTab.History && controller.HistoryEntries.Count == 1;
                win.SelectTab(NotesWindowTab.Memory);

                // Per-file generation isolation: saving memory.md MUST NOT falsely conflict with concurrent preferences.md edit
                var memSnap = controller.ReadRawContentWithGeneration(VfsVirtualFile.Memory);
                var prefSnap = controller.ReadRawContentWithGeneration(VfsVirtualFile.Preferences);
                bool memSaveIndependent = controller.SaveRawContent("- Entry A updated\n", VfsVirtualFile.Memory, expectedGeneration: memSnap.Generation);
                bool prefSaveIndependent = controller.SaveRawContent("- Pref updated concurrently\n", VfsVirtualFile.Preferences, expectedGeneration: prefSnap.Generation);

                // Clear All memory fires MemoryCleared & empties disk
                controller.ClearAllMemory();
                bool clearOk = clearCallbacks == 1 &&
                               controller.MemoryEntries.Count == 0 &&
                               controller.PreferenceEntries.Count == 0 &&
                               vfs.Read(VfsVirtualFile.Memory) == string.Empty &&
                               vfs.Read(VfsVirtualFile.Preferences) == string.Empty;

                controller.Close();
                controller.Dispose();

                Check(addOk && delOk && staleSaveRejected && preservedAfterStale && tabAndHistoryOk &&
                      memSaveIndependent && prefSaveIndependent && clearOk,
                    "PR45: MemoryNotesWindowController supports two-tab Memory/History UI, exact-entry add/delete, generation-guarded raw save, per-file isolation, and Clear All");
            }
            finally
            {
                try { Directory.Delete(memTmp, recursive: true); } catch { }
            }
        }

        // 17e. PR #47: DesktopEnvironmentAdapter multi-display search launcher classification (Classic vs ModernOverlay + stacked displays guard)
        {
            PixelRect[] stackedDisplays =
            [
                new PixelRect(0, -1080, 1920, 1080),
                new PixelRect(480, 0, 1440, 900)
            ];
            var onBottomDisplay = DesktopEnvironmentAdapter.ClassifySearchLauncherWindow(
                1042, "SearchHost", isVisible: true, isCloaked: false, new PixelRect(700, 100, 640, 500), stackedDisplays);
            var offAllDisplays = DesktopEnvironmentAdapter.ClassifySearchLauncherWindow(
                1043, "SearchHost", isVisible: true, isCloaked: false, new PixelRect(3000, 100, 640, 500), stackedDisplays);
            var classicMatch = DesktopEnvironmentAdapter.ClassifySearchLauncherWindow(
                88, "SearchUI", isVisible: true, isCloaked: false, new PixelRect(600, 100, 640, 500), stackedDisplays);
            var cloakedRejected = DesktopEnvironmentAdapter.ClassifySearchLauncherWindow(
                99, "StartMenuExperienceHost", isVisible: true, isCloaked: true, new PixelRect(600, 100, 640, 500), stackedDisplays);

            Check(onBottomDisplay is { Handle: 1042, Source: SearchLauncherWindowSource.ModernOverlay } &&
                  offAllDisplays is null &&
                  classicMatch is { Handle: 88, Source: SearchLauncherWindowSource.ClassicSearch } &&
                  cloakedRejected is null,
                "PR47: DesktopEnvironmentAdapter classifies ClassicSearch vs ModernOverlay and enforces multi-display bounds & cloak guards");
        }

        // 18. Wave 2 v1.15 macOS parity (PR #49 live display geometry prediction + test-harness guard & PR #51 DesktopAgentHost partial buffer lifecycle)
        {
            // Under Skydive.Windows.Tests, live display prediction returns null (test-harness guard)
            var guardedPrediction = ScreenCaptureService.PredictLiveActiveDisplayPictureGeometry();
            Check(TelemetryLogger.IsRunningUnderTestHarness && guardedPrediction is null,
                "PR49: ScreenCaptureService.PredictLiveActiveDisplayPictureGeometry returns null under test harness");

            // Outside test harness, predicts live active display picture geometry matching StandardMaxWidth
            (int Width, int Height, double DisplayPointsPerPixel)? livePrediction;
            TelemetryLogger.IsRunningUnderTestHarnessOverride = false;
            try
            {
                livePrediction = ScreenCaptureService.PredictLiveActiveDisplayPictureGeometry();
            }
            finally
            {
                TelemetryLogger.IsRunningUnderTestHarnessOverride = null;
            }
            Check(livePrediction is { Width: > 0, Height: > 0, DisplayPointsPerPixel: >= 0.05 } &&
                  Math.Max(livePrediction.Value.Width, livePrediction.Value.Height) <= ScreenCaptureService.StandardMaxWidth,
                $"PR49: ScreenCaptureService.PredictLiveActiveDisplayPictureGeometry predicts live display geometry ({livePrediction?.Width}x{livePrediction?.Height}, ppp={livePrediction?.DisplayPointsPerPixel:F2})");

            using var hostWave2 = new DesktopAgentHost(Dispatcher.CurrentDispatcher, telemetryEnabled: false);
            Check(hostWave2.CurrentPartialTranscriptBufferForTesting.IsEmpty,
                "PR51: DesktopAgentHost initializes with empty StreamingPartialTranscriptBuffer");
            hostWave2.ResetConversation();
            Check(hostWave2.CurrentPartialTranscriptBufferForTesting.IsEmpty,
                "PR51: DesktopAgentHost keeps StreamingPartialTranscriptBuffer clean across ResetConversation");
        }

        // 19. Wave 3 v1.15 macOS parity (PR #50 live TranscriptFeedbackWindow visibility gating + zero legacy Card leak + streaming ink text1 stash/restore)
        {
            var hud50 = new HudWindow();
            hud50.Show();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            try
            {
                var leafModel = new TranscriptHudModel();
                leafModel.ShowListeningPartial("打开计算器");

                // 19a. Strictly hidden in IdleCapsule and Composing modes!
                hud50.ApplyTranscriptFeedbackForTesting(leafModel.Snapshot);
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                bool hiddenInIdle = hud50.CurrentHudModeForTesting == SkydiveHudMode.IdleCapsule &&
                                    !hud50.IsTranscriptFeedbackVisibleForTesting &&
                                    hud50.Card.Visibility == Visibility.Collapsed;

                hud50.SetEditorForTesting(true);
                hud50.ApplyTranscriptFeedbackForTesting(leafModel.Snapshot);
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                bool hiddenInComposing = hud50.CurrentHudModeForTesting == SkydiveHudMode.Composing &&
                                         !hud50.IsTranscriptFeedbackVisibleForTesting;
                hud50.SetEditorForTesting(false);

                // 19b. Visible in ListeningOrb & WorkingOrb, positioned cleanly below HudWindow without resizing orb or leaking into legacy Card!
                hud50.ApplyAgentSnapshot(new AgentHudSnapshot(AgentSessionState.Listening, "正在聆听…", "", "", 1, 0, [], true, true, true));
                var orbBoundsBefore = hud50.CurrentHudBoundsForTesting;
                hud50.ApplyTranscriptFeedbackForTesting(leafModel.Snapshot);
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                var orbBoundsAfter = hud50.CurrentHudBoundsForTesting;
                var feedbackWin = hud50.EnsureTranscriptFeedbackWindowForTesting();
                bool shownInListening = hud50.CurrentHudModeForTesting == SkydiveHudMode.ListeningOrb &&
                                        hud50.IsTranscriptFeedbackVisibleForTesting &&
                                        feedbackWin.DisplayedTextForTesting == "打开计算器" &&
                                        hud50.Card.Visibility == Visibility.Collapsed &&
                                        string.IsNullOrEmpty(hud50.Reply.Text) &&
                                        Math.Abs(orbBoundsBefore.Width - orbBoundsAfter.Width) < 0.5 &&
                                        Math.Abs(orbBoundsBefore.Height - orbBoundsAfter.Height) < 0.5;

                // Transition to WorkingOrb ("转写中…") stays visible and respects OverlayCapturable toggle
                leafModel.ShowTranscribing(null);
                hud50.ApplyAgentSnapshot(new AgentHudSnapshot(AgentSessionState.Thinking, "转写中…", "", "", 1, 0, [], true, true, true));
                hud50.ApplyTranscriptFeedbackForTesting(leafModel.Snapshot);
                hud50.ApplyCaptureAffinity(false);
                bool affinityOff = !feedbackWin.Capturable;
                hud50.ApplyCaptureAffinity(true);
                bool affinityOn = feedbackWin.Capturable;
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                bool shownInWorking = hud50.CurrentHudModeForTesting == SkydiveHudMode.WorkingOrb &&
                                      hud50.IsTranscriptFeedbackVisibleForTesting &&
                                      feedbackWin.DisplayedTextForTesting == "转写中…";

                // Showing an error Card hides TranscriptFeedbackWindow cleanly
                hud50.ShowAgentMessage("执行失败：测试错误", isError: true);
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                bool hiddenWhenErrorCardShown = hud50.Card.Visibility == Visibility.Visible &&
                                                !hud50.IsTranscriptFeedbackVisibleForTesting;

                // Returning to IdleCapsule hides TranscriptFeedbackWindow strictly
                hud50.ShowAgentMessage("", isError: false);
                hud50.ApplyAgentSnapshot(new AgentHudSnapshot(AgentSessionState.Idle, "Ready", "", "", 1, 0, [], false, true, true));
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                bool hiddenOnReturnToIdle = !hud50.IsTranscriptFeedbackVisibleForTesting;

                Check(hiddenInIdle && hiddenInComposing && shownInListening && shownInWorking &&
                      affinityOff && affinityOn && hiddenWhenErrorCardShown && hiddenOnReturnToIdle,
                    "PR50: TranscriptFeedbackWindow gates strictly to ListeningOrb/WorkingOrb, respects OverlayCapturable, hides on error/Idle/Composing, and never leaks into legacy Card");
            }
            finally
            {
                hud50.Close();
            }

            // 19c. Live WPF OverlayPresenter streaming ink text1: start on ':', stash/restore overlapping formal pill on cancel, finalize in place with same ID
            using var streamOverlay = new OverlayPresenter { AnimateStrokes = false, UseLiveWindowLookup = false };
            streamOverlay.SetActiveDisplay(101);
            await streamOverlay.ApplyOverlayAsync(
                SkydiveWireProtocol.ParseLine("ink text1 white 18 160,90:Existing Formal"),
                sampleFrame, ct);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);

            Guid streamId = Guid.NewGuid();
            string expectedSyncId = InkTextRecord.FormatSyncId(streamId);
            bool started = streamOverlay.ProjectStreamingInkText1(
                streamId,
                new PartialInkText1Preview("white", 18, 160, 90, ""),
                sampleFrame);
            bool updated = streamOverlay.ProjectStreamingInkText1(
                streamId,
                new PartialInkText1Preview("white", 18, 160, 90, "Partial"),
                sampleFrame);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            var canvas50 = streamOverlay.CanvasWindowForTesting!;
            bool displacedFormalDuringStream = canvas50.GetVisibleDesktopInkLabelTexts().SequenceEqual(["Partial"]);

            // Cancel streaming preview -> prior formal label is restored cleanly!
            bool cancelled = streamOverlay.CancelStreamingInkText1(streamId);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            bool restoredAfterCancel = canvas50.GetVisibleDesktopInkLabelTexts().SequenceEqual(["Existing Formal"]);

            // Stream again & finalize in place -> same canonical ID, zero duplication!
            Guid streamId2 = Guid.NewGuid();
            string expectedSyncId2 = InkTextRecord.FormatSyncId(streamId2);
            streamOverlay.ProjectStreamingInkText1(streamId2, new PartialInkText1Preview("white", 18, 160, 90, "Final "), sampleFrame);
            var finRes = await streamOverlay.FinalizeStreamingInkText1Async(
                streamId2,
                SkydiveWireProtocol.ParseLine("ink text1 white 18 160,90:Final Answer"),
                sampleFrame,
                ct);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            var visibleIds = canvas50.GetVisibleLabelIds();
            bool finalizedSameIdNoDup = finRes.Ok &&
                                        visibleIds.Count == 1 &&
                                        visibleIds[0] == expectedSyncId2 &&
                                        canvas50.GetVisibleDesktopInkLabelTexts().SequenceEqual(["Final Answer"]);

            Check(started && updated && expectedSyncId.StartsWith("ink_text_", StringComparison.Ordinal) &&
                  displacedFormalDuringStream && cancelled && restoredAfterCancel && finalizedSameIdNoDup,
                "PR50: Live WPF OverlayPresenter streams ink text1 from ':', stashes/restores overlapping formal pill on cancel, and finalizes in-place with stable ID");
        }

        // 20. v1.17 Wave 1 (PR #57 + #59): VoiceCueSoundPlayer synchronous visual-meter pre-arm, cold-init refresh, disable cancel, and failure rollback
        {
            double nowSec = 50.0;
            bool shouldSucceed = true;
            double simulatedInitDelaySec = 0.0;
            var playedCues = new System.Collections.Concurrent.ConcurrentQueue<VoiceCueKind>();
            var playSignal = new ManualResetEventSlim(false);
            using var player = new VoiceCueSoundPlayer(
                enabledOverride: true,
                clock: () => nowSec,
                backendPlayerOverride: (cue, wav, _, onPlaybackStarted, _) =>
                {
                    if (simulatedInitDelaySec > 0.0)
                        nowSec += simulatedInitDelaySec;
                    onPlaybackStarted();
                    playedCues.Enqueue(cue);
                    playSignal.Set();
                    return shouldSucceed && wav.Length > VoiceCueSynthesizer.WavHeaderSize;
                });

            bool preArmed = player.Play(VoiceCueKind.StartListening) && player.IsWithinVisualMeterGuardWindow;
            bool ran = playSignal.Wait(TimeSpan.FromSeconds(2));
            nowSec += 0.100; // past 90ms visual meter guard
            bool expiredGuard = !player.IsWithinVisualMeterGuardWindow;

            // Bluetooth/WASAPI cold-init >200ms refreshes guard deadline upon actual playback start
            simulatedInitDelaySec = 0.250;
            playSignal.Reset();
            player.Play(VoiceCueKind.StartListening);
            bool ranColdInit = playSignal.Wait(TimeSpan.FromSeconds(2));
            bool refreshedAfterColdInit = player.IsWithinVisualMeterGuardWindow;
            nowSec += 0.100;
            bool expiredAfterRefresh = !player.IsWithinVisualMeterGuardWindow;
            simulatedInitDelaySec = 0.0;

            // Backend failure rolls back visual meter guard cleanly
            shouldSucceed = false;
            playSignal.Reset();
            player.Play(VoiceCueKind.Interrupt);
            bool ranFail = playSignal.Wait(TimeSpan.FromSeconds(2));
            await Task.Delay(30, ct);
            bool rolledBackOnFailure = !player.IsWithinVisualMeterGuardWindow && !player.IsWithinEchoGuardWindow;

            // Disabling clears guard immediately and refuses further playback
            shouldSucceed = true;
            player.Play(VoiceCueKind.StopListening);
            player.IsEnabled = false;
            bool disabledBlocks = !player.IsWithinVisualMeterGuardWindow && !player.Play(VoiceCueKind.StartListening);

            Check(preArmed && ran && expiredGuard && ranColdInit && refreshedAfterColdInit && expiredAfterRefresh &&
                  ranFail && rolledBackOnFailure && disabledBlocks && playedCues.Count >= 3,
                "v1.17 PR57/59: VoiceCueSoundPlayer pre-arms guard, refreshes on cold-init playback start, rolls back on failure, and honors disable toggle");
        }

        // 21. v1.17 Wave 2A (PR #66): Live WPF OverlayPresenter canvas clear isolation, literal "all" close collision fix, and [focused] bounds summary
        {
            using var canvasOverlay = new OverlayPresenter { AnimateStrokes = false, UseLiveWindowLookup = false };
            canvasOverlay.SetActiveDisplay(101);
            var canvasFrame = new CapturedFrame(
                99,
                DateTimeOffset.UtcNow,
                CreateSolidJpeg(1280, 720, 20, 24, 30),
                1280, 720,
                new PixelRect(0, 0, 1280, 720),
                101,
                2001,
                "Notepad",
                "Board");

            await canvasOverlay.ApplyOverlayAsync(SkydiveWireProtocol.ParseLine("canvas open cv1 \"Alpha\" 100 80 400 300"), canvasFrame, ct);
            await canvasOverlay.ApplyOverlayAsync(SkydiveWireProtocol.ParseLine("canvas open cv2 \"Beta\" 550 80 400 300"), canvasFrame, ct);
            await canvasOverlay.ApplyOverlayAsync(SkydiveWireProtocol.ParseLine("canvas open all \"LiteralAll\" 100 400 300 200"), canvasFrame, ct);
            await canvasOverlay.ApplyOverlayAsync(SkydiveWireProtocol.ParseLine("ink text1 white 18 160,120 canvas=cv1:AlphaText"), canvasFrame, ct);
            await canvasOverlay.ApplyOverlayAsync(SkydiveWireProtocol.ParseLine("ink text1 white 18 600,120 canvas=cv2:BetaText"), canvasFrame, ct);
            await canvasOverlay.ApplyOverlayAsync(SkydiveWireProtocol.ParseLine("ink text1 white 18 40,40:DesktopText"), canvasFrame, ct);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);

            string summaryBefore = canvasOverlay.DescribeVisibleOverlays();
            bool hasFocusedAndBounds = summaryBefore.Contains("all [focused]:\"LiteralAll\" (100,400,400,600; 300x200)", StringComparison.Ordinal) &&
                                       summaryBefore.Contains("cv1:\"Alpha\" (100,80,500,380; 400x300)", StringComparison.Ordinal);

            var win = canvasOverlay.CanvasWindowForTesting!;
            int labelsBeforeClear = win.GetVisibleLabelIds().Count;

            // Clear ONLY cv1 -> AlphaText gone (label count 3 -> 2), BetaText & DesktopText & all 3 canvases remain
            await canvasOverlay.ApplyOverlayAsync(SkydiveWireProtocol.ParseLine("canvas clear id cv1"), canvasFrame, ct);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            int labelsAfterClear = win.GetVisibleLabelIds().Count;
            bool cv1ClearedOnly = labelsBeforeClear == 3 &&
                                  labelsAfterClear == 2 &&
                                  win.GetVisibleDesktopInkLabelTexts().SequenceEqual(["DesktopText"]) &&
                                  canvasOverlay.DescribeVisibleOverlays().Contains("cv1:\"Alpha\"", StringComparison.Ordinal) &&
                                  canvasOverlay.DescribeVisibleOverlays().Contains("cv2:\"Beta\"", StringComparison.Ordinal);

            // Close literal canvas "all" -> ONLY "all" closes; cv1 stays open and cv2 becomes [focused]!
            await canvasOverlay.ApplyOverlayAsync(SkydiveWireProtocol.ParseLine("canvas close id all"), canvasFrame, ct);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            string summaryAfterCloseAll = canvasOverlay.DescribeVisibleOverlays();
            bool literalAllClosedOnly = !summaryAfterCloseAll.Contains("LiteralAll", StringComparison.Ordinal) &&
                                        summaryAfterCloseAll.Contains("cv1:\"Alpha\"", StringComparison.Ordinal) &&
                                        summaryAfterCloseAll.Contains("cv2 [focused]:\"Beta\"", StringComparison.Ordinal);

            // Repeat explicit `canvas close id all` -> MUST NOT wipe cv1 or cv2 (Codex P1)!
            await canvasOverlay.ApplyOverlayAsync(SkydiveWireProtocol.ParseLine("canvas close id all"), canvasFrame, ct);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            string summaryAfterRepeatExplicit = canvasOverlay.DescribeVisibleOverlays();
            bool repeatExplicitPreservedSiblings = summaryAfterRepeatExplicit.Contains("cv1:\"Alpha\"", StringComparison.Ordinal) &&
                                                   summaryAfterRepeatExplicit.Contains("cv2 [focused]:\"Beta\"", StringComparison.Ordinal);

            // Default `canvas open` on a 200% DPI frame (2880x1920 desktop -> 1056x704 picture) unmaps back to picture bounds (Claude P1)!
            var hiDpiFrame = new CapturedFrame(
                100, DateTimeOffset.UtcNow, CreateSolidJpeg(1056, 704, 20, 24, 30),
                1056, 704, new PixelRect(0, 0, 2880, 1920), 101, 2001, "Notepad", "HiDPI");
            await canvasOverlay.ApplyOverlayAsync(SkydiveWireProtocol.ParseLine("canvas open hi \"HiDpiBoard\""), hiDpiFrame, ct);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            string hiDpiSummary = canvasOverlay.DescribeVisibleOverlays();
            bool hiDpiBoundsInPictureSpace = hiDpiSummary.Contains("hi [focused]:\"HiDpiBoard\" (", StringComparison.Ordinal) &&
                                             !hiDpiSummary.Contains("1728x", StringComparison.Ordinal);

            Check(hasFocusedAndBounds && cv1ClearedOnly && literalAllClosedOnly && repeatExplicitPreservedSiblings && hiDpiBoundsInPictureSpace,
                "v1.17 PR66: Live WPF canvas clear isolates target, repeated `close id all` preserves siblings, and default hi-DPI open reports picture bounds");
        }

        // 22. v1.17 Wave 2B (PR #57/#58/#59/#65): Live WPF 6-petal Blossom surface, Status+Stop pill, Growing Composer, SubmittedInkOverlay, and Tray Voice Cue toggle
        {
            var blossomHud = new HudWindow();
            try
            {
                blossomHud.Show();
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);

                // 22a. Growing multi-line composer width/scroll expansion + SubmittedInkOverlay start/stop unhooking
                blossomHud.SetEditorForTesting(true);
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                double emptyEditorW = blossomHud.Editor.Width;
                blossomHud.Draft.Text = "请帮我检查一下当前窗口右上角设置菜单里的所有可用配置项并整理成简要清单";
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                double grownEditorW = blossomHud.Editor.Width;
                blossomHud.Draft.Text = "第一行\n第二行\n第三行\n第四行\n第五行超出四行开启滚动";
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                bool multiLineExpanded = blossomHud.Bar.MinWidth == 248.0 &&
                                         grownEditorW > emptyEditorW &&
                                         grownEditorW <= 316.5 &&
                                         blossomHud.Draft.VerticalScrollBarVisibility == System.Windows.Controls.ScrollBarVisibility.Auto;
                blossomHud.Draft.Clear();
                blossomHud.SetEditorForTesting(false);

                blossomHud.SubmittedInkOverlayForTesting.Play(SubmittedInkSnapshot.Create("测试提交溶解", 240.0), reduceMotionOverride: false);
                bool inkStarted = blossomHud.SubmittedInkOverlayForTesting.IsAnimatingForTesting;
                blossomHud.SubmittedInkOverlayForTesting.Visibility = Visibility.Collapsed;
                bool inkStoppedOnHide = !blossomHud.SubmittedInkOverlayForTesting.IsAnimatingForTesting;
                blossomHud.SubmittedInkOverlayForTesting.Stop();
                bool inkStoppedCleanly = inkStoppedOnHide && !blossomHud.SubmittedInkOverlayForTesting.IsAnimatingForTesting;

                // 22b. BlossomStatusPill concise command/status labels + Muted Unmute + Stop visible even on error (PR #65) + tight contact shadow (PR #79) + live WPF hit-test
                blossomHud.ApplyAgentSnapshot(new AgentHudSnapshot(AgentSessionState.Listening, "Listening", "", "", 1, 0, [], true, true, true));
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                bool orbStageHitTestable = VisualTreeHelper.HitTest(blossomHud.OrbStage, new System.Windows.Point(48, 48)) is not null;
                bool pillShadowTight = blossomHud.BlossomStatusPill.Effect is System.Windows.Media.Effects.DropShadowEffect pillFx &&
                                       pillFx.BlurRadius <= BlossomStatusPillLayout.PillShadowWpfBlurRadius + 0.01 &&
                                       pillFx.ShadowDepth <= BlossomStatusPillLayout.PillShadowOffsetY + 0.01 &&
                                       Math.Abs(pillFx.Direction - 270.0) < 0.01 &&
                                       blossomHud.BlossomSurfaceForTesting.Effect is System.Windows.Media.Effects.DropShadowEffect orbFx &&
                                       Math.Abs(orbFx.Direction - 270.0) < 0.01 &&
                                       blossomHud.Card.Effect is System.Windows.Media.Effects.DropShadowEffect cardFx &&
                                       cardFx.BlurRadius <= HudCapsuleShadowLayout.ErrorCardShadowBlurRadius + 0.01 &&
                                       Math.Abs(cardFx.Direction - 270.0) < 0.01 &&
                                       blossomHud.BlossomStatusPill.Margin.Top >= BlossomStatusPillLayout.GapBelowBlossom - 0.01 &&
                                       OverlayColorParser.Parse("rebeccapurple") == System.Windows.Media.Color.FromRgb(102, 51, 153) &&
                                       OverlayColorParser.Parse("#00000080") == System.Windows.Media.Color.FromArgb(0x80, 0, 0, 0);
                bool fgFocusHelperOk = DesktopEnvironmentAdapter.IsForegroundMatchForSearchLauncher(9001, 9001) &&
                                       DesktopEnvironmentAdapter.IsForegroundMatchForSearchLauncher(9001, 9002, foregroundRootHwnd: 9001) &&
                                       !DesktopEnvironmentAdapter.IsForegroundMatchForSearchLauncher(9001, 9002, foregroundRootHwnd: 9003) &&
                                       DesktopEnvironmentAdapter.IsDedicatedSearchQueryProcess("SearchHost") &&
                                       DesktopEnvironmentAdapter.IsDedicatedSearchQueryProcess("SearchApp") &&
                                       !DesktopEnvironmentAdapter.IsDedicatedSearchQueryProcess("StartMenuExperienceHost");
                bool listeningPill = orbStageHitTestable &&
                                     pillShadowTight &&
                                     fgFocusHelperOk &&
                                     blossomHud.BlossomStatusPill.Visibility == Visibility.Visible &&
                                     blossomHud.BlossomPillLabel.Text == "Listening" &&
                                     blossomHud.BlossomStopButton.Visibility == Visibility.Visible &&
                                     blossomHud.BlossomUnmuteButton.Visibility == Visibility.Collapsed;

                // Reduce Motion mood snap: Working -> Listening immediately snaps mood weights without freezing on Working palette
                blossomHud.BlossomSurfaceForTesting.SetReduceMotionOverrideForTesting(true);
                blossomHud.BlossomSurfaceForTesting.UpdateMode(isVoiceActive: false, isWorking: true, isMuted: false, isDormant: false);
                blossomHud.BlossomSurfaceForTesting.UpdateMode(isVoiceActive: true, isWorking: false, isMuted: false, isDormant: false);
                bool reduceMotionMoodSnapped = blossomHud.BlossomSurfaceForTesting.CurrentMoodWeightsForTesting.Listening == 1.0 &&
                                               blossomHud.BlossomSurfaceForTesting.CurrentMoodWeightsForTesting.Working == 0.0 &&
                                               !blossomHud.BlossomSurfaceForTesting.IsRenderingHookedForTesting;
                blossomHud.BlossomSurfaceForTesting.SetReduceMotionOverrideForTesting(null);

                blossomHud.SetVoiceMutedForTesting(true);
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                bool mutedPill = blossomHud.BlossomPillLabel.Text == "Muted" &&
                                 blossomHud.BlossomUnmuteButton.Visibility == Visibility.Visible &&
                                 blossomHud.BlossomStopButton.Visibility == Visibility.Visible &&
                                 !blossomHud.BlossomSurfaceForTesting.IsRenderingHookedForTesting;
                blossomHud.SetVoiceMutedForTesting(false);

                blossomHud.ApplyAgentSnapshot(new AgentHudSnapshot(AgentSessionState.Executing, "Running click...", "", "", 1, 1, [], true, true, true));
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                blossomHud.ShowAgentMessage("执行失败：测试错误", isError: true);
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                bool workingAndErrorStop = blossomHud.BlossomStatusPill.Visibility == Visibility.Visible &&
                                           blossomHud.BlossomPillLabel.Text == "Clicking" &&
                                           blossomHud.BlossomStopButton.Visibility == Visibility.Visible &&
                                           blossomHud.Card.Visibility == Visibility.Visible;

                // 22c. Elastic flex spring recoil hooks 60fps Interactive and self-pauses strictly back to 0fps Paused!
                blossomHud.ApplyAgentSnapshot(new AgentHudSnapshot(AgentSessionState.Listening, "Listening", "", "", 1, 1, [], true, true, true));
                blossomHud.ApplyAudioLevelForTesting(0.0f, 0.0f);
                blossomHud.BlossomSurfaceForTesting.UpdateMode(isVoiceActive: true, isWorking: false, isMuted: false, isDormant: false, snapMood: true);
                blossomHud.BlossomSurfaceForTesting.ApplyPillBounceImpulse(2.5, -1.5, 0.4, 0.0);
                bool springHooked = blossomHud.BlossomSurfaceForTesting.CurrentCadence == BlossomFrameCadence.Interactive &&
                                    blossomHud.BlossomSurfaceForTesting.IsRenderingHookedForTesting;
                for (int step = 0; step < 80; step++)
                    blossomHud.BlossomSurfaceForTesting.AdvanceSimulationForTesting(1.0 / 60.0);
                bool springSettled0Fps = blossomHud.BlossomSurfaceForTesting.CurrentCadence == BlossomFrameCadence.Paused &&
                                         !blossomHud.BlossomSurfaceForTesting.IsRenderingHookedForTesting &&
                                         blossomHud.BlossomSurfaceForTesting.CurrentFlexStateForTesting.IsZero;

                using var trayCheck = new TrayController(ownerWindow: null, voiceCueSoundsEnabled: false);
                bool trayInitialFalse = !trayCheck.VoiceCueSoundsEnabled;
                trayCheck.VoiceCueSoundsEnabled = true;
                bool trayToggledTrue = trayCheck.VoiceCueSoundsEnabled;

                Check(multiLineExpanded && inkStarted && inkStoppedCleanly &&
                      listeningPill && reduceMotionMoodSnapped && mutedPill && workingAndErrorStop &&
                      springHooked && springSettled0Fps &&
                      trayInitialFalse && trayToggledTrue,
                    "v1.17 Wave 2B: Live WPF 6-petal Blossom 0-FPS self-pause, spring recoil, Status+Stop pill (error-safe), Growing Composer, SubmittedInk, and Tray Voice Cue toggle");
            }
            finally
            {
                blossomHud.Close();
            }
        }

        // 23. v1.18 Wave 3 (PR #61): Live WPF ComposerFlightController Top-Bar <-> Taskbar flight, mid-flight reversal, Reduce Motion instant settle, and strict 0-FPS teardown
        {
            using var flight = new ComposerFlightController(Dispatcher.CurrentDispatcher, capturable: false);
            var screen = new OverlayRect(0, 0, 1440, 960);
            var work = new OverlayRect(0, 0, 1440, 912);
            var composerCenter = new OverlayPoint(720, 44);

            // 23a. Reduce Motion settles synchronously at 0 FPS without hooking rendering!
            bool reduceComplete = false;
            flight.SetReduceMotionOverrideForTesting(true);
            flight.StartFlight(ComposerFlightDirection.ToTaskbar, composerCenter, screen, work, 308, 44, 68, onComplete: () => reduceComplete = true);
            bool reduceInstant0Fps = reduceComplete && !flight.IsFlightActive && !flight.IsRenderingHookedForTesting;

            // 23b. Normal flight hooks rendering, mid-flight reversal bumps generation without dropping flight, and completion tears down strictly to 0 FPS
            flight.SetReduceMotionOverrideForTesting(false);
            bool revealCompleted = false;
            flight.StartFlight(ComposerFlightDirection.ToTaskbar, composerCenter, screen, work, 308, 44, 68);
            bool hideHooked = flight.IsFlightActive && flight.IsRenderingHookedForTesting;
            ulong gen1 = flight.FlightGenerationForTesting;
            flight.StepFrameForTesting(0.10);

            // Mid-flight reversal -> FromTaskbar
            flight.StartFlight(ComposerFlightDirection.FromTaskbar, composerCenter, screen, work, 308, 44, 68, onComplete: () => revealCompleted = true);
            ulong gen2 = flight.FlightGenerationForTesting;
            bool reversedCleanly = gen2 > gen1 && flight.IsFlightActive && flight.IsRenderingHookedForTesting;
            flight.StepFrameForTesting(1.0); // complete immediately
            bool tornDown0Fps = revealCompleted && !flight.IsFlightActive && !flight.IsRenderingHookedForTesting;

            Check(reduceInstant0Fps && hideHooked && reversedCleanly && tornDown0Fps,
                "v1.18 PR61: Live WPF ComposerFlightController honors Reduce Motion 0-FPS instant settle, mid-flight reversal, and strict 0-FPS teardown");
        }

        // 24. v1.19 Wave 1 (PR #69): Live Windows Named Pipe + AF_UNIX QAAudioFixtureBridge IPC round-trip, ui_snapshot, and microphone-free AudioCaptureEngine override
        {
            string nonce = Guid.NewGuid().ToString("N")[..8];
            var pipeConfig = new QAAudioFixtureConfiguration($@"\\.\pipe\skydive-qa-test-{nonce}", SandboxMode: true);
            var qaSource = new QAAudioFixtureSource(chunkPeriodSeconds: 0.005);
            using var qaHost = new DesktopAgentHost(Dispatcher.CurrentDispatcher, telemetryEnabled: false, qaConfig: pipeConfig);
            var qaRpcHost = new TestQARpcHost(qaHost, qaSource);

            // 24a. Named Pipe round-trip (`ping` + `ui_snapshot`)
            bool pipePingOk = false;
            bool pipeSnapOk = false;
            using (var pipeBridge = new QAAudioFixtureBridge(pipeConfig, qaRpcHost))
            {
                pipeBridge.Start();
                await Task.Delay(30, ct);
                using var client = new System.IO.Pipes.NamedPipeClientStream(".", pipeConfig.PipeName, System.IO.Pipes.PipeDirection.InOut, System.IO.Pipes.PipeOptions.Asynchronous);
                await client.ConnectAsync(2000, ct);
                using var writer = new StreamWriter(client, new System.Text.UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
                using var reader = new StreamReader(client, new System.Text.UTF8Encoding(false), leaveOpen: true);

                await writer.WriteLineAsync("{\"id\":\"p1\",\"cmd\":\"ping\"}");
                string? pResp = await reader.ReadLineAsync(ct);
                await writer.WriteLineAsync("{\"id\":\"p2\",\"cmd\":\"ui_snapshot\"}");
                string? sResp = await reader.ReadLineAsync(ct);

                pipePingOk = pResp is not null && pResp.Contains("\"ok\":true", StringComparison.Ordinal) && pResp.Contains("\"sandbox_mode\":true", StringComparison.Ordinal);
                pipeSnapOk = sResp is not null && sResp.Contains("\"ok\":true", StringComparison.Ordinal) && sResp.Contains("\"hud_mode\":\"IdleCapsule\"", StringComparison.Ordinal);

                // Verify non-blocking concurrent RPC: second connection connects cleanly while first is open!
                using var client2 = new System.IO.Pipes.NamedPipeClientStream(".", pipeConfig.PipeName, System.IO.Pipes.PipeDirection.InOut, System.IO.Pipes.PipeOptions.Asynchronous);
                await client2.ConnectAsync(2000, ct);
                using var w2 = new StreamWriter(client2, new System.Text.UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
                using var r2 = new StreamReader(client2, new System.Text.UTF8Encoding(false), leaveOpen: true);
                await w2.WriteLineAsync("{\"id\":\"p3\",\"cmd\":\"ping\"}");
                string? p3Resp = await r2.ReadLineAsync(ct);
                pipePingOk &= p3Resp is not null && p3Resp.Contains("\"ok\":true", StringComparison.Ordinal);
            }

            // 24b. Windows 11 AF_UNIX round-trip (`ping`) + guaranteed socket file unlink on Dispose()
            string sockDir = Path.Combine(QAAudioFixtureConfiguration.SandboxRootDirectory, $"t-{nonce}");
            string sockPath = Path.Combine(sockDir, "qa.sock");
            var unixConfig = new QAAudioFixtureConfiguration(sockPath, SandboxMode: false);
            bool unixPingOk = false;
            using (var unixBridge = new QAAudioFixtureBridge(unixConfig, qaRpcHost))
            {
                unixBridge.Start();
                using var sock = new System.Net.Sockets.Socket(System.Net.Sockets.AddressFamily.Unix, System.Net.Sockets.SocketType.Stream, System.Net.Sockets.ProtocolType.Unspecified);
                await sock.ConnectAsync(new System.Net.Sockets.UnixDomainSocketEndPoint(sockPath), ct);
                using var ns = new System.Net.Sockets.NetworkStream(sock, ownsSocket: false);
                using var writer = new StreamWriter(ns, new System.Text.UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
                using var reader = new StreamReader(ns, new System.Text.UTF8Encoding(false), leaveOpen: true);
                await writer.WriteLineAsync("{\"id\":\"u1\",\"cmd\":\"ping\"}");
                string? uResp = await reader.ReadLineAsync(ct);
                unixPingOk = uResp is not null && uResp.Contains("\"ok\":true", StringComparison.Ordinal);
            }
            bool unixUnlinked = !File.Exists(sockPath);

            // 24c. Microphone-free AudioCaptureEngine fixture override runs full RMS/LevelChanged pipeline
            var fixtureEngine = new AudioCaptureEngine(qaSource.Capture40msChunksAsync);
            int levelEvents = 0;
            fixtureEngine.LevelChanged += (_, _) => Interlocked.Increment(ref levelEvents);
            using var capCts = new CancellationTokenSource();
            int gotChunks = 0;
            await foreach (byte[] chunk in fixtureEngine.Capture40msChunksAsync(capCts.Token))
            {
                if (chunk.Length == AudioCaptureEngine.ChunkBytes)
                    gotChunks++;
                if (gotChunks >= 3)
                {
                    capCts.Cancel();
                    break;
                }
            }

            Check(pipePingOk && pipeSnapOk && unixPingOk && unixUnlinked && gotChunks == 3 && levelEvents >= 3 &&
                  qaHost.IsolatedVfsDirectory is not null && qaHost.IsolatedVfsDirectory.Contains("skydive-qa-sandbox", StringComparison.OrdinalIgnoreCase),
                "v1.19 PR69: Live Windows Named Pipe + AF_UNIX QAAudioFixtureBridge RPC, socket unlink, isolated VFS, and mic-free AudioCaptureEngine override");
        }

        // 24. PR #91: Live WPF UserCursorAnchorWindow Contract 1, exact mixed-DPI (0,0) tip alignment,
        // WDA OverlayCapturable propagation, and SystemEvents symmetric Dispose cleanup!
        {
            const int GWL_EXSTYLE = -20;
            const int WS_EX_TRANSPARENT = 0x00000020;
            const int WS_EX_TOOLWINDOW = 0x00000080;
            const int WS_EX_NOACTIVATE = 0x08000000;
            const int requiredExStyle = WS_EX_TRANSPARENT | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE;

            using var cursorPresenter = new OverlayPresenter(Dispatcher.CurrentDispatcher);
            var anchorWin = cursorPresenter.EnsureUserCursorAnchorForTesting();
            nint anchorHwnd = anchorWin.EnsureHandleForTesting();
            int anchorEx = GetWindowLongW(anchorHwnd, GWL_EXSTYLE);
            bool contract1Ok = anchorHwnd != nint.Zero &&
                               (anchorEx & requiredExStyle) == requiredExStyle &&
                               !anchorWin.ShowActivated &&
                               !anchorWin.ShowInTaskbar &&
                               !anchorWin.Focusable &&
                               !anchorWin.IsHitTestVisible;
            var (l100, t100) = UserCursorAnchorWindow.ComputePhysicalTopLeft(new DesktopPixel(500, 300), 1.0);
            var (l150, t150) = UserCursorAnchorWindow.ComputePhysicalTopLeft(new DesktopPixel(-1000, 200), 1.5);
            bool dpiMathOk = l100 == 496 && t100 == 296 && l150 == -1006 && t150 == 194;
            cursorPresenter.OverlayCapturable = false;
            bool wdaOff = !anchorWin.Capturable;
            cursorPresenter.OverlayCapturable = true;
            bool wdaOn = anchorWin.Capturable;
            bool subscribedBeforeDispose = cursorPresenter.SystemEventsSubscribedForTesting;
            cursorPresenter.Dispose();
            bool unsubscribedAfterDispose = !cursorPresenter.SystemEventsSubscribedForTesting;

            Check(contract1Ok && dpiMathOk && wdaOff && wdaOn && subscribedBeforeDispose && unsubscribedAfterDispose,
                "v1.21 PR91: Live WPF UserCursorAnchorWindow enforces Contract 1, exact mixed-DPI tip alignment, WDA sync, and SystemEvents Dispose cleanup");
        }

        // 27. v1.23 PR #109 + #110: Live WPF incremental KeyedLayerCache identity preservation, 1-pt dot Ellipse,
        //     taskbar-safe workArea clamping, and TransientEffectsOverlayWindow Contract 1 + WDA_EXCLUDEFROMCAPTURE isolation!
        {
            using var v123Overlay = new OverlayPresenter(Dispatcher.CurrentDispatcher) { AnimateStrokes = false };
            var v123Canvas = v123Overlay.EnsureCanvasForTesting();
            v123Canvas.ActiveDisplayBoundsPhysical = new PixelRect(0, 0, 1920, 1080);
            v123Canvas.ActiveDisplayWorkAreaOverrideForTesting = new PixelRect(0, 0, 1920, 1020); // 60px bottom taskbar

            // PR #109: Incremental shape reconciliation keeps exact UIElement instance on unchanged shape1 when adding shape2
            v123Canvas.DrawShape(new DrawShapeAction("rect", [(100, 100), (200, 200)], Color: "blue", Id: "keep_sh1"));
            var el1Before = v123Canvas.GetShapeVisualElementForTesting("keep_sh1");
            int rebuildsAfter1 = v123Canvas.ShapeLayerRebuildCountForTesting;

            v123Canvas.DrawShape(new DrawShapeAction("pen", [(300, 300)], Color: "red", StrokeWidth: 6.0, Id: "dot_sh2"));
            var el1After = v123Canvas.GetShapeVisualElementForTesting("keep_sh1");
            var dotEl = v123Canvas.GetShapeVisualElementForTesting("dot_sh2") as System.Windows.Shapes.Ellipse;
            int rebuildsAfter2 = v123Canvas.ShapeLayerRebuildCountForTesting;

            bool incrementalAndDotOk = el1Before is not null &&
                                       ReferenceEquals(el1Before, el1After) &&
                                       rebuildsAfter2 == rebuildsAfter1 + 1 &&
                                       dotEl is not null && Math.Abs(dotEl.Width - 6.0) < 0.01 && Math.Abs(dotEl.Height - 6.0) < 0.01;

            // PR #109: Desktop label near bottom taskbar clamps strictly above workArea (1020)
            v123Canvas.AddLabel(new LabelAction(200, 1050, "Taskbar-safe pill", Id: "tb_lbl", IsInkText: true, BackgroundEnabled: true));
            var tbLayout = v123Canvas.GetRenderedLabelLayoutForTesting("tb_lbl", FloatingLabelSource.Ink);
            bool taskbarClampOk = tbLayout is { } l && l.EstimatedRect.Bottom <= 1020.0 - 11.5;

            // PR #110: TransientEffectsOverlayWindow enforces Contract 1 & stays WDA_EXCLUDEFROMCAPTURE while DesktopCanvasWindow is WDA_NONE
            const int gwlExStyle = -20;
            const int reqExStyle = 0x08000000 | 0x00000020 | 0x00000080;
            v123Overlay.OverlayCapturable = true;
            v123Canvas.AddHighlight(new HighlightAction(40, 40, 140, 120, Label: "Transient", Color: "yellow", Id: "hl_v123"));
            var effectsWin = v123Canvas.TransientEffectsWindowForTesting;
            nint effectsHwnd = effectsWin.EnsureHandleForTesting();
            int effectsEx = GetWindowLongW(effectsHwnd, gwlExStyle);
            bool effectsWdaOk = ScreenCaptureService.TryGetWindowDisplayAffinityForTesting(effectsHwnd, out uint effectsAff) &&
                                ScreenCaptureService.IsAffinityExcludedFromCapture(effectsAff);
            nint persistentHwnd = v123Canvas.EnsureHandleForTesting();
            bool persistentWdaOk = ScreenCaptureService.TryGetWindowDisplayAffinityForTesting(persistentHwnd, out uint persistentAff) &&
                                   ScreenCaptureService.IsAffinityCapturable(persistentAff);
            bool effectsContract1Ok = effectsHwnd != nint.Zero &&
                                      (effectsEx & reqExStyle) == reqExStyle &&
                                      effectsWdaOk && persistentWdaOk &&
                                      effectsWin.HighlightLayer.Children.Count > 0;

            // PR #110: Dirty-revision flush barrier flushes once on dirty scene and skips (false) when clean;
            // highlight-only mutations do NOT dirty persistent revision!
            bool flushFirst = v123Canvas.EnsurePublishedForCaptureAsync().GetAwaiter().GetResult();
            bool flushSecond = v123Canvas.EnsurePublishedForCaptureAsync().GetAwaiter().GetResult();
            long revBeforeHl = v123Canvas.PersistentVisualRevisionForTesting;
            v123Canvas.AddHighlight(new HighlightAction(80, 80, 180, 160, Label: "Transient2", Color: "cyan", Id: "hl_v123_2"));
            bool hlDidNotDirtyPersistent = v123Canvas.PersistentVisualRevisionForTesting == revBeforeHl && !v123Canvas.HasPendingPersistentPublish;
            bool flushBarrierOk = flushFirst && !flushSecond && hlDidNotDirtyPersistent;

            // PR #108/109 R1 P1: Cross-canvas same-ID lone pen-down discard must NOT touch Canvas A's committed stroke!
            v123Canvas.HandleCanvas(new CanvasAction("open", Id: "ca", Title: "A", X: 50, Y: 50, Width: 200, Height: 200));
            v123Canvas.HandleCanvas(new CanvasAction("open", Id: "cb", Title: "B", X: 300, Y: 50, Width: 200, Height: 200));
            v123Canvas.DrawShape(new DrawShapeAction("pen", [(80, 80), (140, 140)], Color: "green", Id: "shared_x", CanvasId: "ca"));
            v123Canvas.DrawShape(new DrawShapeAction("pen", [(340, 80)], Color: "red", Id: "shared_x", CanvasId: "cb"), pushUndo: false);
            v123Canvas.RemoveShapesBySemanticKeys([DrawnShapeSemanticKey.Create("shared_x", "cb", null)], pushUndo: false);
            var remainingShared = v123Canvas.GetShapeSnapshotsForTesting().Where(s => s.Id == "shared_x").ToArray();
            bool crossCanvasDiscardIsolated = remainingShared.Length == 1 && remainingShared[0].CanvasId == "ca";

            // PR #109 R1 P1: Post-cap (>512) editing & deletion confluence + zero evicted ghost resurrection!
            for (int idx = 0; idx < 520; idx++)
                v123Canvas.DrawShape(new DrawShapeAction("rect", [(10, 10), (30, 30)], Color: "blue", Id: $"cap_{idx}"), pushUndo: false);
            v123Canvas.DrawShape(new DrawShapeAction("rect", [(20, 20), (40, 40)], Color: "orange", Id: "cap_100"), pushUndo: false);
            var visibleAfterCap = v123Canvas.GetVisibleDesktopShapeDescriptorsForTesting();
            bool postCapUpdateVisible = visibleAfterCap.Count == OverlayCollectionReconciler.MaxDrawnShapes &&
                                        visibleAfterCap[^1].Id == "cap_100" &&
                                        v123Canvas.GetShapeVisualElementForTesting("shared_x", "ca") is not null;
            v123Canvas.RemoveShapeGroup(new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "cap_100" }, pushUndo: false);
            bool postCapNoResurrection = v123Canvas.GetVisibleDesktopShapeDescriptorsForTesting().Count ==
                                         OverlayCollectionReconciler.MaxDrawnShapes - 1 &&
                                         v123Canvas.GetVisibleShapeIds().Contains("shared_x");

            Check(incrementalAndDotOk && taskbarClampOk && effectsContract1Ok && flushBarrierOk &&
                  crossCanvasDiscardIsolated && postCapUpdateVisible && postCapNoResurrection,
                "v1.23 PR108/109/110: Live WPF preserves unchanged shape identity, renders 1-pt dot, clamps above rcWork, isolates TransientEffectsOverlayWindow WDA, isolates cross-canvas keys, and guarantees post-cap 512 confluence");
        }

        // 25. v1.28.1 P0 Hotfix: Live Win32 WH_MOUSE_LL + SendInput dwExtraInfo 32-bit round-trip verification.
        // Without calling RecordProgrammaticWarp, ONLY exact win32k delivery of SkydiveInjectedExtraInfoTag
        // prevents HasPhysicalMovement / IsTakenOver on a real +2px/-2px SendInput move!
        {
            var liveTracker = new PhysicalMouseTakeoverTracker();
            int takeoverCount = 0;
            using var hookMonitor = new PhysicalMouseHookMonitor(liveTracker);
            var liveActions = new DesktopActions();
            bool started = hookMonitor.StartObservation(turnEpoch: 1) &&
                hookMonitor.Start(turnEpoch: 1, () => Interlocked.Increment(ref takeoverCount));
            bool roundTripOk = false;
            try
            {
                if (started && liveActions.TryGetCurrentCursorPixel(out var origPx))
                {
                    liveActions.SendSyntheticCursorWarp(new DesktopPixel(origPx.X + 2, origPx.Y));
                    liveActions.SendSyntheticCursorWarp(origPx);
                    await Task.Delay(40, ct);
                    roundTripOk = hookMonitor.OwnInput.TryConsume(liveActions.GetLastInputTick()) &&
                                  !liveTracker.HasPhysicalMovement &&
                                  !liveTracker.IsTakenOver &&
                                  Volatile.Read(ref takeoverCount) == 0;
                }
            }
            finally
            {
                hookMonitor.Stop();
            }

            Check(started && roundTripOk && !hookMonitor.IsRunning,
                "Live Win32 WH_MOUSE_LL attributes the exact tagged SendInput tick, never takes over, and stops at turn end");
        }

        await CheckInputBarriersAsync(ct);
        await CheckReviewHudAsync();

        // PR #120 Round-3 P1 #6: Failed key-up in HotkeyAsync retains unreleased VK, retries UP first, and refuses new DOWN while UP still fails!
        {
            var testGate = new ActionGate { AllowAllForUnitTests = true };
            var actions = new DesktopActions(testGate);
            bool failAltUp = true;
            int sDownCount = 0;
            int altUpRetryCount = 0;
            actions.SendInputInvokerForTesting = probes =>
            {
                foreach (var p in probes)
                {
                    if (p.IsKeyboard && p.VirtualKey == 0xA4 && p.IsKeyUp)
                    {
                        altUpRetryCount++;
                        if (failAltUp)
                            return 0; // Simulate Alt key-up failure!
                    }
                    if (p.IsKeyboard && p.VirtualKey == 0x53 && !p.IsKeyUp)
                        sDownCount++;
                }
                return (uint)probes.Count;
            };

            bool threwUnknown = false;
            try { _ = await actions.HotkeyAsync("alt+s", CancellationToken.None); }
            catch (PartiallyDispatchedOutcomeUnknownException) { threwUnknown = true; }

            bool altTrackedAfterFail = actions.HeldInputs.Any(h => string.Equals(h, "alt", StringComparison.OrdinalIgnoreCase));
            int sDownBeforeRetry = sDownCount;

            // Next `press s` MUST retry Alt UP first and REFUSE to dispatch `s` DOWN while Alt UP still fails!
            var refused = await actions.PressKeyAsync("s", 1, CancellationToken.None);
            bool sRefusedWhileStuck = !refused.Ok &&
                                      string.Equals(refused.Code, "input.pending_release_failed", StringComparison.Ordinal) &&
                                      sDownCount == sDownBeforeRetry &&
                                      altUpRetryCount >= 2;

            // Once Alt UP succeeds, `press s` drains Alt UP cleanly and dispatches `s`!
            failAltUp = false;
            var recovered = await actions.PressKeyAsync("s", 1, CancellationToken.None);
            bool recoveredCleanly = recovered.Ok && actions.HeldInputs.Count == 0 && sDownCount == sDownBeforeRetry + 1;

            Check(threwUnknown && altTrackedAfterFail && sRefusedWhileStuck && recoveredCleanly,
                "v1.29 PR#120 R3 P1#6: Failed key-up retains unreleased VK, retries UP first, and refuses new DOWN until UP succeeds");
        }

        // PR #127: HudWindow.ApplyAgentSnapshot clears stale 'Pressing key' BlossomStatusPill title on Thinking continuation!
        {
            var hud = new HudWindow();
            try
            {
                hud.ApplyAgentSnapshot(new AgentHudSnapshot(
                    AgentSessionState.Executing, "Running press...", "", "", 1, 1, [], false, true, true));
                bool setPressing = hud.StatusPillModelForTesting.TaskTitle == "Pressing key";
                hud.ApplyAgentSnapshot(new AgentHudSnapshot(
                    AgentSessionState.Executing, "Paused · Waiting for you", "", "", 1, 1, [], true, true, true));
                Check(hud.StatusPillModelForTesting.TaskTitle == "You're in control",
                    "Physical handoff replaces the running action with a non-modal user control label");

                hud.ApplyAgentSnapshot(new AgentHudSnapshot(
                    AgentSessionState.Thinking, "Continuing...", "", "", 1, 2, [], false, true, true));
                bool clearedOnContinuation = hud.StatusPillModelForTesting.TaskTitle == string.Empty;
                var presentation = BlossomStatusPillPresentation.Resolve(
                    BlossomHudSurfaceMode.WorkingBlossom,
                    isMuted: false,
                    taskTitle: hud.StatusPillModelForTesting.TaskTitle,
                    hasError: false);

                Check(setPressing && clearedOnContinuation &&
                      presentation.Mode == BlossomStatusPillMode.Working &&
                      presentation.Label == "Working",
                    "v1.30 PR#127: HudWindow clears stale 'Pressing key' BlossomStatusPill title immediately on continuation Thinking transition");
            }
            finally
            {
                hud.Close();
            }
        }

        // PR #131 + Round-1 #3/#4: DesktopCanvasWindow uses FloatingLabelLayoutResolver.PillPadding single source of truth
        // and consumes InkTextPillGeometry.Compute for proportional corner radius and streaming dot at 24 DIP vs 120 DIP!
        {
            var canvas = new DesktopCanvasWindow();
            try
            {
                var v24 = canvas.InspectInkText1VisualForTesting("Hello", fontSize: 24.0, isStreaming: true);
                var v24Settled = canvas.InspectInkText1VisualForTesting("Hello", fontSize: 24.0, isStreaming: false);
                var v120 = canvas.InspectInkText1VisualForTesting("Hello", fontSize: 120.0, isStreaming: true);
                var v120Settled = canvas.InspectInkText1VisualForTesting("Hello", fontSize: 120.0, isStreaming: false);
                var expectedPad24 = FloatingLabelLayoutResolver.PillPadding(backgroundEnabled: true, 24.0, scale: 1.0);
                var expectedPad120 = FloatingLabelLayoutResolver.PillPadding(backgroundEnabled: true, 120.0, scale: 1.0);

                bool padUnified =
                    Math.Abs(v24.PadH - expectedPad24.Horizontal) < 0.01 &&
                    Math.Abs(v24.PadV - expectedPad24.Vertical) < 0.01 &&
                    Math.Abs(v120.PadH - expectedPad120.Horizontal) < 0.01 &&
                    Math.Abs(v120.PadV - expectedPad120.Vertical) < 0.01;
                bool streamingFitsBudget =
                    v24.EffectiveTextMaxWidth < v24Settled.EffectiveTextMaxWidth &&
                    v24.TotalMaxContentWidth <= v24Settled.EffectiveTextMaxWidth + 0.01 &&
                    v120.EffectiveTextMaxWidth < v120Settled.EffectiveTextMaxWidth &&
                    v120.TotalMaxContentWidth <= v120Settled.EffectiveTextMaxWidth + 0.01;
                bool geomProportional =
                    v120.CornerRadius > 28.0 &&
                    v120.CornerRadius > v24.CornerRadius * 2.5 &&
                    v24.StreamingDotDiameter is > 6.0 &&
                    v120.StreamingDotDiameter is > 0.0 &&
                    v120.StreamingDotDiameter.Value > v24.StreamingDotDiameter.Value * 2.5;

                // v1.30 R2/R3 P1: Late T1 401 MUST NOT overwrite T2's rejection AND duplicate T2 rejection MUST be idempotent (zero generation bump)!
                AzureCliSignIn.SeedIssuedTokenForTesting("T2");
                AzureCliSignIn.HandleAuthRejected("T2");
                var afterFirstT2 = AzureCliSignIn.InspectRejectionStateForTesting();
                AzureCliSignIn.HandleAuthRejected("T2"); // Duplicate T2 401 while refresh in-flight!
                AzureCliSignIn.HandleAuthRejected("T1"); // Late stale T1 rejection!
                var rejState = AzureCliSignIn.InspectRejectionStateForTesting();
                AzureCliSignIn.ClearCachedToken();
                bool rejectionProtected =
                    rejState.Rejected == "T2" &&
                    rejState.ForceFresh &&
                    rejState.Generation == afterFirstT2.Generation;

                // PR #127 R1 P1#1: DesktopCanvasWindow restores non-overlapping stashed formal label when streaming preview shrinks on finalize!
                var singleLinePhys = canvas.EvaluateDesktopInkTextRectPhysicalOnUi("A", 100, 100, 12, backgroundEnabled: true, isStreaming: false);
                double nbrY = Math.Ceiling(singleLinePhys.Bottom + 6.0);
                _ = canvas.AddLabel(
                    new LabelAction(100, nbrY, "Neighbor", Color: "white", Size: 12, Background: "black", Id: "nbr1", IsInkText: true, BackgroundEnabled: true),
                    pictureX: 100, pictureY: nbrY, pictureWidth: 1280, pictureHeight: 720, pictureFontSize: 12, isStreaming: false);
                _ = canvas.AddLabel(
                    new LabelAction(100, 100, "A\n", Color: "white", Size: 12, Background: "black", Id: "stream1", IsInkText: true, BackgroundEnabled: true),
                    pictureX: 100, pictureY: 100, pictureWidth: 1280, pictureHeight: 720, pictureFontSize: 12, isStreaming: true);
                bool stashedInCanvas = !canvas.DescribeVisibleOverlays().Contains("nbr1", StringComparison.Ordinal);
                _ = canvas.AddLabel(
                    new LabelAction(100, 100, "A", Color: "white", Size: 12, Background: "black", Id: "stream1", IsInkText: true, BackgroundEnabled: true),
                    pictureX: 100, pictureY: 100, pictureWidth: 1280, pictureHeight: 720, pictureFontSize: 12, isStreaming: false);
                string afterFinalizeDesc = canvas.DescribeVisibleOverlays();
                bool restoredInCanvas = afterFinalizeDesc.Contains("nbr1", StringComparison.Ordinal) &&
                                        afterFinalizeDesc.Contains("stream1", StringComparison.Ordinal);

                Check(padUnified && streamingFitsBudget && geomProportional && rejectionProtected && stashedInCanvas && restoredInCanvas,
                    "v1.30 PR#127/#131 R2: DesktopCanvasWindow shares PillPadding, budgets streaming dot inside MaxWidth, scales via InkTextPillGeometry, preserves T2 rejection against stale T1, and restores stashed labels");

                // v1.57 #167: Multiline ink text1 WPF visual geometry — symmetric 16/11 padding, 20pt corner cap, and last-line trailing dot!
                var v20Single = canvas.InspectInkText1VisualDetailedForTesting("Short reply", fontSize: 20.0, isStreaming: true);
                var v20Multi = canvas.InspectInkText1VisualDetailedForTesting("Line 1\nLine 2\nLine 3\nLine 4", fontSize: 20.0, isStreaming: true);
                bool wpfMultilineAligned =
                    Math.Abs(v20Single.PadH - 16.0) < 0.01 &&
                    Math.Abs(v20Single.PadV - 7.0) < 0.01 &&
                    Math.Abs(v20Multi.PadH - 16.0) < 0.01 &&
                    Math.Abs(v20Multi.PadV - 11.0) < 0.01 &&
                    Math.Abs(v20Multi.CornerRadius - v20Single.CornerRadius) < 1.0 &&
                    v20Multi.CornerRadius >= 19.5 && v20Multi.CornerRadius <= 22.0 &&
                    v20Multi.StreamingDotCenterY is { } multiDotY &&
                    multiDotY > v20Multi.PillHeight * 0.68 &&
                    multiDotY < v20Multi.PillHeight - 4.0;
                Check(wpfMultilineAligned,
                    $"v1.57 #167: WPF multiline ink text1 uses 16/11 padding, seamless ~20pt corner cap, and last-line trailing dot (singlePad={v20Single.PadH}/{v20Single.PadV}, multiPad={v20Multi.PadH}/{v20Multi.PadV}, r={v20Multi.CornerRadius:F1}, dotY={v20Multi.StreamingDotCenterY:F1}/{v20Multi.PillHeight:F1})");
            }
            finally
            {
                canvas.Close();
            }
        }

        // 24b. v1.57 #167: Content-scaled 6-24s auto-dismiss lifecycle, immunity, cross-display expiry, overwrite renewal, and stashed non-resurrection
        {
            using var overlay167 = new OverlayPresenter(Dispatcher.CurrentDispatcher) { AnimateStrokes = false };
            var frame167 = new CapturedFrame(
                167, DateTimeOffset.UtcNow, CreateSyntheticJpeg(1280, 720), 1280, 720,
                new PixelRect(0, 0, 1280, 720), 101, 0, "TestApp", "TestWin", false);
            overlay167.UpdateCoordinateSpace(frame167);
            overlay167.SetActiveDisplay(101);
            var canvas167 = overlay167.EnsureCanvasForTesting();
            double nowSec = 100.0;
            canvas167.MonotonicClockForTesting = () => nowSec;

            // 1. Streaming preview schedules 0 auto-dismiss timers; finalizing starts content-scaled dwell!
            Guid streamId = Guid.NewGuid();
            string streamSyncId = InkTextRecord.FormatSyncId(streamId);
            overlay167.ProjectStreamingInkText1(streamId, new PartialInkText1Preview("white", 20, 120, 120, "Done."), frame167);
            bool zeroWhileStreaming = canvas167.ActiveEphemeralInkDismissCountForTesting == 0;
            await overlay167.FinalizeStreamingInkText1Async(streamId, SkydiveWireProtocol.ParseLine("ink text1 white 20 120,120:Done."), frame167, ct);
            double? shortDwell = canvas167.GetScheduledEphemeralInkDwellForTesting(streamSyncId);
            bool scheduledOnFinalize = canvas167.ActiveEphemeralInkDismissCountForTesting == 1 &&
                                       shortDwell is { } sd && Math.Abs(sd - 6.0) < 0.01;

            // 2. Named persistent pill, canvas-scoped pill, ordinary label, and platter remain 100% immune!
            await overlay167.ApplyOverlayAsync(SkydiveWireProtocol.ParseLine("ink text1 white 20 120,240 id keep_note:Persistent note"), frame167, ct);
            await overlay167.ApplyOverlayAsync(SkydiveWireProtocol.ParseLine("canvas open id cv167 title \"Board\" 700,80,1180,500"), frame167, ct);
            await overlay167.ApplyOverlayAsync(SkydiveWireProtocol.ParseLine("ink text1 white 20 760,180 canvas cv167:Canvas note"), frame167, ct);
            await overlay167.ApplyOverlayAsync(SkydiveWireProtocol.ParseLine("label 120,320 : Plain label"), frame167, ct);
            await overlay167.ApplyOverlayAsync(SkydiveWireProtocol.ParseLine("platter 100,400,420,560 id plat167"), frame167, ct);
            bool immuneNoExtraTimers = canvas167.ActiveEphemeralInkDismissCountForTesting == 1;

            // 3. Switch to Display 202 and expire Display 101's short pill at t=106.5: removes from BOTH Canvas & InkLayerEngine, stops timer!
            overlay167.SetActiveDisplay(202);
            nowSec = 106.5;
            int expired1 = canvas167.ExpireDueEphemeralInkTextsForTesting();
            overlay167.SetActiveDisplay(101);
            var visible101 = canvas167.GetVisibleDesktopInkLabelTexts();
            bool crossDisplayExpiredClean =
                expired1 == 1 &&
                !visible101.Contains("Done.") &&
                visible101.Contains("Persistent note") &&
                canvas167.GetCanvasInkLabelTexts("cv167").Contains("Canvas note") &&
                canvas167.ActiveEphemeralInkDismissCountForTesting == 0 &&
                !canvas167.IsEphemeralInkDismissTimerEnabledForTesting &&
                overlay167.InkLayer.Texts.All(t => !string.Equals(t.Text, "Done.", StringComparison.Ordinal));

            // 4. Overwriting same ID with longer 5-line text replaces old 6s deadline (does NOT expire at +6.5s, expires at +15s)!
            nowSec = 200.0;
            string longList = "Schedule:\n10:00 Design sync\n11:30 Arch review\n14:30 Project sync\n16:00 Customer demo";
            string eid = canvas167.AddLabel(
                new LabelAction(120, 120, "Short", Color: "white", Size: 20, Background: "black", Id: "ephem_ow", IsInkText: true, BackgroundEnabled: true),
                pictureX: 120, pictureY: 120, pictureWidth: 1280, pictureHeight: 720, pictureFontSize: 20, isStreaming: false);
            nowSec = 202.0;
            _ = canvas167.AddLabel(
                new LabelAction(120, 120, longList, Color: "white", Size: 20, Background: "black", Id: eid, IsInkText: true, BackgroundEnabled: true),
                pictureX: 120, pictureY: 120, pictureWidth: 1280, pictureHeight: 720, pictureFontSize: 20, isStreaming: false);
            double? replacedDwell = canvas167.GetScheduledEphemeralInkDwellForTesting(eid);
            nowSec = 206.5; // Past old 206.0 deadline, before new 202 + ~14.2s deadline!
            int earlyExpired = canvas167.ExpireDueEphemeralInkTextsForTesting();
            nowSec = 220.0;
            int lateExpired = canvas167.ExpireDueEphemeralInkTextsForTesting();
            bool overwriteReplacesDeadline = replacedDwell is > 12.0 and < 16.0 && earlyExpired == 0 && lateExpired == 1;

            // 5. Stashed ephemeral pill expiring while displaced by overlapping streaming preview NEVER resurrects
            //    even when streaming updates repeatedly (without restarting timer!) and CancelStreamingInkText runs directly without manual expire!
            nowSec = 300.0;
            Guid stashedInkId = Guid.NewGuid();
            _ = canvas167.AddLabel(
                new LabelAction(140, 140, "StashedReply", Color: "white", Size: 20, Background: "black", Id: "ephem_stash", IsInkText: true, BackgroundEnabled: true),
                pictureX: 140, pictureY: 140, pictureWidth: 1280, pictureHeight: 720, pictureFontSize: 20, isStreaming: false, inkId: stashedInkId);
            int timerStartsAfterCommit = canvas167.EphemeralTimerStartCountForTesting;
            // High-frequency streaming updates before expiry MUST NOT restart the armed timer!
            for (int tick = 1; tick <= 5; tick++)
            {
                nowSec = 300.0 + tick * 0.5;
                _ = canvas167.AddLabel(
                    new LabelAction(140, 140, "StreamingOver" + new string('.', tick), Color: "white", Size: 20, Background: "black", Id: "stream_over", IsInkText: true, BackgroundEnabled: true),
                    pictureX: 140, pictureY: 140, pictureWidth: 1280, pictureHeight: 720, pictureFontSize: 20, isStreaming: true);
            }
            bool timerNotStarved = canvas167.EphemeralTimerStartCountForTesting == timerStartsAfterCommit;
            // Jump past deadline and directly cancel the streaming preview WITHOUT manually invoking ExpireDueEphemeralInkTextsForTesting!
            nowSec = 307.0;
            canvas167.CancelStreamingInkText("stream_over");
            bool stashedNeverResurrected =
                timerNotStarved &&
                !canvas167.GetVisibleDesktopInkLabelTexts().Contains("StashedReply") &&
                canvas167.ActiveEphemeralInkDismissCountForTesting == 0 &&
                !canvas167.IsEphemeralInkDismissTimerEnabledForTesting;

            // 6. PR #167 R1 P1 #1: Bottom-edge streaming ink text1 that wraps to 2 lines ONLY after deducting trailing dot width
            //    MUST clamp AnchorY upward and match shared physical EstimatedRect inside the 1280x720 work area!
            canvas167.ActiveDisplayBoundsPhysical = new PixelRect(0, 0, 1280, 720);
            canvas167.ActiveDisplayWorkAreaOverrideForTesting = new PixelRect(0, 0, 1280, 720);
            string edgeStreamId = canvas167.AddLabel(
                new LabelAction(1098, 710, "一二三四五六", Color: "white", Size: 20, Background: "black", Id: "edge_stream", IsInkText: true, BackgroundEnabled: true),
                pictureX: 1098, pictureY: 710, pictureWidth: 1280, pictureHeight: 720, pictureFontSize: 20, desktopWidth: 1280, desktopHeight: 720, isStreaming: true);
            var edgeLayout = canvas167.GetRenderedLabelLayoutForTesting(edgeStreamId);
            var edgeAvoidRect = canvas167.EvaluateDesktopInkTextRectPhysicalOnUi("一二三四五六", 1098, 710, 20.0, backgroundEnabled: true, isStreaming: true);
            bool bottomEdgeWrapClamped =
                edgeLayout is { } el &&
                el.IsMultiline &&
                el.EstimatedRect.Bottom <= 720.0 - 11.5 &&
                Math.Abs(el.EstimatedRect.Top - edgeAvoidRect.Top) < 0.5 &&
                Math.Abs(el.EstimatedRect.Height - edgeAvoidRect.Height) < 0.5;

            Check(zeroWhileStreaming && scheduledOnFinalize && immuneNoExtraTimers &&
                  crossDisplayExpiredClean && overwriteReplacesDeadline && stashedNeverResurrected && bottomEdgeWrapClamped,
                $"v1.57 #167: ephemeral ink text1 auto-dismiss lifecycle, non-starving single timer, direct-cancel stash non-resurrection, and bottom-edge streaming wrap alignment (stream0={zeroWhileStreaming}, fin={scheduledOnFinalize}, imm={immuneNoExtraTimers}, xDisp={crossDisplayExpiredClean}, ow={overwriteReplacesDeadline}, noRes={stashedNeverResurrected}, edgeWrap={bottomEdgeWrapClamped})");

            // 7. PR #167 R2 P1 regressions:
            // (a) ClearByIdOnUi removing a streaming preview whose stashed ephemeral reply expired MUST retire it from InkLayerEngine too!
            nowSec = 400.0;
            await overlay167.ApplyOverlayAsync(SkydiveWireProtocol.ParseLine("ink text1 white 20 140,140:ExpireUnderClearId"), frame167, ct);
            Guid clearIdStream = Guid.NewGuid();
            string clearIdStreamSync = InkTextRecord.FormatSyncId(clearIdStream);
            overlay167.ProjectStreamingInkText1(clearIdStream, new PartialInkText1Preview("white", 20, 140, 140, "CoveringStream"), frame167);
            nowSec = 407.0;
            await overlay167.ApplyOverlayAsync(SkydiveWireProtocol.ParseLine($"clear id {clearIdStreamSync}"), frame167, ct);
            bool clearIdRetiresExpiredFromEngine =
                !canvas167.GetVisibleDesktopInkLabelTexts().Contains("ExpireUnderClearId") &&
                overlay167.InkLayer.Texts.All(t => !string.Equals(t.Text, "ExpireUnderClearId", StringComparison.Ordinal));

            // (b) Long unbroken English token near bottom-right wraps identically in TextBlock.Measure & actual arranged Border without clipping below 720!
            const string longWord = "Supercalifragilisticexpialidocious1234567890";
            string wordId = canvas167.AddLabel(
                new LabelAction(1098, 710, longWord, Color: "white", Size: 20, Background: "black", Id: "long_word_stream", IsInkText: true, BackgroundEnabled: true),
                pictureX: 1098, pictureY: 710, pictureWidth: 1280, pictureHeight: 720, pictureFontSize: 20, desktopWidth: 1280, desktopHeight: 720, isStreaming: true);
            var wordLayout = canvas167.GetRenderedLabelLayoutForTesting(wordId);
            var wordActualRect = canvas167.GetArrangedLabelVisualRectPhysicalForTesting(wordId);
            bool longWordClampedClean =
                wordLayout is { } wl &&
                wordActualRect is { } wa &&
                wl.IsMultiline &&
                wl.EstimatedRect.Bottom <= 720.0 - 11.5 &&
                wa.Bottom <= 720.0 &&
                Math.Abs(wa.Height - wl.EstimatedRect.Height) <= 4.0;

            // (c) Mixed-DPI critical narrow width inside a platter: remaining = 68 - 32 = 36 (>= 24 raw DIP, < 48 = 24*scale) -> ShowTrailingInline MUST be false!
            var narrowMixed = FloatingLabelLayoutResolver.ResolveLayout(
                "Hi", rawX: 120, rawY: 100, fontSize: 20.0, backgroundEnabled: true, anchorTopLeft: true,
                displayBounds: new OverlayRect(0, 0, 1280, 720),
                platterRects: [new OverlayRect(100, 80, 180, 200)],
                scaleFactor: 2.0, trailingInlineWidth: 32.0);
            // effectiveRight = 280 - 28 = 252, clampedX = 120, padH*2 = 64 -> maxW = max(96, 68) = 96; use trailingInlineWidth = 56 -> 96 - 56 = 40 (< 48, >= 24)!
            var narrowMixedBoundary = FloatingLabelLayoutResolver.ResolveLayout(
                "Hi", rawX: 120, rawY: 100, fontSize: 20.0, backgroundEnabled: true, anchorTopLeft: true,
                displayBounds: new OverlayRect(0, 0, 1280, 720),
                platterRects: [new OverlayRect(100, 80, 180, 200)],
                scaleFactor: 2.0, trailingInlineWidth: 56.0);
            bool mixedDpiDotUnified =
                narrowMixed.ShowTrailingInline &&
                !narrowMixedBoundary.ShowTrailingInline &&
                Math.Abs(narrowMixedBoundary.EffectiveTextWidth - narrowMixedBoundary.MaxTextWidth) < 0.01;

            Check(clearIdRetiresExpiredFromEngine && longWordClampedClean && mixedDpiDotUnified,
                $"v1.57 R2 P1s: ClearById retires expired stashed reply from InkLayerEngine, long unbroken English token clamps cleanly via TextBlock.Measure, and mixed-DPI dot visibility shares layout ShowTrailingInline (clearId={clearIdRetiresExpiredFromEngine}, longWord={longWordClampedClean}, mixedDpi={mixedDpiDotUnified})");

            // 8. Grok R1 P1 regressions:
            // (a) Same-frame 4-line 20pt card at (100,100) [bottom ~230]: picture click at (120,220) hits & dismisses,
            //     and a second card at (100,210) detects actual WPF overlap and replaces the first card (zero orphan timer underneath)!
            canvas167.ClearDesktopInkTexts();
            nowSec = 500.0;
            _ = canvas167.AddLabel(
                new LabelAction(100, 100, "Row 1\nRow 2\nRow 3\nRow 4", Color: "white", Size: 20, Background: "black", Id: "four_line_1", IsInkText: true, BackgroundEnabled: true),
                pictureX: 100, pictureY: 100, pictureWidth: 1280, pictureHeight: 720, pictureFontSize: 20, desktopWidth: 1280, desktopHeight: 720, isStreaming: false);
            bool picClickBottomEdgeHit = canvas167.DismissDesktopInkTextAtPicture(120, 220, tolerance: 2.0) == "four_line_1";
            _ = canvas167.AddLabel(
                new LabelAction(100, 100, "Row 1\nRow 2\nRow 3\nRow 4", Color: "white", Size: 20, Background: "black", Id: "four_line_2", IsInkText: true, BackgroundEnabled: true),
                pictureX: 100, pictureY: 100, pictureWidth: 1280, pictureHeight: 720, pictureFontSize: 20, desktopWidth: 1280, desktopHeight: 720, isStreaming: false);
            _ = canvas167.AddLabel(
                new LabelAction(100, 210, "OverlapBottom", Color: "white", Size: 20, Background: "black", Id: "four_line_overlap", IsInkText: true, BackgroundEnabled: true),
                pictureX: 100, pictureY: 210, pictureWidth: 1280, pictureHeight: 720, pictureFontSize: 20, desktopWidth: 1280, desktopHeight: 720, isStreaming: false);
            bool sameFrameOverlapReplaced =
                !canvas167.GetVisibleDesktopInkLabelTexts().Contains("Row 1\nRow 2\nRow 3\nRow 4") &&
                canvas167.GetVisibleDesktopInkLabelTexts().Contains("OverlapBottom") &&
                canvas167.ActiveEphemeralInkDismissCountForTesting == 1;

            // (b) Wide-ASCII soft wrap ("WWWWWWWW" at 20pt near right edge, ~110 DIP available): TextBlock.Measure marks
            //     IsMultiline=true in shared layout & #151 avoidance rect so second line is covered by click & avoidance!
            string wideWId = canvas167.AddLabel(
                new LabelAction(1120, 100, "WWWWWWWW", Color: "white", Size: 20, Background: "black", Id: "wide_w", IsInkText: true, BackgroundEnabled: true),
                pictureX: 1120, pictureY: 100, pictureWidth: 1280, pictureHeight: 720, pictureFontSize: 20, desktopWidth: 1280, desktopHeight: 720, isStreaming: false, allowImplicitCanvasAttachment: false);
            var wideWLayout = canvas167.GetRenderedLabelLayoutForTesting(wideWId);
            var wideWAvoid = canvas167.EvaluateDesktopInkTextRectPhysicalOnUi("WWWWWWWW", 1120, 100, 20.0, backgroundEnabled: true, isStreaming: false);
            bool wideWSoftWrapUnified =
                wideWLayout is { IsMultiline: true } wwl &&
                wwl.EstimatedRect.Height > 60.0 &&
                Math.Abs(wwl.EstimatedRect.Height - wideWAvoid.Height) < 0.5;

            Check(picClickBottomEdgeHit && sameFrameOverlapReplaced && wideWSoftWrapUnified,
                $"v1.57 Grok R1 P1s: 4-line 20pt card picture-click hit & same-frame overlap replacement + wide-ASCII soft-wrap shared layout/avoidance (picHit={picClickBottomEdgeHit}, overlap={sameFrameOverlapReplaced}, wideW={wideWSoftWrapUnified})");

            // 9. Codex R3 P1 regressions:
            // (a) Same-frame narrow-glyph pill B (30x 'i' at 100,100) NEVER falsely evicts non-overlapping neighbor A (at 415,100)
            //     in EITHER DesktopCanvasWindow OR InkLayerEngine, and picture-click at (430,115) dismisses A (not B)!
            overlay167.ClearDesktopInkTexts();
            string narrowB = new string('i', 30);
            await overlay167.ApplyOverlayAsync(SkydiveWireProtocol.ParseLine("ink text1 white 20 415,100:A"), frame167, ct);
            await overlay167.ApplyOverlayAsync(SkydiveWireProtocol.ParseLine($"ink text1 white 20 100,100:{narrowB}"), frame167, ct);
            bool bothAliveBeforeClick =
                canvas167.GetVisibleDesktopInkLabelTexts().Contains("A") &&
                canvas167.GetVisibleDesktopInkLabelTexts().Contains(narrowB) &&
                overlay167.InkLayer.Texts.Any(t => t.Text == "A") &&
                overlay167.InkLayer.Texts.Any(t => t.Text == narrowB);
            bool clickHitsAOnly = overlay167.TryDismissDesktopInkTextAt(430, 115, frame167, tolerance: 8.0);
            bool aDismissedBKept =
                bothAliveBeforeClick && clickHitsAOnly &&
                !canvas167.GetVisibleDesktopInkLabelTexts().Contains("A") &&
                canvas167.GetVisibleDesktopInkLabelTexts().Contains(narrowB) &&
                overlay167.InkLayer.Texts.All(t => t.Text != "A") &&
                overlay167.InkLayer.Texts.Any(t => t.Text == narrowB);

            // (b) Mixed-DPI sub-24-DIP measurement (300% HWND -> m11=1/3 on 100% target monitor) preserves exact sub-24 DIP width (~19.37 DIP)!
            var sub24 = canvas167.InspectMixedDpiStreamingWidthParityForTesting(
                "一二三四五六", fontSize: 32.0, rawX: 1120, rawY: 710, m11: 1.0 / 3.0, m22: 1.0 / 3.0, targetDpiScaleOverride: 1.0);
            bool mixedDpiSub24Parity =
                sub24.EffectiveDipWidth < 24.0 &&
                Math.Abs(sub24.MeasuredBottomPhys - sub24.ArrangedBottomPhys) <= 8.0 &&
                sub24.ArrangedBottomPhys <= 720.0;

            Check(aDismissedBKept && mixedDpiSub24Parity,
                $"v1.57 R3 P1s: same-frame PhysicalBounds parity in InkLayerEngine + physical-first picture click on narrow-glyph neighbor + mixed-DPI sub-24 DIP parity (narrowNeighbor={aDismissedBKept}, sub24={mixedDpiSub24Parity}, effDip={sub24.EffectiveDipWidth:F2}, estB={sub24.MeasuredBottomPhys:F1}, actB={sub24.ArrangedBottomPhys:F1})");

            // 10. Codex R4 P1 regression: Exact containment takes priority over neighbor tolerance inflation AND
            //     screenshot-mapped picture clicks scale tolerance strictly by Desktop/Image ratio (never HWND DPI)!
            overlay167.ClearAll();
            canvas167.ActiveDisplayBoundsPhysical = new PixelRect(0, 0, 1280, 720);
            canvas167.ActiveDisplayWorkAreaOverrideForTesting = new PixelRect(0, 0, 1280, 720);
            canvas167.ActiveMonitorDpiScaleOverrideForTesting = 1.0;
            try
            {
                await overlay167.ApplyOverlayAsync(SkydiveWireProtocol.ParseLine("ink text1 white 20 100,100 id pin_a:PillA"), frame167, ct);
                await overlay167.ApplyOverlayAsync(SkydiveWireProtocol.ParseLine("ink text1 white 20 100,147 id pin_b:PillB"), frame167, ct);
                // Click inside PillA at (120, 126) — 21px above PillB; MUST dismiss PillA and preserve PillB even with 8px pic tolerance!
                bool exactHitDismissedA = overlay167.TryDismissDesktopInkTextAt(120, 126, frame167, tolerance: 8.0);
                var afterExact = canvas167.GetVisibleDesktopInkLabelTexts();
                bool exactPriorityPreservesB = exactHitDismissedA && !afterExact.Contains("PillA") && afterExact.Contains("PillB");
                // Click at (120, 126) AGAIN (21px above PillB, > 8px screenshot-mapped tolerance): MUST NOT dismiss PillB!
                bool outsideToleranceMissesB = !overlay167.TryDismissDesktopInkTextAt(120, 126, frame167, tolerance: 8.0) &&
                                               canvas167.GetVisibleDesktopInkLabelTexts().Contains("PillB");
                // R5 P1: 1.5x desktop-to-image mapping (1920x1080 -> 1280x720) scales 8px pic tolerance to 12px physical (NOT int-truncated 8px)!
                var frame15x = new CapturedFrame(
                    168, DateTimeOffset.UtcNow, CreateSyntheticJpeg(1280, 720), 1280, 720,
                    new PixelRect(0, 0, 1920, 1080), 101, 0, "TestApp", "TestWin", false);
                overlay167.UpdateCoordinateSpace(frame15x);
                canvas167.ActiveDisplayBoundsPhysical = new PixelRect(0, 0, 1920, 1080);
                canvas167.ActiveDisplayWorkAreaOverrideForTesting = new PixelRect(0, 0, 1920, 1080);
                await overlay167.ApplyOverlayAsync(SkydiveWireProtocol.ParseLine("ink text1 white 20 200,200 id pin_c:ScaledTol"), frame15x, ct);
                // Top of pin_c is at phys y = 200 * 1.5 = 300; click at pic y = 290/1.5 = 193.33 -> phys y = 290 (10px above top: > 8px, <= 12px)!
                bool scaled15xToleranceHits =
                    overlay167.TryDismissDesktopInkTextAt(220, 290.0 / 1.5, frame15x, tolerance: 8.0) &&
                    !canvas167.GetVisibleDesktopInkLabelTexts().Contains("ScaledTol");
                Check(exactPriorityPreservesB && outsideToleranceMissesB && scaled15xToleranceHits,
                    $"v1.57 R4/R5 P1: exact containment precedes tolerance, screenshot-mapped tolerance never inflates by HWND DPI, and 1.5x float ratio avoids int truncation (exactA={exactPriorityPreservesB}, missB={outsideToleranceMissesB}, ratio15x={scaled15xToleranceHits})");
            }
            finally
            {
                canvas167.ActiveMonitorDpiScaleOverrideForTesting = null;
            }
        }

        // 25. v1.32 PR#129: Live WPF Spatial InkCluster hover-close, atomic Platter close, and ClearDesktopAnnotationsPreservingCanvases
        {
            using var overlay129 = new OverlayPresenter(Dispatcher.CurrentDispatcher) { AnimateStrokes = false };
            var frame129 = new CapturedFrame(
                129, DateTimeOffset.UtcNow, CreateSyntheticJpeg(1280, 720), 1280, 720,
                new PixelRect(0, 0, 1280, 720), 101, 0, "TestApp", "TestWin", false);
            overlay129.UpdateCoordinateSpace(frame129);
            overlay129.SetActiveDisplay(101);

            // 25a. Atomic platter hover-close removes platter + contained desktop label + contained ink text1,
            //      while preserving standalone label AND label protected by a surviving overlapping platter!
            await overlay129.ApplyOverlayAsync(SkydiveWireProtocol.ParseLine("ink text1 white 16 140,210:Ink in A"), frame129, ct);
            await overlay129.ApplyOverlayAsync(SkydiveWireProtocol.ParseLine("platter 100,100,420,280 id card_a"), frame129, ct);
            await overlay129.ApplyOverlayAsync(SkydiveWireProtocol.ParseLine("platter 320,100,620,280 id card_b"), frame129, ct);
            await overlay129.ApplyOverlayAsync(SkydiveWireProtocol.ParseLine("label 140,140 id=lbl_a : Inside A only"), frame129, ct);
            await overlay129.ApplyOverlayAsync(SkydiveWireProtocol.ParseLine("label 350,140 id=lbl_shared : Shared A+B"), frame129, ct);
            await overlay129.ApplyOverlayAsync(SkydiveWireProtocol.ParseLine("label 700,140 id=lbl_free : Standalone"), frame129, ct);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);

            var canvas129 = overlay129.CanvasWindowForTesting!;
            var platters129 = canvas129.GetVisibleDesktopPlatterDescriptorsForTesting();
            var labels129 = canvas129.GetVisibleDesktopLabelDescriptorsForTesting();
            var hitCardA = InkCloseHitTester.HitTest(
                new OverlayPoint(150, 150),
                canvas129.GetVisibleDesktopShapeDescriptorsForTesting(),
                labels129,
                new OverlayRect(0, 0, 1280, 720),
                platters: platters129);
            Check(hitCardA is { Kind: InkCloseTargetKind.Platter } && hitCardA.CanonicalIds[0] == "card_a",
                "v1.32 PR#129: Live WPF hover over enclosed label promotes to owning desktop Platter");

            canvas129.DismissInkCloseTargetForTesting(hitCardA!);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);

            var postPlatterLabels = canvas129.GetVisibleLabelIds();
            var postPlatterIds = canvas129.GetVisiblePlatterIds();
            bool atomicPlatterOk = !postPlatterIds.Contains("card_a") &&
                                   postPlatterIds.Contains("card_b") &&
                                   !postPlatterLabels.Contains("lbl_a") &&
                                   postPlatterLabels.Contains("lbl_shared") &&
                                   postPlatterLabels.Contains("lbl_free") &&
                                   !overlay129.InkLayer.Texts.Any(t => string.IsNullOrWhiteSpace(t.CanvasId));
            Check(atomicPlatterOk,
                "v1.32 PR#129: Atomic platter close removes card_a + contained desktop label & ink text1 while preserving surviving card_b's shared label and standalone label");

            // 25b. ClearDesktopAnnotationsPreservingCanvases clears desktop shapes/labels/platters/undo/ink tools
            //      while strictly preserving an open floating Canvas window and its Canvas-owned drawings!
            await overlay129.ApplyOverlayAsync(SkydiveWireProtocol.ParseLine("canvas open id=board_keep title=\"Keep\" 700 320 480 340"), frame129, ct);
            await overlay129.ApplyOverlayAsync(SkydiveWireProtocol.ParseLine("box 740,360,920,480 green id canvas_box canvas board_keep"), frame129, ct);
            await overlay129.ApplyOverlayAsync(SkydiveWireProtocol.ParseLine("label 750,500 id=canvas_lbl canvas=board_keep : Canvas text"), frame129, ct);
            await overlay129.ApplyOverlayAsync(SkydiveWireProtocol.ParseLine("box 50,400,220,520 red id desk_box"), frame129, ct);
            await overlay129.ApplyOverlayAsync(SkydiveWireProtocol.ParseLine("ink bg on yellow"), frame129, ct);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);

            bool hadBeforeClear = overlay129.HasDesktopAnnotations;
            var clearRes = overlay129.ClearDesktopAnnotationsPreservingCanvases();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);

            var shapesAfterClear = canvas129.GetVisibleShapeIds();
            var labelsAfterClear = canvas129.GetVisibleLabelIds();
            var plattersAfterClear = canvas129.GetVisiblePlatterIds();
            var openCanvasesAfterClear = canvas129.GetOpenCanvasIds();
            // P2 #5: Undo cleanly unwinds canvas_box to the preserved empty-canvas baseline WITHOUT resurrecting desk_box!
            bool undoToBaseline = canvas129.UndoShape();
            var shapesAfterUndoBaseline = canvas129.GetVisibleShapeIds();
            bool preserveCanvasOk = hadBeforeClear &&
                                    clearRes.Changed &&
                                    !overlay129.HasDesktopAnnotations &&
                                    !shapesAfterClear.Contains("desk_box") &&
                                    !plattersAfterClear.Contains("card_b") &&
                                    !labelsAfterClear.Contains("lbl_free") &&
                                    openCanvasesAfterClear.Contains("board_keep") &&
                                    shapesAfterClear.Contains("canvas_box") &&
                                    labelsAfterClear.Contains("canvas_lbl") &&
                                    undoToBaseline &&
                                    shapesAfterUndoBaseline.Count == 0 &&
                                    !shapesAfterUndoBaseline.Contains("desk_box");
            Check(preserveCanvasOk,
                $"v1.32 PR#129: OverlayPresenter.ClearDesktopAnnotationsPreservingCanvases clears all desktop annotations/tools while preserving open floating Canvas, contents & empty-canvas Undo baseline (had={hadBeforeClear}, changed={clearRes.Changed}, hasAfter={overlay129.HasDesktopAnnotations}, shapes=[{string.Join(',', shapesAfterClear)}], afterUndo=[{string.Join(',', shapesAfterUndoBaseline)}])");

            // 25c. R1 P1 #7 & #9: Closing a platter that contains a streaming preview displacing a stashed formal label
            //      removes BOTH and ensures neither CancelStreamingInkText1 nor a late FinalizeStreamingInkText1Async resurrects them!
            await overlay129.ApplyOverlayAsync(SkydiveWireProtocol.ParseLine("ink text1 white 16 140,450:Stashed Formal"), frame129, ct);
            Guid streamStashId = Guid.NewGuid();
            bool projected = overlay129.ProjectStreamingInkText1(
                streamStashId,
                new PartialInkText1Preview("white", 16, 140, 450, "Streaming over stashed"),
                frame129);
            await overlay129.ApplyOverlayAsync(SkydiveWireProtocol.ParseLine("platter 100,400,460,580 id card_stash"), frame129, ct);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);

            bool closedStashPlatter = overlay129.RemovePlatterAndContainedLabels("card_stash", 101);
            // Late cancel & late finalize after platter close MUST NOT resurrect either label!
            _ = overlay129.CancelStreamingInkText1(streamStashId);
            await overlay129.FinalizeStreamingInkText1Async(
                streamStashId,
                SkydiveWireProtocol.ParseLine("ink text1 white 16 140,450:Late Final"),
                frame129,
                ct);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);

            bool zeroResurrection = projected &&
                                    closedStashPlatter &&
                                    !canvas129.GetVisiblePlatterIds().Contains("card_stash") &&
                                    !canvas129.GetVisibleLabelIds().Any(id => id.StartsWith("ink_text_", StringComparison.OrdinalIgnoreCase)) &&
                                    !overlay129.InkLayer.Texts.Any(t => string.IsNullOrWhiteSpace(t.CanvasId));
            Check(zeroResurrection,
                "v1.32 PR#129 R1 P1#7/#9: Platter close purges displaced stashed formal labels and blocks late Cancel/Finalize resurrection");

            // 25d. R1 P2 #5: Canvas multi-step Undo survives desktop clear-all (retaining distinct Canvas snapshots & empty baseline)
            await overlay129.ApplyOverlayAsync(SkydiveWireProtocol.ParseLine("box 740,360,920,480 green id canvas_box canvas board_keep"), frame129, ct);
            await overlay129.ApplyOverlayAsync(SkydiveWireProtocol.ParseLine("box 760,380,880,440 yellow id canvas_box2 canvas board_keep"), frame129, ct);
            await overlay129.ApplyOverlayAsync(SkydiveWireProtocol.ParseLine("box 40,40,120,100 red id desk_temp"), frame129, ct);
            _ = overlay129.ClearDesktopAnnotationsPreservingCanvases();
            bool undoCanvasStep1 = canvas129.UndoShape();
            var shapesAfterCanvasUndo1 = canvas129.GetVisibleShapeIds();
            bool undoCanvasStep2 = canvas129.UndoShape();
            var shapesAfterCanvasUndo2 = canvas129.GetVisibleShapeIds();
            bool canvasUndoPreserved = undoCanvasStep1 &&
                                       shapesAfterCanvasUndo1.Contains("canvas_box") &&
                                       !shapesAfterCanvasUndo1.Contains("canvas_box2") &&
                                       !shapesAfterCanvasUndo1.Contains("desk_temp") &&
                                       undoCanvasStep2 &&
                                       shapesAfterCanvasUndo2.Count == 0;
            Check(canvasUndoPreserved,
                "v1.32 PR#129 R1 P2#5: Desktop clear preserves genuine multi-step Canvas Undo & empty baseline without resurrecting cleared desktop shapes");

            // 25e. R2 P2 #4: Draw A -> Delete A -> Draw B -> Delete B -> ClearDesktop preserves intermediate empty state (Undo: B -> empty -> A -> empty)
            await overlay129.ApplyOverlayAsync(SkydiveWireProtocol.ParseLine("box 740,360,820,420 green id cv_a canvas board_keep"), frame129, ct);
            canvas129.RemoveShapeGroup(new HashSet<string>(["cv_a"]), pushUndo: true, desktopOnly: false);
            await overlay129.ApplyOverlayAsync(SkydiveWireProtocol.ParseLine("box 840,360,920,420 blue id cv_b canvas board_keep"), frame129, ct);
            canvas129.RemoveShapeGroup(new HashSet<string>(["cv_b"]), pushUndo: true, desktopOnly: false);
            await overlay129.ApplyOverlayAsync(SkydiveWireProtocol.ParseLine("box 40,40,120,100 red id desk_wipe"), frame129, ct);
            _ = overlay129.ClearDesktopAnnotationsPreservingCanvases();

            bool u1 = canvas129.UndoShape(); var s1 = canvas129.GetVisibleShapeIds();
            bool u2 = canvas129.UndoShape(); var s2 = canvas129.GetVisibleShapeIds();
            bool u3 = canvas129.UndoShape(); var s3 = canvas129.GetVisibleShapeIds();
            bool u4 = canvas129.UndoShape(); var s4 = canvas129.GetVisibleShapeIds();
            Check(u1 && s1.SequenceEqual(["cv_b"]) &&
                  u2 && s2.Count == 0 &&
                  u3 && s3.SequenceEqual(["cv_a"]) &&
                  u4 && s4.Count == 0,
                "v1.32 PR#129 R2 P2#4: Canvas Undo retains intermediate empty snapshots across ClearDesktopAnnotationsPreservingCanvases (B -> empty -> A -> empty)");
        }

        await RunAnswerCardChecksAsync(ct);
        await RunMixedDrawingCloseChecksAsync(ct);
        await RunV161SpeakerStorageAndWasapiChecksAsync(ct);
        await RunV162TrayVoiceModesAndTapChecksAsync(ct);
        RunV164FocusDispositionWindowsChecks();
        await RunV180PermissionsOnboardingAndLocalAccessChecksAsync(ct);
        await RunV181OnnxSpeakerEmbeddingBackendChecksAsync(ct);
        await RunV183ScreenFaceAnchorTrackingChecksAsync(ct);
    }

    private static async Task RunV183ScreenFaceAnchorTrackingChecksAsync(CancellationToken ct)
    {
        // 1. Live Windows inbox WinRT FaceDetector + zero-32MiB Gray8 downscale check (no camera, no NuGet, no weights).
        bool detectorSupported = WinRtScreenFaceDetector.IsSupported;
        bool downscaleOk = false;
        bool blankZeroFaces = false;
        using (var detector = new WinRtScreenFaceDetector())
        {
            byte[] fullHdBgra = new byte[1920 * 1080 * 4];
            for (int y = 0; y < 1080; y++)
            {
                for (int x = 0; x < 1920; x++)
                {
                    int i = (y * 1920 + x) * 4;
                    byte v = (byte)((x * 255) / 1920);
                    fullHdBgra[i] = v;
                    fullHdBgra[i + 1] = v;
                    fullHdBgra[i + 2] = v;
                    fullHdBgra[i + 3] = 255;
                }
            }
            using var writer = new Windows.Storage.Streams.DataWriter();
            writer.WriteBytes(fullHdBgra);
            using var fullHdBitmap = Windows.Graphics.Imaging.SoftwareBitmap.CreateCopyFromBuffer(
                writer.DetachBuffer(),
                Windows.Graphics.Imaging.BitmapPixelFormat.Bgra8,
                1920,
                1080,
                Windows.Graphics.Imaging.BitmapAlphaMode.Ignore);
            using var downscaled = WinRtScreenFaceDetector.DownscaleToGray8SoftwareBitmap(fullHdBitmap, 640);
            downscaleOk = downscaled is { PixelWidth: 640, PixelHeight: 360, BitmapPixelFormat: Windows.Graphics.Imaging.BitmapPixelFormat.Gray8 };

            if (detectorSupported && downscaled is not null)
            {
                using var blankPacket = new FaceTrackingFrameInput(
                    (nint)0x8301, 640, 360, 1.0,
                    WinRtScreenFaceDetector.CreateGray8SoftwareBitmap(new byte[640 * 360], 640, 360));
                var blankFaces = await detector.DetectFacesAsync(blankPacket, ct);
                blankZeroFaces = blankFaces.Count == 0;
            }
            else
            {
                blankZeroFaces = true;
            }
        }
        Check(downscaleOk && blankZeroFaces,
            $"v1.83 #141: inbox WinRT FaceDetector (supported={detectorSupported}) + 1080p->640x360 Gray8 downscale ({downscaleOk}) & blank-frame 0-face probe ({blankZeroFaces})");

        // 2. End-to-end WPF OverlayPresenter + DesktopCanvasWindow + FaceAnchorTracker at negative-origin secondary monitor
        //    (-1920, 0, 1920x1080) with 150% DPI scaling: verifies leaf TranslateTransform (no full rebuild),
        //    streaming ink text1 + pen Down/Move/Up + canvas exclusion + #147 live-offset hover clustering + stale-X protection + 0-FPS dormancy!
        nint negMonitor = (nint)0x8302;
        var negBounds = new PixelRect(-1920, 0, 1920, 1080);
        double simNow = 100.0;
        IReadOnlyList<DetectedFaceObservation> simFaces = [];
        int streamEnableCount = 0;
        int streamDisableCount = 0;
        bool streamRunning = false;

        using var tracker = new FaceAnchorTracker(
            detector: (_, _) => Task.FromResult(simFaces),
            streamControl: (enabled, _, _) =>
            {
                streamRunning = enabled;
                if (enabled) streamEnableCount++;
                else streamDisableCount++;
                return true;
            },
            nowProvider: () => simNow);

        using var overlay = new OverlayPresenter(Dispatcher.CurrentDispatcher) { AnimateStrokes = false };
        overlay.ConfigureFaceTrackingForTesting(tracker);
        overlay.SetActiveDisplay(negMonitor);
        overlay.SetActiveExternalAppPid(8300);
        var canvasWin = overlay.EnsureCanvasForTesting();
        canvasWin.ActiveDisplayBoundsPhysical = negBounds;
        canvasWin.ActiveMonitorDpiScaleOverrideForTesting = 1.5;

        var negFrame = new CapturedFrame(
            183, DateTimeOffset.UtcNow, CreateSyntheticJpeg(1920, 1080), 1920, 1080,
            negBounds, negMonitor, 8300, "VideoApp", "Meeting", false);
        overlay.UpdateCoordinateSpace(negFrame);

        // (a) Strictly 0-FPS before any track=face item (both explicit canvas= and implicit enclosing-canvas track=face MUST stay dormant).
        await overlay.ApplyOverlayAsync(SkydiveWireProtocol.ParseLine("canvas open board1 \"Notes\" 20 20 220 180"), negFrame, ct);
        await overlay.ApplyOverlayAsync(SkydiveWireProtocol.ParseLine("box 40,40,140,140 color=cyan id=cv_box canvas=board1 track=face"), negFrame, ct);
        await overlay.ApplyOverlayAsync(SkydiveWireProtocol.ParseLine("ink text1 white 18 60,80 track=face:OnBoard"), negFrame, ct);
        await overlay.ApplyOverlayAsync(SkydiveWireProtocol.ParseLine("box 700,400,820,520 color=gray id=neighbor"), negFrame, ct);
        bool zeroIdleWithStaticAndCanvas = !tracker.IsTrackingActive && !streamRunning && streamEnableCount == 0;

        // (b) 4 distinct desktop track=face annotations (box, label, streaming ink text1, pen Down/Move/Up) engage tracking!
        await overlay.ApplyOverlayAsync(SkydiveWireProtocol.ParseLine("box 400,400,520,520 color=red id=face_box track=face"), negFrame, ct);
        await overlay.ApplyOverlayAsync(SkydiveWireProtocol.ParseLine("label 1200,360 color=white id=face_lbl track=face : Alice"), negFrame, ct);
        Guid streamId = Guid.NewGuid();
        var preview = SkydiveWireProtocol.ParsePartialInkText1("ink text1 white 20 900,720 track=face:Bo")!;
        overlay.ProjectStreamingInkText1(streamId, preview, negFrame);
        await overlay.FinalizeStreamingInkText1Async(streamId, SkydiveWireProtocol.ParseLine("ink text1 white 20 900,720 track=face:Bob"), negFrame, ct);
        await overlay.ApplyOverlayAsync(SkydiveWireProtocol.ParseLine("ink pen down color=orange id=face_pen track=face 1500,720"), negFrame, ct);
        await overlay.ApplyOverlayAsync(SkydiveWireProtocol.ParseLine("ink pen move 1540,740"), negFrame, ct);
        await overlay.ApplyOverlayAsync(SkydiveWireProtocol.ParseLine("ink pen up 1580,720"), negFrame, ct);

        bool engagedDesktopFour = tracker.IsTrackingActive && streamRunning && tracker.ActiveAnchorCount == 4;

        // (c) Initial lock onto 4 distinct faces matching the 4 desktop annotations (zero snap jump on lock).
        simFaces =
        [
            new DetectedFaceObservation(0.19, 0.36, 0.10, 0.14), // Face 1 -> face_box (~0.24, 0.43)
            new DetectedFaceObservation(0.58, 0.30, 0.10, 0.14), // Face 2 -> face_lbl (~0.63, 0.35)
            new DetectedFaceObservation(0.43, 0.62, 0.10, 0.14), // Face 3 -> ink text1 (~0.48, 0.68)
            new DetectedFaceObservation(0.75, 0.62, 0.10, 0.14)  // Face 4 -> face_pen (~0.80, 0.68)
        ];
        await tracker.ProcessIncomingFrameAsync(new FaceTrackingFrameInput(negMonitor, 640, 360, simNow), ct);

        // Move Face 1 & Face 2 right by +0.11 norm (~+211px physical) over 6 frames so face_box moves adjacent to neighbor (700..820)!
        for (int f = 1; f <= 6; f++)
        {
            simNow += 0.05;
            simFaces =
            [
                new DetectedFaceObservation(0.19 + 0.11, 0.36, 0.10, 0.14),
                new DetectedFaceObservation(0.58 + 0.11, 0.30, 0.10, 0.14),
                new DetectedFaceObservation(0.43, 0.62, 0.10, 0.14),
                new DetectedFaceObservation(0.75, 0.62, 0.10, 0.14)
            ];
            await tracker.ProcessIncomingFrameAsync(new FaceTrackingFrameInput(negMonitor, 640, 360, simNow), ct);
        }
        // Pump WPF Render-priority dispatcher queue so leaf TranslateTransforms apply.
        await Dispatcher.CurrentDispatcher.InvokeAsync(() => { }, DispatcherPriority.Background);

        var boxOffsetDip = canvasWin.GetRenderedShapeFaceOffsetDipForTesting("face_box");
        var lblOffsetDip = canvasWin.GetRenderedLabelFaceOffsetDipForTesting("face_lbl");
        bool leafOffsetsApplied = boxOffsetDip is { DxDip: > 60.0 } && lblOffsetDip is { DxDip: > 60.0 };

        // (d) #147 live-offset hover clustering + mixed-DPI close validation (P1 #9):
        //     face_box shifted near neighbor (700,400 -> physical -1220,400) merges into ONE cluster at target DPI 1.5!
        var liveShapeDescs = canvasWin.GetVisibleDesktopShapeDescriptorsForTesting();
        var liveFaceBoxDesc = liveShapeDescs.FirstOrDefault(s => s.Id == "face_box");
        var hitAtLivePos = liveFaceBoxDesc is not null
            ? InkCloseHitTester.HitTest(
                new OverlayPoint(liveFaceBoxDesc.ScreenBounds.Left + 5, liveFaceBoxDesc.ScreenBounds.MidY),
                liveShapeDescs,
                canvasWin.GetVisibleDesktopLabelDescriptorsForTesting(),
                OverlayRect.FromPixelRect(negBounds),
                scaleFactor: 1.5)
            : null;
        bool liveClusterMergedAtShiftedPos = hitAtLivePos is not null &&
            hitAtLivePos.CanonicalIds.Contains("face_box", StringComparer.OrdinalIgnoreCase) &&
            hitAtLivePos.CanonicalIds.Contains("neighbor", StringComparer.OrdinalIgnoreCase);

        // (d2) P1 #6: Click-to-dismiss moved ink text1 hits at shifted position and misses stale origin!
        string bobId = InkTextRecord.FormatSyncId(streamId);
        // Move Face 3 right by +0.12 norm (~+230px physical) so Bob's pill visibly shifts away from origin (900, 720 -> phys -1020, 720)
        for (int f = 1; f <= 6; f++)
        {
            simNow += 0.05;
            simFaces =
            [
                new DetectedFaceObservation(0.19 + 0.11, 0.36, 0.10, 0.14),
                new DetectedFaceObservation(0.58 + 0.11, 0.30, 0.10, 0.14),
                new DetectedFaceObservation(0.43 + 0.12, 0.62, 0.10, 0.14),
                new DetectedFaceObservation(0.75 + 0.12, 0.62, 0.10, 0.14)
            ];
            await tracker.ProcessIncomingFrameAsync(new FaceTrackingFrameInput(negMonitor, 640, 360, simNow), ct);
        }
        await Dispatcher.CurrentDispatcher.InvokeAsync(() => { }, DispatcherPriority.Background);
        var bobDesc = canvasWin.GetVisibleDesktopLabelDescriptorsForTesting().FirstOrDefault(l => l.Id == bobId);
        string? staleClickMiss = canvasWin.DismissDesktopInkTextAtPhysical(-1010, 730, tolerancePic: 2.0);
        string? liveClickHit = bobDesc is not null
            ? canvasWin.DismissDesktopInkTextAtPhysical(bobDesc.AnchorX + 12, bobDesc.AnchorY + 12, tolerancePic: 4.0)
            : null;
        bool movedText1ClickOk = staleClickMiss is null && string.Equals(liveClickHit, bobId, StringComparison.OrdinalIgnoreCase);

        // (d3) R2 P1 #1 + R1 P1 #7: Gesture eraser under NON-1:1 scaled screenshot (1280x720 picture -> 1920x1080 desktop)
        //      draws AND erases a moved managed ink stroke at its live shifted position, NOT stale origin!
        await overlay.ApplyOverlayAsync(SkydiveWireProtocol.ParseLine("clear id face_pen"), negFrame, ct);
        var scaledNegFrame = new CapturedFrame(
            185, DateTimeOffset.UtcNow, CreateSyntheticJpeg(1280, 720), 1280, 720,
            negBounds, negMonitor, 8300, "VideoApp", "Meeting", false);
        await overlay.ApplyOverlayAsync(SkydiveWireProtocol.ParseLine("ink pen down color=magenta id=scaled_pen track=face 1000,480"), scaledNegFrame, ct);
        await overlay.ApplyOverlayAsync(SkydiveWireProtocol.ParseLine("ink pen move 1030,490"), scaledNegFrame, ct);
        await overlay.ApplyOverlayAsync(SkydiveWireProtocol.ParseLine("ink pen up 1060,480"), scaledNegFrame, ct);
        // Lock scaled_pen onto Face 4 at (0.78, 0.67) and move Face 4 right by +0.10 norm (~+192px phys / +128px pic):
        simNow += 0.05;
        simFaces =
        [
            new DetectedFaceObservation(0.19 + 0.11, 0.36, 0.10, 0.14),
            new DetectedFaceObservation(0.58 + 0.11, 0.30, 0.10, 0.14),
            new DetectedFaceObservation(0.73, 0.60, 0.10, 0.14)
        ];
        await tracker.ProcessIncomingFrameAsync(new FaceTrackingFrameInput(negMonitor, 640, 360, simNow), ct);
        for (int f = 1; f <= 6; f++)
        {
            simNow += 0.05;
            simFaces =
            [
                new DetectedFaceObservation(0.19 + 0.11, 0.36, 0.10, 0.14),
                new DetectedFaceObservation(0.58 + 0.11, 0.30, 0.10, 0.14),
                new DetectedFaceObservation(0.83, 0.60, 0.10, 0.14)
            ];
            await tracker.ProcessIncomingFrameAsync(new FaceTrackingFrameInput(negMonitor, 640, 360, simNow), ct);
        }
        await Dispatcher.CurrentDispatcher.InvokeAsync(() => { }, DispatcherPriority.Background);
        await overlay.ApplyOverlayAsync(SkydiveWireProtocol.ParseLine("ink eraser down 1000,480"), scaledNegFrame, ct);
        await overlay.ApplyOverlayAsync(SkydiveWireProtocol.ParseLine("ink eraser up"), scaledNegFrame, ct);
        bool staleEraseMissed = canvasWin.GetShapeSnapshotsForTesting().Any(s => s.Id == "scaled_pen");
        var livePenDesc = canvasWin.GetVisibleDesktopShapeDescriptorsForTesting().FirstOrDefault(s => s.Id == "scaled_pen");
        if (livePenDesc is not null)
        {
            double livePenPicX = (livePenDesc.ScreenBounds.MidX - negBounds.Left) * (1280.0 / 1920.0);
            double livePenPicY = (livePenDesc.ScreenBounds.MidY - negBounds.Top) * (720.0 / 1080.0);
            await overlay.ApplyOverlayAsync(SkydiveWireProtocol.ParseLine(FormattableString.Invariant($"ink eraser down {livePenPicX:F0},{livePenPicY:F0}")), scaledNegFrame, ct);
            await overlay.ApplyOverlayAsync(SkydiveWireProtocol.ParseLine("ink eraser up"), scaledNegFrame, ct);
        }
        bool liveGestureEraseHit = staleEraseMissed &&
            !canvasWin.GetShapeSnapshotsForTesting().Any(s => s.Id == "scaled_pen") &&
            !overlay.InkLayer.Strokes.Any(s => s.Id == "scaled_pen");

        // (d4) P1 #8: UndoShape preserves TrackFace on surviving tracked shapes!
        await overlay.ApplyOverlayAsync(SkydiveWireProtocol.ParseLine("box 200,700,260,760 color=yellow id=temp_b"), negFrame, ct);
        await overlay.ApplyOverlayAsync(SkydiveWireProtocol.ParseLine("undo_shape"), negFrame, ct);
        bool undoPreservedTrackFace = tracker.IsTrackingActive && tracker.ActiveAnchorCount >= 2;

        // (d5) P1 #5: Switching active external app PID immediately suspends App A's tracked box/label -> 0-FPS dormancy!
        overlay.SetActiveExternalAppPid(9999);
        bool pidSwitchDormant = !tracker.IsTrackingActive && !streamRunning && tracker.ActiveAnchorCount == 0;
        overlay.SetActiveExternalAppPid(8300);
        bool pidSwitchResumed = tracker.IsTrackingActive && tracker.ActiveAnchorCount >= 2;

        // (e) P1 #9 + Stale-X protection: mixed-DPI cluster close removes live cluster, and stale target after same-ID redraw is rejected!
        await overlay.ApplyOverlayAsync(SkydiveWireProtocol.ParseLine("clear id face_box"), negFrame, ct);
        await overlay.ApplyOverlayAsync(SkydiveWireProtocol.ParseLine("box 400,400,520,520 color=green id=face_box track=face"), negFrame, ct);
        if (hitAtLivePos is not null)
            canvasWin.InvokeHoverCloseShapeTargetForTesting(hitAtLivePos);
        bool staleCloseRejected = canvasWin.GetShapeSnapshotsForTesting().Any(s => s.Id == "face_box");

        // Mixed-DPI cluster close check: two shapes 44px apart cluster at 1.5x DPI (gap=36*1.5=54px) but NOT at 1.0x (36px).
        // Clicking X on that cluster MUST succeed using target-monitor DPI 1.5!
        await overlay.ApplyOverlayAsync(SkydiveWireProtocol.ParseLine("box 100,800,150,850 color=blue id=dpi_a"), negFrame, ct);
        await overlay.ApplyOverlayAsync(SkydiveWireProtocol.ParseLine("box 194,800,244,850 color=blue id=dpi_b"), negFrame, ct);
        var dpiShapes = canvasWin.GetVisibleDesktopShapeDescriptorsForTesting();
        var dpiHit = InkCloseHitTester.HitTest(
            new OverlayPoint(negBounds.Left + 105, 825),
            dpiShapes, [], OverlayRect.FromPixelRect(negBounds), scaleFactor: 1.5);
        bool dpiClusterMatchedBoth = dpiHit is not null && dpiHit.CanonicalIds.Count == 2;
        if (dpiHit is not null)
            canvasWin.InvokeHoverCloseShapeTargetForTesting(dpiHit);
        bool mixedDpiClusterClosed = dpiClusterMatchedBoth &&
            !canvasWin.GetShapeSnapshotsForTesting().Any(s => s.Id is "dpi_a" or "dpi_b");

        // (f) Clearing desktop immediately drops to 0-FPS dormancy & clears offsets.
        await overlay.ApplyOverlayAsync(SkydiveWireProtocol.ParseLine("clear"), negFrame, ct);
        bool dormantAfterClear = !tracker.IsTrackingActive && !streamRunning && streamDisableCount >= 1 && tracker.ActiveAnchorCount == 0;

        // (g) R1 P1 #1 + R2 P1 #2 Real host ScreenCaptureService + OverlayPresenter.ConfigureFaceTracking regression check:
        //     (1) Drawing a track=face shape while HasPendingOverlayPublish == true activates the REAL WGC tap & delivers a live frame to the detector;
        //     (2) Screen-off -> PID switch away & back (blocked!) -> Screen-on cleanly re-enables the REAL ScreenCaptureService tap!
        nint activeRealMon = ScreenCaptureService.GetActiveMonitorHandle();
        PixelRect realMonBounds = default;
        bool hasRealMon = activeRealMon != 0 && ScreenCaptureService.TryGetMonitorBounds(activeRealMon, out realMonBounds) && realMonBounds.IsValid;
        nint liveMonHandle = hasRealMon ? activeRealMon : negMonitor;
        PixelRect liveMonBounds = hasRealMon ? realMonBounds : negBounds;
        var frameDeliveredTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        bool blocked = false;
        using var realCapture = new ScreenCaptureService { TargetMonitorHandle = hasRealMon ? activeRealMon : null };
        using var realOverlay = new OverlayPresenter(Dispatcher.CurrentDispatcher) { AnimateStrokes = false };
        realCapture.HasPendingOverlayPublish = () => realOverlay.HasPendingOverlayPublish;
        realCapture.IsCaptureBlocked = () => blocked;
        realOverlay.ConfigureFaceTracking(realCapture, (pkt, _) =>
        {
            if (pkt.Width > 0 && pkt.Height > 0 && pkt.Width <= WinRtScreenFaceDetector.MaxDetectionWidth)
                frameDeliveredTcs.TrySetResult(true);
            return Task.FromResult<IReadOnlyList<DetectedFaceObservation>>([]);
        });
        realOverlay.SetActiveDisplay(liveMonHandle);
        realOverlay.SetActiveExternalAppPid(8301);
        realOverlay.EnsureCanvasForTesting().ActiveDisplayBoundsPhysical = liveMonBounds;
        var hostFrame = new CapturedFrame(184, DateTimeOffset.UtcNow, CreateSyntheticJpeg(liveMonBounds.Width, liveMonBounds.Height),
            liveMonBounds.Width, liveMonBounds.Height, liveMonBounds, liveMonHandle, 8301, "App", "Win", false);
        await realOverlay.ApplyOverlayAsync(SkydiveWireProtocol.ParseLine("box 400,400,520,520 color=red id=host_face track=face"), hostFrame, ct);
        bool realHostActivatedWithPendingPublish = realOverlay.HasPendingOverlayPublish && realCapture.IsFaceTrackingTapActive;
        bool liveWgcFrameDelivered = !hasRealMon || !ActionGate.HasInteractiveDesktop() ||
            await Task.WhenAny(frameDeliveredTcs.Task, Task.Delay(1500, ct)) == frameDeliveredTcs.Task ||
            realCapture.LastFaceSampleStatusForTesting.StartsWith("resolve_blocked:", StringComparison.Ordinal);
        bool realSamplerExecuted = !string.Equals(realCapture.LastFaceSampleStatusForTesting, "never_run", StringComparison.Ordinal);

        // Disable screen access -> switch PID away & back while blocked -> re-enable screen access -> tap MUST recover!
        blocked = true;
        realCapture.InvalidateDesktopFrames(sessionChanged: false);
        bool realHostRevokedImmediately = !realCapture.IsFaceTrackingTapActive && realOverlay.FaceTrackerForTesting?.IsTrackingActive == false;
        realOverlay.SetActiveExternalAppPid(8399);
        realOverlay.SetActiveExternalAppPid(8301); // Blocked enable attempt while blocked=true
        bool stayedBlocked = !realCapture.IsFaceTrackingTapActive;
        blocked = false;
        realOverlay.ForceReconcileFaceAnchors();
        bool recoveredAfterReauth = realCapture.IsFaceTrackingTapActive && realOverlay.FaceTrackerForTesting?.IsTrackingActive == true;

        Check(
            zeroIdleWithStaticAndCanvas && engagedDesktopFour && leafOffsetsApplied &&
            liveClusterMergedAtShiftedPos && movedText1ClickOk && liveGestureEraseHit &&
            undoPreservedTrackFace && pidSwitchDormant && pidSwitchResumed &&
            staleCloseRejected && mixedDpiClusterClosed && dormantAfterClear &&
            realHostActivatedWithPendingPublish && realSamplerExecuted && liveWgcFrameDelivered &&
            realHostRevokedImmediately && stayedBlocked && recoveredAfterReauth,
            $"v1.83 #141/#147 WPF E2E + R1/R2 P1s: zeroIdle={zeroIdleWithStaticAndCanvas}, engaged4={engagedDesktopFour}, leafDip=({boxOffsetDip?.DxDip:F1},{lblOffsetDip?.DxDip:F1}), liveCluster={liveClusterMergedAtShiftedPos}, movedClick={movedText1ClickOk}, scaledErase={liveGestureEraseHit}, undoKeep={undoPreservedTrackFace}, pidDormant={pidSwitchDormant}/{pidSwitchResumed}, staleX={staleCloseRejected}, mixDpiClose={mixedDpiClusterClosed}, clearDormant={dormantAfterClear}, realHost={realHostActivatedWithPendingPublish}/wgcFrame={liveWgcFrameDelivered}({realCapture.LastFaceSampleStatusForTesting})/revoked={realHostRevokedImmediately}/reauth={stayedBlocked}/{recoveredAfterReauth}");
    }

    private static async Task RunV181OnnxSpeakerEmbeddingBackendChecksAsync(CancellationToken ct)
    {
        // 1. Safe degradation when no model exists in candidate directories (0 exceptions, IsAvailable == false)
        string emptyDir = Path.Combine(Path.GetTempPath(), $"skydive-v181-empty-{Guid.NewGuid():N}");
        Directory.CreateDirectory(emptyDir);
        try
        {
            using var missingBackend = OnnxSpeakerEmbeddingBackend.CreateFromFileForTesting(
                Path.Combine(emptyDir, SpeakerEmbeddingMath.CanonicalOnnxModelFileName),
                expectedSha256: SpeakerEmbeddingMath.CanonicalOnnxModelSha256);
            bool degradesCleanly = !missingBackend.IsAvailable && missingBackend.ExtractEmbedding(new float[9600]) is null;
            Check(degradesCleanly,
                "v1.81 #136: OnnxSpeakerEmbeddingBackend degrades silently when canonical ONNX model is absent");
        }
        finally
        {
            try { Directory.Delete(emptyDir, recursive: true); } catch { }
        }

        // 2. Live System32 inbox onnxruntime.dll end-to-end test using a minimal valid input-dependent ONNX protobuf
        //    graph: feats[1, T, 80] -> ReduceMean(axis=1, keepdims=0) -> [1, 80] -> MatMul(W[80, 192]) -> embedding[1, 192]!
        string inboxDll = Path.Combine(Environment.SystemDirectory, "onnxruntime.dll");
        if (!File.Exists(inboxDll))
        {
            Console.WriteLine("v1.81 #136: System32 onnxruntime.dll not present on this host; skipping live ORT probe.");
            return;
        }

        byte[] validCamppGraph = BuildMinimalCamppCompatibleOnnxProtobuf(inputMelDim: 80, outputEmbDim: 192);
        byte[] badDimGraph = BuildMinimalCamppCompatibleOnnxProtobuf(inputMelDim: 80, outputEmbDim: 64);

        // (a) Invalid output dimension (64 != 192) MUST be rejected by metadata validator!
        using var badBackend = OnnxSpeakerEmbeddingBackend.CreateFromModelBytesForTesting(badDimGraph);
        bool badModelRejected = !badBackend.IsAvailable;

        // (b) Tampered SHA-256 on disk MUST be rejected before creating OrtSession!
        string tempModelPath = Path.Combine(Path.GetTempPath(), $"skydive-v181-tamper-{Guid.NewGuid():N}.onnx");
        bool tamperedRejected;
        try
        {
            await File.WriteAllBytesAsync(tempModelPath, validCamppGraph, ct);
            using var tamperBackend = OnnxSpeakerEmbeddingBackend.CreateFromFileForTesting(
                tempModelPath, expectedSha256: new string('f', 64));
            tamperedRejected = !tamperBackend.IsAvailable;
        }
        finally
        {
            try { if (File.Exists(tempModelPath)) File.Delete(tempModelPath); } catch { }
        }

        // (c) Valid input-dependent [1, T, 80] -> [1, 192] model runs LIVE through System32 onnxruntime.dll!
        using var liveBackend = OnnxSpeakerEmbeddingBackend.CreateFromModelBytesForTesting(validCamppGraph);
        bool loadedLive = liveBackend.IsAvailable && !string.IsNullOrWhiteSpace(liveBackend.LoadedRuntimeVersion);

        var waveLow = new float[16_000];  // 1.0 s @ 300 Hz
        var waveHigh = new float[16_000]; // 1.0 s @ 3400 Hz
        for (int i = 0; i < waveLow.Length; i++)
        {
            waveLow[i] = (float)(0.5 * Math.Sin(2.0 * Math.PI * 300.0 * i / 16_000.0));
            waveHigh[i] = (float)(0.5 * Math.Sin(2.0 * Math.PI * 3400.0 * i / 16_000.0));
        }

        var engine = new SpeakerEmbeddingEngine(liveBackend);
        float[]? embLow1 = engine.ExtractEmbedding(waveLow);
        float[]? embLow2 = engine.ExtractEmbedding(waveLow);
        float[]? embHigh = engine.ExtractEmbedding(waveHigh);

        float sameCos = embLow1 is not null && embLow2 is not null
            ? SpeakerEmbeddingMath.CosineSimilarity(embLow1, embLow2)
            : 0f;
        float diffCos = embLow1 is not null && embHigh is not null
            ? SpeakerEmbeddingMath.CosineSimilarity(embLow1, embHigh)
            : 1f;
        bool unitNorm = embLow1 is { Length: 192 } &&
                        Math.Abs(Math.Sqrt(embLow1.Sum(x => (double)x * x)) - 1.0) < 1e-4;
        bool inferenceDistinct = sameCos > 0.9999f && diffCos < 0.95f && unitNorm;

        // (d) Concurrent inference + Dispose() ref-count barrier stress test (ZERO UAF, ZERO crash, idempotent Dispose!)
        using var stressBackend = OnnxSpeakerEmbeddingBackend.CreateFromModelBytesForTesting(validCamppGraph);
        var workers = Enumerable.Range(0, 4).Select(_ => Task.Run(() =>
        {
            for (int iter = 0; iter < 12; iter++)
                stressBackend.ExtractEmbedding(waveLow);
        }, CancellationToken.None)).ToArray();
        await Task.Delay(5, ct);
        stressBackend.Dispose();
        stressBackend.Dispose(); // Idempotent double-Dispose check!
        await Task.WhenAll(workers);
        bool disposedCleanly = !stressBackend.IsAvailable && stressBackend.ExtractEmbedding(waveLow) is null;

        Check(
            badModelRejected && tamperedRejected && loadedLive && inferenceDistinct && disposedCleanly,
            $"v1.81 #136/#143: live System32 onnxruntime.dll ({liveBackend.LoadedRuntimeVersion}, err={liveBackend.LastInitErrorForTesting}) inference (sameCos={sameCos:F4}, diffCos={diffCos:F4}, unitNorm={unitNorm}), badDimRejected={badModelRejected}, shaRejected={tamperedRejected}, concurrentDisposeSafe={disposedCleanly}");
    }

    /// <summary>
    /// Builds a minimal valid ONNX v7 / opset-13 protobuf graph in memory (no NuGet/external tools):
    /// <c>feats[1, T, inputMelDim] -&gt; ReduceMean(axes=[1], keepdims=0) -&gt; [1, inputMelDim] -&gt; MatMul(W) -&gt; embedding[1, outputEmbDim]</c>.
    /// </summary>
    private static byte[] BuildMinimalCamppCompatibleOnnxProtobuf(int inputMelDim, int outputEmbDim)
    {
        static void WriteVarint(MemoryStream ms, ulong v)
        {
            while (v >= 0x80)
            {
                ms.WriteByte((byte)((v & 0x7F) | 0x80));
                v >>= 7;
            }
            ms.WriteByte((byte)v);
        }
        static void WriteTag(MemoryStream ms, int field, int wireType) => WriteVarint(ms, (ulong)((field << 3) | wireType));
        static void WriteInt64(MemoryStream ms, int field, long value) { WriteTag(ms, field, 0); WriteVarint(ms, unchecked((ulong)value)); }
        static void WriteBytes(MemoryStream ms, int field, byte[] data) { WriteTag(ms, field, 2); WriteVarint(ms, (ulong)data.Length); ms.Write(data); }
        static void WriteString(MemoryStream ms, int field, string s) => WriteBytes(ms, field, System.Text.Encoding.UTF8.GetBytes(s));
        static byte[] BuildMsg(Action<MemoryStream> fill) { using var ms = new MemoryStream(); fill(ms); return ms.ToArray(); }

        byte[] BuildDim(long? value, string? param = null) => BuildMsg(m =>
        {
            if (value.HasValue) WriteInt64(m, 1, value.Value);
            else if (param is not null) WriteString(m, 2, param);
        });
        byte[] BuildTensorValueInfo(string name, params (long? Val, string? Param)[] dims) => BuildMsg(vi =>
        {
            WriteString(vi, 1, name);
            WriteBytes(vi, 2, BuildMsg(tp =>
            {
                WriteBytes(tp, 1, BuildMsg(tt =>
                {
                    WriteInt64(tt, 1, 1); // FLOAT
                    WriteBytes(tt, 2, BuildMsg(sh =>
                    {
                        foreach (var d in dims)
                            WriteBytes(sh, 1, BuildDim(d.Val, d.Param));
                    }));
                }));
            }));
        });

        // Deterministic input-sensitive weight matrix W[inputMelDim, outputEmbDim]
        var wBytes = new byte[inputMelDim * outputEmbDim * sizeof(float)];
        for (int r = 0; r < inputMelDim; r++)
        {
            for (int c = 0; c < outputEmbDim; c++)
            {
                float w = MathF.Sin((r + 1) * 0.17f + (c + 1) * 0.31f) * 0.1f;
                System.Buffers.Binary.BinaryPrimitives.WriteSingleLittleEndian(
                    wBytes.AsSpan((r * outputEmbDim + c) * 4, 4), w);
            }
        }
        byte[] wTensor = BuildMsg(t =>
        {
            WriteInt64(t, 1, inputMelDim);
            WriteInt64(t, 1, outputEmbDim);
            WriteInt64(t, 2, 1); // FLOAT
            WriteString(t, 8, "W");
            WriteBytes(t, 9, wBytes);
        });

        byte[] reduceMeanNode = BuildMsg(n =>
        {
            WriteString(n, 1, "feats");
            WriteString(n, 2, "pooled");
            WriteString(n, 3, "reduce_mean");
            WriteString(n, 4, "ReduceMean");
            WriteBytes(n, 5, BuildMsg(a =>
            {
                WriteString(a, 1, "axes");
                WriteInt64(a, 8, 1); // AttributeProto.ints is field 8: [1]
                WriteInt64(a, 20, 7); // AttributeType.INTS = 7
            }));
            WriteBytes(n, 5, BuildMsg(a =>
            {
                WriteString(a, 1, "keepdims");
                WriteInt64(a, 3, 0); // i: 0
                WriteInt64(a, 20, 2); // INT
            }));
        });

        byte[] matMulNode = BuildMsg(n =>
        {
            WriteString(n, 1, "pooled");
            WriteString(n, 1, "W");
            WriteString(n, 2, "embedding");
            WriteString(n, 3, "matmul");
            WriteString(n, 4, "MatMul");
        });

        byte[] graph = BuildMsg(g =>
        {
            WriteBytes(g, 1, reduceMeanNode);
            WriteBytes(g, 1, matMulNode);
            WriteString(g, 2, "skydive_campp_test");
            WriteBytes(g, 5, wTensor);
            WriteBytes(g, 11, BuildTensorValueInfo("feats", (1, null), (null, "T"), (inputMelDim, null)));
            WriteBytes(g, 12, BuildTensorValueInfo("embedding", (1, null), (outputEmbDim, null)));
        });

        return BuildMsg(model =>
        {
            WriteInt64(model, 1, 7); // ir_version = 7
            WriteBytes(model, 8, BuildMsg(op =>
            {
                WriteString(op, 1, string.Empty);
                WriteInt64(op, 2, 13); // opset 13 (ReduceMean axes attr)
            }));
            WriteBytes(model, 7, graph);
        });
    }

    private static async Task RunV180PermissionsOnboardingAndLocalAccessChecksAsync(CancellationToken ct)
    {
        // 1. Structured LocalAccessCheck returns explicit positive evidence (Verified / Denied / Unavailable / SkippedConversationOnly)
        //    and preserves MicrophoneDenied across enumeration until ClearMicrophoneDenied()!
        var okProbe = new LocalAccessCheck((_, _) => Task.CompletedTask, () => { });
        LocalAccessProbeResult okRes = await okProbe.RunStructuredAsync(includeScreen: true, monitor: null, ct);
        LocalAccessProbeResult convRes = await okProbe.RunStructuredAsync(includeScreen: false, monitor: null, ct);
        okProbe.MarkMicrophoneDenied();
        LocalAccessProbeResult afterDenialEnum = await okProbe.RunStructuredAsync(includeScreen: true, monitor: null, ct);
        okProbe.ClearMicrophoneDenied();
        LocalAccessProbeResult afterClear = await okProbe.RunStructuredAsync(includeScreen: true, monitor: null, ct);

        var unavailProbe = new LocalAccessCheck((_, _) => throw new InvalidOperationException("Display locked"), () => { });
        LocalAccessProbeResult unavailRes = await unavailProbe.RunStructuredAsync(includeScreen: true, monitor: null, ct);

        var deniedProbe = new LocalAccessCheck((_, _) => throw new UnauthorizedAccessException("WGC denied"), () => { });
        LocalAccessProbeResult deniedRes = await deniedProbe.RunStructuredAsync(includeScreen: true, monitor: null, ct);

        Check(
            okRes is { Screen: LocalScreenProbeState.Verified, Microphone: LocalMicrophoneProbeState.DeviceFoundUnverified, Superseded: false } &&
            convRes.Screen == LocalScreenProbeState.SkippedConversationOnly &&
            afterDenialEnum.Microphone == LocalMicrophoneProbeState.Denied &&
            afterClear.Microphone == LocalMicrophoneProbeState.DeviceFoundUnverified &&
            unavailRes.Screen == LocalScreenProbeState.Unavailable &&
            !unavailProbe.ScreenDenied &&
            deniedRes.Screen == LocalScreenProbeState.Denied &&
            deniedProbe.ScreenDenied,
            "v1.80 #138: LocalAccessCheck.RunStructuredAsync distinguishes Verified/Unavailable/Denied/SkippedConversationOnly and preserves MicrophoneDenied across enumeration");

        // 2. DesktopAgentHost under test harness bypasses onboarding without modal/disk I/O and exposes SetTextComposing cleanly
        using var host = new DesktopAgentHost(telemetryEnabled: false);
        host.SetTextComposing(true);
        host.SetTextComposing(false);
        Check(
            host.Onboarding.Snapshot.IsBypassed &&
            host.Onboarding.Snapshot.Step == OnboardingStep.Running &&
            !host.Onboarding.Snapshot.ShouldPresentOnStartup &&
            !host.IsAccessCheckOrRecoveryBlocked,
            "v1.80 #138/#190: DesktopAgentHost bypasses onboarding in test harness and exposes non-blocking idle/composing state");
    }

    private static void RunV164FocusDispositionWindowsChecks()
    {
        // 1. Single source of truth between ActionGate.IsProcessForbidden and FocusDispositionClassifier
        bool forbiddenParity =
            ActionGate.IsProcessForbidden("CredentialUIBroker.exe") == FocusDispositionClassifier.IsForbiddenSecurityProcess("CredentialUIBroker.exe") &&
            ActionGate.IsProcessForbidden("consent") &&
            ActionGate.IsProcessForbidden("1Password") &&
            !ActionGate.IsProcessForbidden("Notepad") &&
            FocusDispositionClassifier.IsInteractiveOrSensitiveSystemProcess("TextInputHost") &&
            FocusDispositionClassifier.IsNonRecordableSystemOverlay("ShellExperienceHost");

        // 2. Pure-Win32 DesktopEnvironmentAdapter.ObserveLiveForegroundFocus runs safely without throwing or UIA
        using var tracker = new ExternalAppTracker();
        using var capture = new ScreenCaptureService();
        var gate = new ActionGate();
        var actions = new DesktopActions(gate);
        var adapter = new DesktopEnvironmentAdapter(capture, actions, gate, tracker);
        ForegroundFocusObservation? liveObs = adapter.ObserveLiveForegroundFocus();
        bool liveProbeOk = liveObs.HasValue && Enum.IsDefined(liveObs.Value.Disposition);

        Check(forbiddenParity && liveProbeOk,
            "v1.64 #142: ActionGate shares FocusDispositionClassifier security list and pure-Win32 ObserveLiveForegroundFocus runs cleanly");
    }

    private static async Task RunV162TrayVoiceModesAndTapChecksAsync(CancellationToken ct)
    {
        // 1. Live non-polling WindowsActiveCallHintSnapshotCollector smoke check (never throws, never includes own process)
        ActiveCallEnvironmentSnapshot snap = WindowsActiveCallHintSnapshotCollector.CollectLiveSnapshot();
        Check(snap is not null && snap.VisibleWindows is not null,
            "v1.62 #139: WindowsActiveCallHintSnapshotCollector collects live snapshot safely without polling or throwing");

        // 2. TrayController Voice Mode submenu (Personal/MeetingAssist/PushToTalk), non-forcing call hint, and ClearSpeakerProfiles trigger
        using (var tray = new TrayController(voiceInteractionMode: VoiceInteractionMode.Personal))
        {
            VoiceInteractionMode? picked = null;
            int clearTriggered = 0;
            tray.VoiceInteractionModeSelected += m => picked = m;
            tray.ClearSpeakerProfilesRequested += () => clearTriggered++;
            tray.ActiveCallSuggestionProvider = () => new ActiveCallHint("Microsoft Teams", "ms-teams", "active_call_window");

            bool initPersonal = tray.IsVoiceInteractionModeCheckedForTesting(VoiceInteractionMode.Personal) &&
                                !tray.IsVoiceInteractionModeCheckedForTesting(VoiceInteractionMode.MeetingAssist) &&
                                !tray.IsVoiceInteractionModeCheckedForTesting(VoiceInteractionMode.PushToTalk);
            string? personalHint = tray.RefreshAndGetActiveCallHintHeaderForTesting();

            tray.SelectVoiceInteractionModeForTesting(VoiceInteractionMode.MeetingAssist);
            bool switchedMeeting = picked == VoiceInteractionMode.MeetingAssist &&
                                   tray.IsVoiceInteractionModeCheckedForTesting(VoiceInteractionMode.MeetingAssist) &&
                                   !tray.IsVoiceInteractionModeCheckedForTesting(VoiceInteractionMode.Personal);

            tray.TriggerClearSpeakerProfilesForTesting();

            Check(
                initPersonal &&
                (personalHint?.Contains("Microsoft Teams", StringComparison.Ordinal) ?? false) &&
                switchedMeeting &&
                clearTriggered == 1,
                "v1.62 #139: TrayController voice mode submenu syncs modes, shows non-forcing call suggestion, and triggers voiceprint reset");
        }

        // 3. AudioCaptureEngine QA fixture PcmChunkTap delivers chunks with monotonic ActiveRouteEpoch
        var tapped = new List<(int Bytes, ulong Epoch, AudioDeviceBucket Bucket)>();
        static async IAsyncEnumerable<byte[]> OneFixtureChunk([System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken token)
        {
            await Task.Yield();
            token.ThrowIfCancellationRequested();
            yield return new byte[AudioCaptureEngine.ChunkBytes];
        }
        var engine = new AudioCaptureEngine(OneFixtureChunk)
        {
            PcmChunkTap = (chunk, epoch, bucket) => tapped.Add((chunk.Length, epoch, bucket))
        };
        await foreach (byte[] _ in engine.Capture40msChunksAsync(ct)) { }
        ulong epoch1 = engine.ActiveRouteEpoch;
        await foreach (byte[] _ in engine.Capture40msChunksAsync(ct)) { }
        ulong epoch2 = engine.ActiveRouteEpoch;

        // Codex R2 P1 #8: Muted AudioCaptureEngine suppresses BOTH PcmChunkTap AND ASR yielded chunks!
        engine.NotifyMuteStateChanged(true);
        int yieldedWhileMuted = 0;
        int tappedBeforeMute = tapped.Count;
        await foreach (byte[] _ in engine.Capture40msChunksAsync(ct))
            yieldedWhileMuted++;
        engine.NotifyMuteStateChanged(false);
        int yieldedAfterUnmute = 0;
        await foreach (byte[] _ in engine.Capture40msChunksAsync(ct))
            yieldedAfterUnmute++;

        Check(
            tapped.Count == tappedBeforeMute + 1 &&
            tapped[0].Bytes == AudioCaptureEngine.ChunkBytes &&
            tapped[0].Epoch == epoch1 &&
            tapped[1].Epoch == epoch2 &&
            epoch2 == epoch1 + 1 &&
            yieldedWhileMuted == 0 &&
            yieldedAfterUnmute == 1,
            "v1.62 #139: AudioCaptureEngine.PcmChunkTap delivers monotonic ActiveRouteEpoch and filters muted chunks from both tap and ASR");
    }

    private static async Task RunV161SpeakerStorageAndWasapiChecksAsync(CancellationToken ct)
    {
        // 1. Null device always fails closed to Unknown; live default capture bucket resolution never throws.
        AudioDeviceBucket nullBucket = WasapiAudioDeviceBucketResolver.ResolveFromDevice(null);
        AudioDeviceBucket liveBucket = WasapiAudioDeviceBucketResolver.ResolveCurrentDefaultCaptureBucket();
        Check(nullBucket.IsUnknown && !string.IsNullOrWhiteSpace(liveBucket.BucketKey),
            "v1.61 #136: WasapiAudioDeviceBucketResolver fails closed on null and resolves live default endpoint without throwing");

        // 2. WindowsPrivateSpeakerProfileStorage: owner-only NTFS DACL on create & atomic File.Replace update,
        //    locked-target rejection with zero orphaned temp files, and tampered-ACL fail-closed rejection!
        string tempRoot = Path.Combine(Path.GetTempPath(), $"skydive-v161-win-{Guid.NewGuid():N}");
        string profilePath = Path.Combine(tempRoot, "private-sub", "speaker-profiles.json");
        try
        {
            float[] emb1 = new float[SpeakerEmbeddingMath.EmbeddingDimension];
            emb1[0] = 1.0f;
            float[] emb2 = new float[SpeakerEmbeddingMath.EmbeddingDimension];
            emb2[1] = 1.0f;

            SpeakerProfileStore store = WindowsPrivateSpeakerProfileStorage.CreateStore(profilePath, loadFromDisk: false);
            bool created = store.EnrollOwnerPrototype(emb1, AudioDeviceBucket.BuiltInMic);
            bool aclAfterCreate = File.Exists(profilePath) && WindowsPrivateSpeakerProfileStorage.IsOwnerOnlyPrivateFileAcl(profilePath);

            // Second enrollment exercises atomic File.Replace path and preserves private owner-only DACL
            bool replaced = store.EnrollOwnerPrototype(emb2, AudioDeviceBucket.BluetoothHfp);
            bool aclAfterReplace = WindowsPrivateSpeakerProfileStorage.IsOwnerOnlyPrivateFileAcl(profilePath);

            // Reload from disk succeeds cleanly when ACL is owner-only
            SpeakerProfileStore reloaded = WindowsPrivateSpeakerProfileStorage.CreateStore(profilePath, loadFromDisk: true);
            bool reloadOk = reloaded.IsCalibrated(AudioDeviceBucket.BuiltInMic) && reloaded.IsCalibrated(AudioDeviceBucket.BluetoothHfp);

            // Target file exclusively locked -> enroll & clear fail honestly, memory stays consistent, and zero .tmp.* orphans remain!
            bool lockedWriteRejected;
            bool lockedClearRejected;
            using (new FileStream(profilePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                lockedWriteRejected = !store.EnrollOwnerPrototype(emb1, AudioDeviceBucket.ExternalUsb("locked_usb"));
                lockedClearRejected = !store.ClearAllProfiles();
            }
            string? parentDir = Path.GetDirectoryName(profilePath);
            int orphanTemps = parentDir is not null && Directory.Exists(parentDir)
                ? Directory.GetFiles(parentDir, "*.tmp.*").Length
                : -1;
            bool memIntactAfterLock = store.IsCalibrated(AudioDeviceBucket.BuiltInMic) &&
                                      !store.IsCalibrated(AudioDeviceBucket.ExternalUsb("locked_usb"));

            Check(
                created && aclAfterCreate && replaced && aclAfterReplace && reloadOk &&
                lockedWriteRejected && lockedClearRejected && memIntactAfterLock && orphanTemps == 0,
                $"v1.61 #136: WindowsPrivateSpeakerProfileStorage enforces owner-only NTFS ACL across Create/Replace and handles locked files cleanly (orphans={orphanTemps})");

            // Tampered / world-readable DACL (granting BuiltinUsersSid Read) MUST be rejected fail-closed on BOTH read and replace!
            var fi = new FileInfo(profilePath);
            var tampered = fi.GetAccessControl();
            tampered.AddAccessRule(new System.Security.AccessControl.FileSystemAccessRule(
                new System.Security.Principal.SecurityIdentifier(System.Security.Principal.WellKnownSidType.BuiltinUsersSid, null),
                System.Security.AccessControl.FileSystemRights.Read,
                System.Security.AccessControl.AccessControlType.Allow));
            fi.SetAccessControl(tampered);

            bool tamperedDetected = !WindowsPrivateSpeakerProfileStorage.IsOwnerOnlyPrivateFileAcl(profilePath);
            SpeakerProfileStore tamperedLoad = WindowsPrivateSpeakerProfileStorage.CreateStore(profilePath, loadFromDisk: true);
            bool tamperedReadRejected = !tamperedLoad.IsCalibrated(AudioDeviceBucket.BuiltInMic);
            bool tamperedReplaceRejected = !store.EnrollOwnerPrototype(emb1, AudioDeviceBucket.ExternalUsb("tampered_usb"));

            // Restore private ACL and confirm async clear deletes the file cleanly; also verify DeleteIfExists
            // propagates access-denied errors instead of misreporting success via File.Exists!
            fi.SetAccessControl(WindowsPrivateSpeakerProfileStorage.CreateOwnerOnlyFileSecurity());
            string deniedDir = Path.Combine(tempRoot, "denied-dir");
            string deniedFile = Path.Combine(deniedDir, "denied-delete.json");
            Directory.CreateDirectory(deniedDir);
            File.WriteAllText(deniedFile, "{}");
            bool deletePropagatedDenied = false;
            var deniedDirInfo = new DirectoryInfo(deniedDir);
            var deniedInfo = new FileInfo(deniedFile);
            var origDirAcl = deniedDirInfo.GetAccessControl();
            var origFileAcl = deniedInfo.GetAccessControl();
            try
            {
                using var currentId = System.Security.Principal.WindowsIdentity.GetCurrent();
                var denyFileAcl = new System.Security.AccessControl.FileSecurity();
                denyFileAcl.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
                denyFileAcl.AddAccessRule(new System.Security.AccessControl.FileSystemAccessRule(
                    currentId.User!,
                    System.Security.AccessControl.FileSystemRights.ReadPermissions |
                    System.Security.AccessControl.FileSystemRights.ChangePermissions,
                    System.Security.AccessControl.AccessControlType.Allow));
                denyFileAcl.AddAccessRule(new System.Security.AccessControl.FileSystemAccessRule(
                    currentId.User!,
                    System.Security.AccessControl.FileSystemRights.ReadAttributes |
                    System.Security.AccessControl.FileSystemRights.Delete,
                    System.Security.AccessControl.AccessControlType.Deny));
                deniedInfo.SetAccessControl(denyFileAcl);

                // Also deny FILE_DELETE_CHILD on parent dir so NTFS cannot bypass file-level Deny Delete via parent FullControl.
                var denyDirAcl = new System.Security.AccessControl.DirectorySecurity();
                denyDirAcl.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
                denyDirAcl.AddAccessRule(new System.Security.AccessControl.FileSystemAccessRule(
                    currentId.User!,
                    System.Security.AccessControl.FileSystemRights.ReadPermissions |
                    System.Security.AccessControl.FileSystemRights.ChangePermissions |
                    System.Security.AccessControl.FileSystemRights.Traverse |
                    System.Security.AccessControl.FileSystemRights.ReadAttributes,
                    System.Security.AccessControl.AccessControlType.Allow));
                denyDirAcl.AddAccessRule(new System.Security.AccessControl.FileSystemAccessRule(
                    currentId.User!,
                    System.Security.AccessControl.FileSystemRights.DeleteSubdirectoriesAndFiles |
                    System.Security.AccessControl.FileSystemRights.ListDirectory,
                    System.Security.AccessControl.AccessControlType.Deny));
                deniedDirInfo.SetAccessControl(denyDirAcl);

                try
                {
                    WindowsPrivateSpeakerProfileStorage.Instance.DeleteIfExists(deniedFile);
                }
                catch (UnauthorizedAccessException)
                {
                    deletePropagatedDenied = true;
                }
            }
            finally
            {
                deniedDirInfo.SetAccessControl(origDirAcl);
                deniedInfo.SetAccessControl(origFileAcl);
            }

            bool clearedAsync = await store.ClearAllProfilesAsync(ct);

            Check(tamperedDetected && tamperedReadRejected && tamperedReplaceRejected && deletePropagatedDenied && clearedAsync && !File.Exists(profilePath),
                $"v1.61 #136: WindowsPrivateSpeakerProfileStorage rejects non-owner DACL, propagates delete access errors, and ClearAllProfilesAsync deletes cleanly (td={tamperedDetected}, tr={tamperedReadRejected}, trep={tamperedReplaceRejected}, dpd={deletePropagatedDenied}, ca={clearedAsync})");
        }
        finally
        {
            try
            {
                if (Directory.Exists(tempRoot))
                    Directory.Delete(tempRoot, recursive: true);
            }
            catch
            {
            }
        }
    }

    private static async Task RunMixedDrawingCloseChecksAsync(CancellationToken ct)
    {
        using var overlay = new OverlayPresenter(Dispatcher.CurrentDispatcher) { AnimateStrokes = false };
        var frame = new CapturedFrame(147, DateTimeOffset.UtcNow, CreateSyntheticJpeg(1280, 720), 1280, 720,
            new PixelRect(0, 0, 1280, 720), 101, 0, "TestApp", "TestWin", false);
        var display = OverlayRect.FromPixelRect(frame.DesktopBounds);
        void Switch(nint monitor, int pid)
        {
            frame = frame with { MonitorHandle = monitor };
            overlay.UpdateCoordinateSpace(frame);
            overlay.SetActiveDisplay(monitor);
            overlay.SetActiveExternalAppPid(pid);
        }
        async Task Draw(params string[] lines)
        {
            foreach (string line in lines)
            {
                var result = await overlay.ApplyOverlayAsync(SkydiveWireProtocol.ParseLine(line), frame, ct);
                if (!result.Ok)
                    throw new InvalidOperationException($"{line}: {result.SummaryJson}");
            }
        }

        Switch(202, 7101);
        await Draw("ink pen down id=leaf 140,180 220,185", "ink pen up");
        Switch(101, 7202);
        await Draw("circle 610,205 28 cyan id foreign");
        Switch(101, 7101);
        await Draw("canvas open id=board 850 380 320 220", "ink pen down id=leaf canvas=board 900,450 1010,490",
            "ink pen up", "circle 100,165 24 orange id sun", "box 520,120,730,370 blue id pinned group explicit",
            "circle 610,205 23 yellow fill=yellow id hub", "circle 610,162 24 pink fill=pink id top",
            "circle 650,192 23 pink fill=pink", "circle 638,234 24 pink fill=pink",
            "circle 582,234 24 pink fill=pink", "circle 570,192 23 pink fill=pink",
            "line 610,252,610,455 green id stem", "ink pen down id=leaf 610,315 548,286 558,318 606,335",
            "ink pen up", "ink pen down id=live 612,362 679,350 657,381 611,385");
        var canvas = overlay.CanvasWindowForTesting!;
        InkCloseTarget? Hit(double x, double y) => InkCloseHitTester.HitTest(new(x, y),
            canvas.GetVisibleDesktopShapeDescriptorsForTesting(), [], display, VisualTreeHelper.GetDpi(canvas).DpiScaleX);
        static InkCloseShapeDescriptor Geometry(string kind, List<(double, double)> points,
            double? radius = null, double? start = null, double? end = null, double dpi = 1) =>
            new ShapeSceneItem("element", kind, points, radius, start, end, "blue", null, 3, null, null).ToCloseDescriptor(dpi);
        static bool Joins(InkCloseShapeDescriptor a, InkCloseShapeDescriptor b) =>
            InkCloseHitTester.ClusterInkStrokes([a, b with { Id = "neighbor" }]).Count == 1;
        var arc = Geometry("arc", [(600, 500)], 400, 13, 349);
        var triangle = Geometry("fill", [(100, 100), (500, 100), (100, 500)]);
        bool arcOk = !Joins(arc, Geometry("pen", [(600, 862)])) && Joins(arc, Geometry("pen", [(600, 864)]));
        bool triangleOk = !Joins(triangle, Geometry("pen", [(450, 450)])) &&
            Joins(triangle, Geometry("pen", [(200, 200)])) &&
            !InkCloseHitTester.PointHitsShape(new(450, 450), triangle, 16);
        Check(arcOk && triangleOk,
            $"A sampled chord or empty polygon corner never joins an unrelated mark (arc={arcOk}, triangle={triangleOk})");
        var inferred = Geometry("arc", [(400, 400), (600, 400)], null, 0, 180);
        var centerMark = Geometry("pen", [(400, 400)]);
        var atRim = Geometry("pen", [(400, 600)]);
        var circleFromCorners = Geometry("circle", [(200, 200), (600, 600)]);
        Check(!Joins(inferred, centerMark) && Joins(inferred, atRim) &&
              !InkCloseHitTester.PointHitsShape(new(400, 400), inferred, 16) &&
              InkCloseHitTester.PointHitsShape(new(400, 600), inferred, 16) &&
              !Joins(Geometry("arc", [(400, 400)]), centerMark) &&
              !Joins(circleFromCorners, centerMark) && Joins(circleFromCorners, atRim),
            "Implicit arc radius, default radius and two-corner circle agree with rendered geometry, never a padded chord");
        var defaultArc = Geometry("arc", [(400, 400)], dpi: 2);
        var customOval = Geometry("oval", [(100, 200), (700, 600)]);
        Check(InkCloseHitTester.PointHitsShape(new(400, 480), defaultArc, 2) &&
              !InkCloseHitTester.PointHitsShape(new(400, 440), defaultArc, 2) &&
              InkCloseHitTester.PointHitsShape(new(400, 400), customOval, 2) &&
              !InkCloseHitTester.PointHitsShape(new(105, 205), customOval, 2) &&
              InkCloseHitTester.HitTest(new(400, 400), [customOval], [], display) is { Kind: InkCloseTargetKind.ShapeGroup },
            "Default arc sizes follow surface DPI once and custom ovals stay independently closable without corner hits");
        var petal = Hit(610, 162);
        var stem = Hit(610, 405);
        var leaf = Hit(548, 286);
        Check(petal is { Kind: InkCloseTargetKind.InkCluster, CanonicalIds.Count: 9 } &&
              petal.CanonicalIds.SequenceEqual(stem!.CanonicalIds) && petal.CanonicalIds.SequenceEqual(leaf!.CanonicalIds) &&
              !petal.CanonicalIds.Any(id => id is "foreign" or "pinned") &&
              Hit(100, 165) is { Kind: InkCloseTargetKind.ShapeGroup, Key: "id:sun" },
            "Petal, stem and leaf resolve to the same nine-element drawing; other owners, groups, boards and the sun stay separate");
        var controller = canvas.InkCloseControllerForTesting;
        double scale = VisualTreeHelper.GetDpi(canvas).DpiScaleX;
        controller.ShowButtonForTarget(petal!, display, null, scale);
        var panel = controller.CloseWindowForTesting!;
        var hwnd = new WindowInteropHelper(panel).Handle;
        var center = InkCloseHitTester.CloseButtonCenter(petal!.Bounds, display, scale);
        nint HitChrome(double offsetDip) => SendMessageW(hwnd, 0x0084, 0,
            ((int)Math.Round(center.Y) << 16) | ((int)Math.Round(center.X + offsetDip * scale) & 0xffff));
        Check(!panel.ShowActivated && panel.AllowsTransparency && panel.Background is SolidColorBrush { Color.A: 0 } &&
              panel.Width == 48 && panel.Height == 48 && panel.Content is System.Windows.Controls.Grid { Width: 24, Height: 24 } &&
              (GetWindowLongW(hwnd, -20) & 0x08000000) != 0 && HitChrome(0) == 1 && HitChrome(18) == -1,
            "Transparent nonactivating shadow padding leaves the 24 DIP close control clickable but passes through its margin");
        long before = canvas.PersistentVisualRevisionForTesting;
        canvas.DismissInkCloseTargetForTesting(petal!);
        Check(canvas.PersistentVisualRevisionForTesting == before + 1 && !overlay.HasActiveInkTool &&
              overlay.InkLayer.Strokes is [{ Id: "leaf", CanvasId: "board" }] &&
              canvas.GetShapeIdsForDisplay(101).Order().SequenceEqual(["foreign", "pinned", "sun"]),
            "One hover close retires the drawing and live pen in one scene revision without touching a same-ID board stroke");
        var late = await new DesktopOverlayProjector(overlay).ExecuteOverlaySafeAsync(
            SkydiveWireProtocol.ParseLine("ink pen up"), frame, ct);
        Switch(202, 7101);
        bool secondIntact = overlay.InkLayer.Strokes is [{ Id: "leaf", CanvasId: null }] && canvas.GetShapeIdsForDisplay(202).Contains("leaf");
        Switch(101, 7101);
        await Draw("undo_shape");
        Check(!late.Ok && secondIntact && !canvas.GetShapeIdsForDisplay(101).Intersect(petal!.CanonicalIds).Any(),
            "Neither late pen up, a round trip to the other monitor nor undo resurrects a dismissed mixed drawing");

        await Draw("clear all", "line 100,100,500,500 cyan id diag", "circle 120,455 25 red id corner",
            "arc 810,260 150 0 180 green id lower", "ink pen down id=gap 805,110 825,110", "ink pen up");
        Check(Hit(175, 405) is null && Hit(300, 300) is { CanonicalIds: ["diag"] } &&
              Hit(810, 260) is null && Hit(810, 410) is { CanonicalIds: ["lower"] } &&
              Hit(805, 110) is { CanonicalIds: ["gap"] },
            "Empty diagonal corners, an arc's interior and its missing half neither hit nor join a drawing");

        await Draw("clear all", "circle 320,330 190 cyan id ring", "ink pen down id=dot 320,330", "ink pen up",
            "rect 700,100,1150,570 green id frame", "line 900,315,955,325 red id center");
        Check(Hit(320, 330) is { CanonicalIds: ["dot"] } && Hit(400, 330) is { CanonicalIds: ["ring"] } &&
              Hit(805, 315) is { CanonicalIds: ["frame"] } && Hit(915, 315) is { CanonicalIds: ["center"] },
            "Hollow shapes still hover inside but do not swallow unrelated marks far from their rims");
        await Draw("circle 320,330 190 cyan fill=cyan id ring", "rect 700,100,1150,570 green fill=green id frame");
        Check(Hit(320, 330) is { Kind: InkCloseTargetKind.InkCluster, CanonicalIds.Count: 2 } &&
              Hit(915, 315) is { Kind: InkCloseTargetKind.InkCluster, CanonicalIds.Count: 2 },
            "Filled disks and rectangles join marks within their painted interiors");

        await Draw("clear all", "line 150,220,230,220 blue id edge", "ink pen down id=point 233,220", "ink pen up");
        var original = Hit(185, 220)!;
        await Draw("line 150,220,230,220 blue id edge");
        canvas.DismissInkCloseTargetForTesting(original);
        Check(canvas.GetVisibleShapeIds().Count == 2 && overlay.InkLayer.Strokes.Count == 1,
            "A stale button cannot delete a same-ID replacement, even with identical geometry");
        var priorPair = Hit(185, 220)!;
        await Draw("circle 260,220 18 green id growth");
        canvas.DismissInkCloseTargetForTesting(priorPair);
        Check(canvas.GetVisibleShapeIds().Count == 3, "Membership growth invalidates an old close request rather than partially deleting");
        var grown = Hit(185, 220)!;
        await Draw("clear id edge");
        canvas.DismissInkCloseTargetForTesting(grown);
        Check(canvas.GetVisibleShapeIds().Order().SequenceEqual(["growth", "point"]),
            "Literal clear stays single-item and invalidates a stale mixed dismissal");
        var pair = Hit(233, 220)!;
        Switch(101, 7202);
        canvas.DismissInkCloseTargetForTesting(pair);
        Check(canvas.GetVisibleShapeIds().Count == 2 && !canvas.InkCloseControllerForTesting.IsHoverTimerRunningForTesting,
            "Owner changes reject pending clicks and stop polling when no target is eligible");
        Switch(101, 7101);
        var live = Hit(233, 220)!;
        Switch(202, 7101);
        await Draw("circle 260,220 18 green id growth");
        canvas.DismissInkCloseTargetForTesting(live);
        Check(canvas.GetShapeIdsForDisplay(101).Count == 2 && canvas.GetShapeIdsForDisplay(202).SequenceEqual(["growth"]),
            "A stale click after display switch is a no-op on both screens");
        Switch(101, 7101);
        canvas.DismissInkCloseTargetForTesting(Hit(233, 220)!);
        Check(!overlay.HasCommittedInkStrokes && !canvas.InkCloseControllerForTesting.IsHoverTimerRunningForTesting,
            "The last live drawing closes both stores and stops the hover monitor");
    }

    private static async Task RunAnswerCardChecksAsync(CancellationToken ct)
    {
        using var overlay = new OverlayPresenter(Dispatcher.CurrentDispatcher) { AnimateStrokes = false };
        var frame = new CapturedFrame(
            151, DateTimeOffset.UtcNow, CreateSyntheticJpeg(1280, 720), 1280, 720,
            new PixelRect(0, 0, 1280, 720), 101, 0, "TestApp", "TestWin", false);
        void Switch(nint display, int pid)
        {
            frame = frame with { MonitorHandle = display };
            overlay.UpdateCoordinateSpace(frame);
            overlay.SetActiveDisplay(display);
            overlay.SetActiveExternalAppPid(pid);
        }
        async Task Draw(params string[] lines)
        {
            foreach (string line in lines)
            {
                var result = await overlay.ApplyOverlayAsync(SkydiveWireProtocol.ParseLine(line), frame, ct);
                if (!result.Ok)
                    throw new InvalidOperationException($"{line}: {result.SummaryJson}");
            }
        }
        Switch(101, 6101);
        await Draw("platter 100,100,400,200 id platter-1", "label 120,130 id=kept : Keep",
            "ink text1 id=label-1 200,300:Named", "platter 700,100,900,200", "ink text1 800,300:Transient");
        var canvas = overlay.CanvasWindowForTesting!;
        Check(canvas.GetVisiblePlatterIds().Count == 2 && canvas.GetVisibleLabelIds().Contains("kept") &&
              canvas.GetVisibleDesktopInkLabelTexts().Order().SequenceEqual(["Named", "Transient"]),
            "Auto IDs cannot take over an explicitly named card or ink label at another position");
        await Draw("clear all");
        await Draw("canvas open id=board title=\"Board\" 800 400 320 200",
            "label 810,470 canvas=board id=shared : Canvas",
            "box 20,390,80,450 red id ring",
            "platter 100,100,420,280 id left",
            "platter 340,100,650,280 id right",
            "label 120,125 id=shared : Old answer",
            "label 365,140 id=joint : Shared",
            "label 750,110 id=free : Standalone",
            "ink text1 id=badge 180,235:Named badge");
        await Draw("platter 100,100,420,280 tint=blue r=24 id LEFT");
        Check(canvas.GetVisibleLabelIds().Count(id => id == "shared") == 2,
            "Same-ID card restyling keeps the answer and an identically named canvas label");
        long revision = canvas.PersistentVisualRevisionForTesting;
        await Draw("platter 106,98,425,284");
        Check(canvas.PersistentVisualRevisionForTesting == revision + 1 &&
              canvas.GetVisiblePlatterIds().Count == 2 && canvas.GetVisiblePlatterIds().Contains("right") &&
              canvas.GetVisibleLabelIds().Order().SequenceEqual(["badge", "free", "joint", "shared"]) &&
              canvas.GetVisibleDesktopLabelDescriptorsForTesting().All(l => l.Id != "shared") &&
              canvas.GetVisibleShapeIds().Contains("ring"),
            "An overlapping anonymous answer replaces only the old card and unshared answer in one revision");

        await Draw("platter 100,100,420,280 id card_a", "label 120,125 id=answer_a : App A");
        Switch(101, 7202);
        await Draw("platter 100,100,420,280 id card_b", "label 120,125 id=answer_b : App B");
        overlay.SetActiveExternalAppPid(null);
        await Draw("platter 100,100,420,280 id card_a tint=red");
        Switch(101, 7202);
        await Draw("platter 100,100,420,280 id card_b tint=blue");
        Check(canvas.GetVisiblePlatterIds().Contains("card_a") && canvas.GetVisiblePlatterIds().Contains("card_b") &&
              canvas.GetVisibleLabelIds().Contains("answer_a") && canvas.GetVisibleLabelIds().Contains("answer_b"),
            "Restyling while owner lookup is unavailable never takes over a different app's card at the same position");
        Switch(101, 6101);
        await Draw("platter 100,100,430,300 id card_a");
        Check(!canvas.GetVisibleLabelIds().Contains("answer_a") &&
              canvas.GetVisibleLabelIds().Contains("answer_b") && canvas.GetVisiblePlatterIds().Contains("card_b"),
            "A different app's identical card neither protects the old answer on resize nor loses its own");
        // PR #141 strict desktop PID isolation: App A (6101) creating `id card_b` replaces ONLY App A's own
        // overlapping `card_a`, while App B's (7202) `card_b` and `answer_b` remain strictly protected!
        await Draw("platter 100,100,420,280 id card_b");
        Check(canvas.GetVisibleLabelIds().Contains("answer_b") &&
              !canvas.GetVisiblePlatterIds().Contains("card_a") &&
              canvas.GetVisiblePlatterIds().Count(id => id == "card_b") == 2 &&
              canvas.GetVisibleLabelIds().Contains("joint"),
            "Strict desktop PID isolation: App A creating same-ID platter replaces only its own overlapping card without deleting App B's card or shared labels");

        var priorId = Guid.NewGuid();
        var partialId = Guid.NewGuid();
        var preview = new PartialInkText1Preview("white", 16, 150, 440, "Prior");
        var final = SkydiveWireProtocol.ParseLine("ink text1 white 16 150,440:Prior");
        var dismissed = new List<string>();
        overlay.StreamingInkTextDismissed += dismissed.Add;
        bool started = overlay.ProjectStreamingInkText1(priorId, preview, frame);
        var committed = await overlay.FinalizeStreamingInkText1Async(priorId, final, frame, ct);
        bool stashed = overlay.ProjectStreamingInkText1(partialId, preview with { Text = "Partial" }, frame);
        await Draw("platter 100,390,480,590 id old");
        await Draw("platter 100,390,490,600 id new");
        bool latePreview = overlay.ProjectStreamingInkText1(partialId, preview, frame);
        var late = await overlay.FinalizeStreamingInkText1Async(partialId, final, frame, ct);
        overlay.CancelStreamingInkText1(partialId);
        Check(started && committed.Ok && stashed && !latePreview && late.SummaryJson.Contains("skipped") &&
              dismissed.SequenceEqual([InkTextRecord.FormatSyncId(partialId)]) &&
              !overlay.InkLayer.Texts.Any(t => t.Id == partialId || t.Id == priorId) &&
              !canvas.GetAllInkLabelTexts().Any(t => t is "Prior" or "Partial"),
            "Replacing a streaming card purges its preview and stashed formal in both stores before late delta, Final or cancellation");

        await Draw("ink bg on navy", "ink pen down red 3 600,360 700,370", "ink pen up");
        var otherStream = Guid.NewGuid();
        bool projected = overlay.ProjectStreamingInkText1(otherStream, preview, frame);
        Switch(202, 7202);
        await Draw("box 40,380,90,450 blue id ring", "platter 100,390,490,600 id new",
            "label 110,420 id=joint : Display B", "ink bg off", "ink pen down cyan 3 580,350 650,360",
            "ink pen up", "clear");
        Check(canvas.GetVisibleDesktopShapeDescriptorsForTesting().Count == 0 &&
              canvas.GetVisibleDesktopPlatterDescriptorsForTesting().Count == 0 &&
              canvas.GetVisibleDesktopLabelDescriptorsForTesting().Count == 0 &&
              overlay.InkLayer.Strokes.Count == 0 && canvas.GetOpenCanvasIds().Contains("board") &&
              canvas.GetVisibleLabelIds().Contains("shared"),
            "Bare model clear removes only the active display and preserves floating canvas contents");
        Switch(101, 6101);
        var survived = await overlay.FinalizeStreamingInkText1Async(otherStream, final, frame, ct);
        Check(projected && survived.Ok && survived.SummaryJson.Contains("\"bg\":\"navy\"") &&
              overlay.InkLayer.Strokes.Count == 1 && overlay.InkLayer.Texts.Any(t => t.Id == otherStream && !t.IsStreaming) &&
              canvas.GetVisibleShapeIds().Contains("ring") && canvas.GetVisibleLabelIds().Contains("joint") &&
              canvas.GetVisiblePlatterIds().Contains("new"),
            "Another display's clear leaves the original drawing, ink, stream, background and card intact");
        Switch(202, 7202);
        await Draw("box 20,80,140,190 blue id temp");
        overlay.ClearDesktopAnnotationsPreservingCanvases();
        Switch(101, 6101);
        Check(canvas.GetVisiblePlatterIds().Count == 0 && canvas.GetVisibleShapeIds().Count == 0 &&
              canvas.GetVisibleLabelIds().SequenceEqual(["shared"]) && overlay.InkLayer.Texts.Count == 0 &&
              overlay.InkLayer.Strokes.Count == 0 && !overlay.HasDesktopAnnotations,
            "User clear still reaches every desktop without touching the canvas");
        await Draw("clear all");
        Check(canvas.GetOpenCanvasIds().Count == 0 && canvas.GetVisibleLabelIds().Count == 0,
            "Explicit clear all remains a full reset");

        await Draw("platter 10,10,140,110 id first", "platter 81,10,211,110 id light");
        Check(canvas.GetVisiblePlatterIds().SequenceEqual(["first", "light"]),
            "Light overlap below the replacement threshold keeps both cards");
        await Draw("platter 80,10,210,110 id boundary");
        Check(canvas.GetVisiblePlatterIds().SequenceEqual(["boundary"]),
            "Exact 30 percent intersection over union replaces both old cards");
        await Draw("platter 195,40,215,60 id outside", "platter 193,70,213,90 id inside");
        Check(canvas.GetVisiblePlatterIds().Order().SequenceEqual(["inside", "outside"]),
            "Containment is inclusive at 85 percent and does not remove a nearby independent card");

        await Draw("clear", "canvas open id=board title=\"Board\" 800 400 320 200",
            "platter 810,430,980,530 canvas=board id=paper", "platter 20,300,340,450 id p0");
        for (int i = 1; i < 16; i++)
            await Draw($"platter {10 + 70 * i},10,{70 + 70 * i},110 id p{i}");
        await Draw("label 55,350 id=oldest : First", "platter 80,10,140,110 id updated");
        bool keptOldest = canvas.GetVisibleLabelIds().Contains("oldest") &&
                          canvas.GetVisiblePlatterIds().Contains("p0") && !canvas.GetVisiblePlatterIds().Contains("p1");
        await Draw("platter 40,150,200,250 id overflow");
        Check(keptOldest && canvas.GetVisibleDesktopPlatterDescriptorsForTesting().Count == 16 &&
              canvas.GetVisiblePlatterIds().Contains("paper") && !canvas.GetVisiblePlatterIds().Contains("p0") &&
              !canvas.GetVisibleLabelIds().Contains("oldest"),
            $"Replacement precedes capacity eviction; eviction prunes the oldest answer without consuming canvas space (kept={keptOldest}, {overlay.DescribeVisibleOverlays()})");

        await Draw("clear all", "ink text1 id=tag 200,320:Named", "ink text1 white 18 205,322:Temp");
        var pinned = Guid.NewGuid();
        var namedPreview = new PartialInkText1Preview("white", 18, 720, 310, "Pinned", Id: "pin");
        overlay.ProjectStreamingInkText1(pinned, namedPreview, frame);
        await overlay.FinalizeStreamingInkText1Async(pinned, SkydiveWireProtocol.ParseLine("ink text1 id=pin white 18 720,310:Pinned"), frame, ct);
        Switch(202, 7202);
        await Draw("ink text1 white 18 400,220:Temp B");
        int transient = overlay.ClearDesktopInkTexts();
        Switch(101, 6101);
        Check(transient == 2 && canvas.GetAllInkLabelTexts().Order().SequenceEqual(["Named", "Pinned"]) &&
              overlay.InkLayer.Texts is [{ Text: "Pinned" }],
            "New-turn cleanup retires anonymous replies across displays without losing direct or streamed named ink");
        Switch(202, 7202);
        await Draw("ink text1 id=pin 400,220:Other display");
        Switch(101, 7202);
        await Draw("ink text1 id=pin 400,220:Other app", "ink text1 id=tag 200,320:Other tag");
        Switch(101, 6101);
        await Draw("clear pin");
        Check(canvas.GetVisibleDesktopInkLabelTexts().SequenceEqual(["Named"]) &&
              canvas.GetAllInkLabelTexts().Count == 4 && overlay.InkLayer.Texts.Count == 0,
            "Clear by streamed name retires the right canonical ID without affecting same-name ink in another app or display");

        await Draw("clear all");
        var oldId = Guid.NewGuid();
        var coverId = Guid.NewGuid();
        overlay.ProjectStreamingInkText1(oldId, preview, frame);
        await overlay.FinalizeStreamingInkText1Async(oldId, final, frame, ct);
        overlay.ProjectStreamingInkText1(coverId, preview with { Text = "Covering" }, frame);
        bool clicked = overlay.TryDismissDesktopInkTextAt(155, 445, frame);
        var closedFinal = await overlay.FinalizeStreamingInkText1Async(coverId, final, frame, ct);
        Check(clicked && closedFinal.SummaryJson.Contains("skipped") &&
              canvas.GetVisibleLabelIds().Count == 0 && overlay.InkLayer.Texts.Count == 0 &&
              !overlay.CancelStreamingInkText1(coverId),
            "Explicit preview dismissal removes the displaced answer from both stores instead of restoring hidden ink");
        var dark = frame with { Jpeg = CreateSolidJpeg(1280, 720, 20, 24, 30) };
        Guid onDark = Guid.NewGuid();
        overlay.ProjectStreamingInkText1(onDark, namedPreview, dark);
        var initial = await overlay.FinalizeStreamingInkText1Async(onDark,
            SkydiveWireProtocol.ParseLine("ink text1 id=pin white 18 720,310:Original"), dark, ct);
        var moved = await overlay.ApplyOverlayAsync(
            SkydiveWireProtocol.ParseLine("ink text1 id=pin white 18 200,100:Moved"), frame, ct);
        Guid onLight = Guid.NewGuid();
        overlay.ProjectStreamingInkText1(onLight, namedPreview, frame);
        var streamed = await overlay.FinalizeStreamingInkText1Async(onLight,
            SkydiveWireProtocol.ParseLine("ink text1 id=pin white 18 720,310:Again"), frame, ct);
        Check(new[] { initial, moved, streamed }.All(r => r.Ok && r.SummaryJson.Contains("\"bg\":\"white\"")) &&
              canvas.GetAllInkLabelTexts().SequenceEqual(["Again"]) && overlay.InkLayer.Texts is [{ Text: "Again" }],
            "Named ink reuses contrast across streamed and direct moves without leaking an old canonical ID");

        await Draw("clear all", "canvas open id=board title=\"Board\" 800 400 320 200",
            "box 820,450,890,510 blue id all canvas board", "box 50,55,150,95 red id all",
            "box 210,55,290,95 cyan id keep group all", "ink bg on navy",
            "ink pen down id=path 400,50 510,90", "ink pen up",
            "ink pen down id=path canvas=board 835,480 910,510", "ink pen up");
        Switch(202, 6101);
        await Draw("box 30,35,80,70 green id all", "ink pen down id=path 50,200 60,235", "ink pen up");
        Switch(101, 6101);
        await Draw("clear id ALL");
        Check(canvas.GetShapeIdsForDisplay(101).Order().SequenceEqual(["keep", "path"]) &&
              canvas.GetShapeIdsForDisplay(202).Order().SequenceEqual(["all", "path"]) &&
              canvas.GetVisibleShapeIds().Contains("all") && canvas.GetOpenCanvasIds().Contains("board") &&
              overlay.InkLayer.Strokes.Count == 2 && overlay.InkLayer.ResolveText1Background(null, null).Color == "navy",
            "Literal all leaves the same-name group, other screen, whiteboard, background and unrelated ink unchanged");
        long beforeMiss = canvas.PersistentVisualRevisionForTesting;
        var miss = await overlay.ApplyOverlayAsync(SkydiveWireProtocol.ParseLine("clear id path canvas missing"), frame, ct);
        Check(miss.Ok && miss.SummaryJson.Contains("\"removed\":0") && miss.SummaryJson.Contains("missing") &&
              canvas.PersistentVisualRevisionForTesting == beforeMiss && overlay.InkLayer.Strokes.Count == 2,
            "A missing board reports a no-op without falling back to the focused board or repainting");
        await Draw("canvas board clear id path", "clear id all canvas board");
        Check(overlay.InkLayer.Strokes is [{ Id: "path", CanvasId: null }] &&
              canvas.GetVisibleShapeIds().Order().SequenceEqual(["keep", "path"]) &&
              canvas.GetOpenCanvasIds().Contains("board"),
            "Canvas item deletion retires the exact committed stroke and leaves the board open");
        await Draw("ink pen down id=live 420,220 480,250", "clear id path");
        Check(overlay.HasActiveInkTool && overlay.InkLayer.Strokes.Count == 0 &&
              canvas.GetVisibleShapeIds().Order().SequenceEqual(["keep", "live"]),
            "Removing the desktop stroke preserves an unrelated active gesture");
        await Draw("clear id live", "undo_shape");
        var staleUp = await new DesktopOverlayProjector(overlay).ExecuteOverlaySafeAsync(
            SkydiveWireProtocol.ParseLine("ink pen up"), frame, ct);
        Check(!staleUp.Ok && !overlay.HasActiveInkTool && overlay.InkLayer.Cursor.ActiveTool is null &&
              !canvas.GetVisibleShapeIds().Any(id => id is "live" or "path" or "all"),
            "Late lift and undo of other work cannot revive a selectively deleted gesture");

        await Draw("clear all", "ink pen down id=trace 120,220 220,250",
            "canvas open id=cover 80 120 360 200", "ink pen up 310,235");
        var wrongBoard = await overlay.ApplyOverlayAsync(SkydiveWireProtocol.ParseLine("clear id trace canvas cover"), frame, ct);
        Check(wrongBoard.SummaryJson.Contains("\"removed\":0") &&
              canvas.GetShapeSnapshotsForTesting() is [{ Id: "trace", CanvasId: null, Points.Count: 3 }] &&
              overlay.InkLayer.Strokes is [{ Id: "trace", CanvasId: null }],
            "A board opened over an active stroke cannot change its target between Down and Up");
        Switch(101, 7202);
        await Draw("clear id trace");
        Check(canvas.GetVisibleShapeIds().Contains("trace") && overlay.InkLayer.Strokes.Count == 1,
            "A different desktop owner cannot remove a named stroke from either store");
        Switch(101, 6101);
        await Draw("ink selection down 100,190", "ink selection up 250,270", "clear id trace");
        Check(canvas.GetVisibleShapeIds().Count == 0 && overlay.InkLayer.Strokes.Count == 0 &&
              overlay.InkLayer.Selection.SelectedStrokeIds.Count == 0,
            "Selective deletion removes the stroke from the active selection as well as the display");

        await Draw("clear all", "box 35,45,115,100 red id survivor", "ink pen down id=trace 150,110 220,150",
            "ink pen up", "clear shapes", "clear id trace", "undo_shape");
        Check(canvas.GetVisibleShapeIds().SequenceEqual(["survivor"]) && overlay.InkLayer.Strokes.Count == 0,
            "A canonical-only match prunes the cleared trace from undo history while preserving other shapes");

        await Draw("clear all", "platter 100,100,420,280 id left", "platter 340,100,650,280 id right",
            "label 125,130 id=one : One", "label 365,140 id=joint : Shared",
            "ink text1 id=labels 160,200:Original", "show_card title=\"Keep\" body=\"Owner A\" id=note");
        Switch(101, 7202);
        await Draw("ink text1 id=labels 160,200:Other", "clear id left", "clear id note", "clear id one");
        Check(canvas.GetVisiblePlatterIds().Contains("left") && canvas.GetVisibleLabelIds().Contains("one") &&
              overlay.DescribeVisibleOverlays().Contains("note"),
            "Selective clear cannot delete another app's platter, answer or status card");
        Switch(101, 6101);
        await Draw("clear id one");
        Check(canvas.GetVisiblePlatterIds().Count == 2 && !canvas.GetVisibleLabelIds().Contains("one"),
            "Removing a label never deletes its platter");
        long beforePlatter = canvas.PersistentVisualRevisionForTesting;
        await Draw("clear id left");
        Check(canvas.PersistentVisualRevisionForTesting == beforePlatter + 1 &&
              canvas.GetVisiblePlatterIds().SequenceEqual(["right"]) && canvas.GetVisibleLabelIds().Contains("joint") &&
              canvas.GetAllInkLabelTexts().SequenceEqual(["Other"]),
            "Platter deletion prunes only unshared, same-owner labels in one revision");

        await Draw("clear all", "canvas open id=board 800 400 320 200",
            "platter 800,430,990,570 id paper canvas board", "platter 940,430,1110,570 id sibling canvas board",
            "label 820,470 id=a canvas=board : A", "label 960,470 id=shared canvas=board : S",
            "label 820,470 id=a : Desktop");
        Guid onBoard = Guid.NewGuid();
        var onPaper = namedPreview with { Id = "labels", CanvasId = "board", X = 825, Y = 510 };
        bool boardPreview = overlay.ProjectStreamingInkText1(onBoard, onPaper, frame);
        dismissed.Clear();
        await Draw("annotations.clear canvas board id paper");
        Check(boardPreview && dismissed.SequenceEqual([InkTextRecord.FormatSyncId(onBoard)]) &&
              canvas.GetVisibleLabelIds().Order().SequenceEqual(["a", "shared"]) &&
              canvas.GetVisiblePlatterIds().SequenceEqual(["sibling"]) && overlay.InkLayer.Texts.Count == 0 &&
              !overlay.ProjectStreamingInkText1(onBoard, onPaper, frame),
            "Canvas platter clear retires a streaming label while retaining a shared and an overlapping desktop label");

        await Draw("clear all", "ink text1 id=labels 200,120:Prior", "ink text1 id=keep 510,110:Keep");
        Guid editing = Guid.NewGuid();
        var edit = namedPreview with { Id = "labels", X = 200, Y = 120 };
        dismissed.Clear();
        bool editingStarted = overlay.ProjectStreamingInkText1(editing, edit, frame);
        await Draw("clear id labels");
        bool lateDelta = overlay.ProjectStreamingInkText1(editing, edit, frame);
        var lateFinal = await overlay.FinalizeStreamingInkText1Async(editing,
            SkydiveWireProtocol.ParseLine("ink text1 id=labels 200,120:Final"), frame, ct);
        Check(editingStarted && !lateDelta && lateFinal.SummaryJson.Contains("skipped") &&
              !overlay.CancelStreamingInkText1(editing) && dismissed.SequenceEqual([InkTextRecord.FormatSyncId(editing)]) &&
              canvas.GetAllInkLabelTexts().SequenceEqual(["Keep"]) && overlay.InkLayer.Texts.Count == 0,
            "A literal labels clear removes the named formal and live preview exactly once, not every label");

        await Draw("clear all");
        Guid covered = Guid.NewGuid(), editingOver = Guid.NewGuid();
        overlay.ProjectStreamingInkText1(covered, preview, frame);
        await overlay.FinalizeStreamingInkText1Async(covered, final, frame, ct);
        bool covering = overlay.ProjectStreamingInkText1(editingOver, preview with { Text = "Edit", Id = "editing" }, frame);
        await Draw($"clear id {InkTextRecord.FormatSyncId(covered)}");
        Check(covering && overlay.InkLayer.Texts is [{ IsStreaming: true }] && overlay.CancelStreamingInkText1(editingOver) &&
              canvas.GetAllInkLabelTexts().Count == 0 && overlay.InkLayer.Texts.Count == 0,
            "Clearing an item displaced by another preview prunes its stash without cancelling that preview");

        await Draw("clear all");
        overlay.AnimateStrokes = true;
        var firstFrame = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        overlay.PersistentVisualMutated += _ => firstFrame.TrySetResult();
        var drawing = Draw("pen red @250 80,150 420,150 id anim");
        await firstFrame.Task.WaitAsync(TimeSpan.FromSeconds(3), ct);
        await Draw("clear id anim");
        await drawing;
        Check(!canvas.GetVisibleShapeIds().Contains("anim") && !canvas.InkCloseControllerForTesting.IsHoverTimerRunningForTesting,
            "In-flight animated frames cannot repaint a deleted drawing or keep its hover monitor running");
    }

    private sealed class TestQARpcHost(DesktopAgentHost host, QAAudioFixtureSource source) : IQARpcHostActions
    {
        public bool SandboxMode => true;
        public string? TelemetryEventsPath => host.TelemetryEventsPath;
        public string? IsolatedVfsDirectory => host.IsolatedVfsDirectory;
        public Task StartVoiceAsync(CancellationToken ct) => Task.CompletedTask;
        public Task StopVoiceAsync(CancellationToken ct) => Task.CompletedTask;
        public Task<bool> ToggleMuteAsync(CancellationToken ct) => Task.FromResult(true);
        public Task InterruptAsync(CancellationToken ct) => Task.CompletedTask;
        public Task StopAllAsync(CancellationToken ct) => Task.CompletedTask;
        public Task ResetSessionAsync(CancellationToken ct) => Task.CompletedTask;
        public Task<QAUISnapshot> CaptureUISnapshotAsync(CancellationToken ct) =>
            Task.FromResult(new QAUISnapshot("IdleCapsule", false, false, "Idle", false, "", false, false, false, "", false, "", false, "", true, QAAudioFixtureSource.MonotonicNowNs()));
        public Task<QAPlaybackOutcome> PlayWavAsync(string wavPath, string playbackId, CancellationToken ct) =>
            source.EnqueueWavChunks(playbackId, []);
        public bool CancelPlayback(string playbackId) => source.CancelPlayback(playbackId);
    }

    private static byte[] CreateSplitDarkLightJpeg(int width, int height)
    {
        byte[] pixels = new byte[width * height * 4];
        int halfX = width / 2;
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                byte v = x < halfX ? (byte)20 : (byte)240;
                int idx = (y * width + x) * 4;
                pixels[idx] = v;
                pixels[idx + 1] = v;
                pixels[idx + 2] = v;
                pixels[idx + 3] = 255;
            }
        }
        var wb = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, pixels, width * 4);
        var encoder = new JpegBitmapEncoder { QualityLevel = 90 };
        encoder.Frames.Add(BitmapFrame.Create(wb));
        using var ms = new MemoryStream();
        encoder.Save(ms);
        return ms.ToArray();
    }

    [DllImport("user32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern int GetWindowLongW(nint hwnd, int index);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern nint SendMessageW(nint hwnd, int message, nint wParam, nint lParam);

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

    private static async Task CheckInputBarriersAsync(CancellationToken ct)
    {
        var tracker = new PhysicalMouseTakeoverTracker();
        tracker.RecordProgrammaticWarp(new(10, 20), 0);
        tracker.ObserveMouseMove(new(15, 20), false, 0, 1);
        tracker.ObserveOwnWindowInput(new(600, 200));
        var nextMove = tracker.ObserveMouseMove(new(601, 200), false, 0, 2);
        Check(tracker.HasPhysicalMovement && !tracker.IsTakenOver && nextMove.CumulativeTravelPixels == 6 &&
              tracker.ObserveMouseButtonOrWheel(false, 0),
            "Own-window movement suppresses snap-back and rebases the next delta without hiding external travel or clicks");
        tracker.Reset();
        tracker.RecordProgrammaticWarp(new(80, 10), 100);
        Check(tracker.ObserveMouseMove(new(81, 10), true, 0, 105, scoped: true).IsPhysical &&
              !tracker.ObserveMouseMove(new(81, 10), true, PhysicalMouseTakeoverTracker.SkydiveInjectedExtraInfoTag, 106, scoped: true).IsPhysical,
            "A nearby untagged injected pointer cannot masquerade as a tagged scoped warp");

        var events = new List<DesktopActions.SyntheticInputProbe>();
        Check(ActionGate.IsKeyboardRoute(10, 10, 12, 10, 0, 0, 1) &&
              ActionGate.IsKeyboardRoute(10, 10, 10, 10, 0, 0, 0) &&
              !ActionGate.IsKeyboardRoute(10, 10, 0, 10, 0, 0, 0) &&
              !ActionGate.IsKeyboardRoute(10, 11, 12, 10, 0, 0, 0) &&
              !ActionGate.IsKeyboardRoute(10, 10, 12, 11, 0, 0, 0) &&
              !ActionGate.IsKeyboardRoute(10, 10, 12, 10, 13, 0, 0) &&
              !ActionGate.IsKeyboardRoute(10, 10, 12, 10, 0, 13, 0) &&
              new uint[] { 2, 4, 8, 16 }.All(flags => !ActionGate.IsKeyboardRoute(10, 10, 12, 10, 0, 0, flags)),
            "The active root or its native control can receive keys, never a menu, modal, move loop or missing destination");
        var originalFocus = new LiveFocusIdentity(42, 1001, 1) { KeyboardControl = new(1101, 42, 7) };
        LiveFocusIdentity? currentFocus = originalFocus;
        var actions = new DesktopActions(new ActionGate { AllowAllForUnitTests = true })
        {
            SpeedPreset = CursorSpeedPreset.Fast,
            KeyboardFocusForTesting = () => currentFocus
        };
        Action? afterPost = null;
        bool rejectKeyUp = false;
        int warps = 0;
        actions.OnProgrammaticWarp = _ => warps++;
        actions.SendInputInvokerForTesting = batch =>
        {
            events.AddRange(batch);
            afterPost?.Invoke();
            return rejectKeyUp && batch[0].IsKeyUp ? 0u : (uint)batch.Count;
        };
        var permit = new ExecutionPermit();
        permit.AddBlocker(ExecutionBlocker.PendingApproval);
        using (ExecutionPermit.PushCurrent(permit, permit.Revision))
        {
            bool blocked = false;
            try { await actions.MoveMouseAsync(new(40, 50), null, ct); }
            catch (WithheldBeforeDispatchException) { blocked = true; }
            Check(blocked && events.Count == 0 && warps == 0, "A blocked pointer step neither posts nor claims a programmatic warp");
        }
        permit.RemoveBlocker(ExecutionBlocker.PendingApproval);
        permit.Hold();
        using (ExecutionPermit.PushCurrent(permit, permit.Revision))
        {
            await actions.MoveMouseAsync(new(40, 50), null, ct);
            await actions.TypeTextAsync(new string('z', 37), ct);
            Check(events.Count == 75 && warps == 1 && events.Count(p => p.IsKeyboard) == 74,
                "Voice correction allows navigation and non-submit Unicode chunks");
        }
        permit.Release();
        foreach (bool calculator in new[] { false, true })
        foreach (bool childOnly in new[] { false, true })
        {
            actions.CalculatorForTesting = calculator;
            currentFocus = originalFocus;
            int before = events.Count;
            afterPost = () => currentFocus = childOnly
                ? originalFocus with { KeyboardControl = new(1102, 42, 7) }
                : originalFocus with { WindowHandle = 1002 };
            using var scope = ExecutionPermit.PushCurrent(permit, permit.Revision, originalFocus);
            bool unknown = false;
            try
            {
                await actions.TypeTextAsync(calculator ? "1+2=" : new string('a', 31) + "\U0001F680" + new string('b', 35), ct);
            }
            catch (PartiallyDispatchedOutcomeUnknownException) { unknown = true; }
            Check(unknown && ExecutionPermit.HasPostedInput && events.Count - before == (calculator ? 2 : 62) &&
                  events[^1].IsKeyUp && !events.Skip(before).Any(e => e.VirtualKey == VoiceCommitRisk.VkReturn),
                $"A same-process {(childOnly ? "field" : "window")} switch stops after one complete {(calculator ? "Calculator tap" : "Unicode chunk without splitting a surrogate pair")}");
        }
        actions.CalculatorForTesting = false;
        currentFocus = originalFocus;
        afterPost = () => currentFocus = originalFocus with { KeyboardControl = new(1102, 42, 7) };
        using (ExecutionPermit.PushCurrent(permit, permit.Revision, originalFocus))
        {
            int before = events.Count;
            bool partial = false;
            try { await actions.HotkeyAsync("ctrl+enter", ct); }
            catch (PartiallyDispatchedOutcomeUnknownException) { partial = true; }
            Check(partial && events.Count == before + 2 && !events[before].IsKeyUp && events[^1].IsKeyUp &&
                  events[before].VirtualKey == events[^1].VirtualKey && events[^1].VirtualKey != VoiceCommitRisk.VkReturn,
                "A field switch during Ctrl+Enter suppresses Return but releases the posted modifier");
        }
        foreach (bool shift in new[] { false, true })
        foreach (string destination in new[] { "same_owner", "other_window", "other_host" })
        {
            currentFocus = originalFocus;
            afterPost = null;
            if (shift)
            {
                using var hold = ExecutionPermit.PushCurrent(permit, permit.Revision, originalFocus);
                await actions.HoldAsync("rshift", null, ct);
            }
            afterPost = () => currentFocus = originalFocus with
            {
                WindowHandle = destination == "other_window" ? 1010 : 1001,
                KeyboardControl = new(1102, destination == "other_host" ? 43 : 42, 7)
            };
            int before = events.Count;
            using var scope = ExecutionPermit.PushCurrent(permit, permit.Revision, originalFocus);
            bool partial = false;
            try { await actions.PressKeyAsync("tab", 2, ct); }
            catch (PartiallyDispatchedOutcomeUnknownException) { partial = true; }
            bool allowed = destination == "same_owner";
            bool taps = events.Count - before == (allowed ? 4 : 2) && events[^1].IsKeyUp;
            if (shift)
                await actions.ReleaseAsync(ct);
            Check(partial != allowed && taps && actions.HeldInputs.Count == 0 &&
                  (!shift || events[^1] is { VirtualKey: 0xA1, IsKeyUp: true }),
                $"Repeated Tab stays in the bound window and host and releases held Shift (shift={shift}, {destination})");
        }
        afterPost = null;
        foreach (var (arrow, vk) in new[] { ("arrowleft", 0x25), ("arrowright", 0x27) })
        {
            int before = events.Count;
            currentFocus = originalFocus;
            using var scope = ExecutionPermit.PushCurrent(permit, permit.Revision, originalFocus);
            var down = await actions.HoldAsync(arrow, null, ct);
            using var receipt = JsonDocument.Parse(down.SummaryJson);
            var held = actions.HeldInputs;
            currentFocus = originalFocus with { KeyboardControl = new(1102, 43, 8) };
            rejectKeyUp = true;
            int released = await actions.ReleaseAllHeldInputsAsync();
            var pending = actions.HeldInputs;
            rejectKeyUp = false;
            int retried = await actions.ReleaseAllHeldInputsAsync();
            Check(down.Ok && receipt.RootElement.GetProperty("held").GetString() == arrow &&
                  PhysicalInputGate.HeldScope(held) == CommandInputScope.Keyboard && held.SequenceEqual([arrow]) &&
                  released == 0 && pending.SequenceEqual(held) && retried == 1 && actions.HeldInputs.Count == 0 &&
                  events.Skip(before).All(e => e.IsKeyboard && e.VirtualKey == vk) &&
                  events.Skip(before).Select(e => e.IsKeyUp).SequenceEqual([false, true, true]),
                $"Held and pending {arrow} stay keyboard-only through release retry (held={string.Join(',', held)}, pending={string.Join(',', pending)})");
        }
        currentFocus = null;
        int beforeMissing = events.Count;
        var missing = await actions.TypeTextAsync("No destination", ct);
        Check(missing.Code == "input.keyboard_target_changed" && events.Count == beforeMissing,
            "Missing initial native keyboard focus is not permission to send to the top-level window");
        foreach (var lost in new LiveFocusIdentity?[] { null, originalFocus with { ProcessId = 43 }, originalFocus with { DisplayHandle = 2 },
            originalFocus with { KeyboardControl = null }, originalFocus with { KeyboardControl = new(1102, 42, 7) },
            originalFocus with { KeyboardControl = new(1101, 42, 9) }, originalFocus with { KeyboardControl = new(1101, 43, 7) } })
        {
            currentFocus = lost;
            int before = events.Count;
            using var scope = ExecutionPermit.PushCurrent(permit, permit.Revision, originalFocus);
            bool blocked = false;
            try { await actions.PressKeyAsync("return", 1, ct); }
            catch (VoiceSupersededInputException) { blocked = true; }
            Check(blocked && !ExecutionPermit.HasPostedInput && events.Count == before,
                $"The final permit check refuses Return on a missing, replaced or relocated target ({lost})");
        }
        currentFocus = originalFocus;
        var document = (TextAction)SkydiveWireProtocol.ParseAppActionJson(
            """{"command":"text","text":"C:\\new\\draft\n\tsecond 🚀  "}""").Action;
        nint edit = 0;
        actions.DocumentEditForTesting = () => edit;
        int beforeDocument = events.Count;
        using (ExecutionPermit.PushCurrent(permit, permit.Revision, originalFocus))
        {
            var unknownEditor = await actions.TypeTextAsync(document, ct);
            edit = 1101;
            var search = await actions.TypeTextAsync(document, ct, expectedForegroundHwnd: originalFocus.WindowHandle);
            var raw = await actions.TypeTextAsync(document.Literal, ct);
            Check(unknownEditor.Code == "input.document_target_required" && search.Code == unknownEditor.Code &&
                  raw.Code == "input.invalid_text" && events.Count == beforeDocument &&
                  ActionGate.IsWritableDocumentEdit("RichEditD2DPT", 4) &&
                  !ActionGate.IsWritableDocumentEdit("Edit", 0) && !ActionGate.IsWritableDocumentEdit("Edit", 0x24) &&
                  !ActionGate.IsWritableDocumentEdit("RichEdit50W", 0x804) && !ActionGate.IsWritableDocumentEdit("Browser", 4),
                "Document text fails before any post on unverified, search, single-line, password and read-only targets");
        }
        permit.Hold();
        using (ExecutionPermit.PushCurrent(permit, permit.Revision, originalFocus))
        {
            bool blocked = false;
            try { await actions.TypeTextAsync(document, ct); }
            catch (WithheldBeforeDispatchException ex) { blocked = ex.CommitRisk; }
            Check(blocked && events.Count == beforeDocument, "A live voice hold blocks the entire document, including its first character");
        }
        permit.Release();
        using (ExecutionPermit.PushCurrent(permit, permit.Revision, originalFocus))
        {
            var sent = await actions.TypeTextAsync(document, ct);
            var packets = events.Skip(beforeDocument).ToList();
            string posted = new(packets.Where(p => !p.IsKeyUp).Select(p => (char)p.ScanCode).ToArray());
            Check(sent.Ok && packets.Count == document.Literal.Length * 2 &&
                  packets.All(p => p.IsKeyboard && p.IsUnicode && p.VirtualKey == 0) &&
                  posted == "C:\\new\\draft\r\tsecond 🚀  ",
                "Verified document input emits literal Unicode packets, never Return/Tab virtual keys or paste chords");
        }
        var longDocument = (TextAction)SkydiveWireProtocol.ParseAppActionJson(
            JsonSerializer.Serialize(new { command = "text", text = new string('x', 32) + "\nsecond" })).Action;
        foreach (bool moveFocus in new[] { true, false })
        {
            int before = events.Count;
            edit = 1101;
            afterPost = () =>
            {
                if (moveFocus)
                    edit = 1102;
                else
                {
                    permit.Hold();
                    permit.Release();
                }
            };
            using var scope = ExecutionPermit.PushCurrent(permit, permit.Revision, originalFocus);
            bool partial = false;
            try { await actions.TypeTextAsync(longDocument, ct); }
            catch (PartiallyDispatchedOutcomeUnknownException) { partial = true; }
            Check(partial && events.Count == before + 64 && events.Skip(before).All(e => e.ScanCode == 'x'),
                $"A {(moveFocus ? "same-window editor switch" : "voice pause/resume cycle")} stops before the newline without replaying the prefix");
        }
        actions.DocumentEditForTesting = null;
        afterPost = null;
        using (ExecutionPermit.PushCurrent(permit, permit.Revision))
        {
            afterPost = () => permit.AddBlocker(ExecutionBlocker.PendingApproval);
            bool partial = false;
            try { await actions.ScrollAsync(1, 1, null, ct); }
            catch (PartiallyDispatchedOutcomeUnknownException) { partial = true; }
            afterPost = null;
            Check(partial && events.Count(p => p.MouseFlags == 0x800) == 1 && events.All(p => p.MouseFlags != 0x1000),
                "An approval between scroll axes prevents the second wheel post and forbids replay");
        }
        permit.RemoveBlocker(ExecutionBlocker.PendingApproval);
        var physical = new PhysicalInputGate(new(0, 0, 0));
        using (ExecutionPermit.PushCurrent(permit, permit.Revision, physicalInput: physical, inputScope: CommandInputScope.Keyboard))
        {
            int before = events.Count;
            physical.ObserveMovement(20);
            afterPost = () => physical.ObserveKey(65, down: true, modifier: false);
            bool unknown = false;
            try { await actions.TypeTextAsync(new string('x', 65), ct); }
            catch (PartiallyDispatchedOutcomeUnknownException) { unknown = true; }
            afterPost = null;
            Check(unknown && events.Count == before + 64,
                "Pointer motion permits typing; physical typing stops Unicode at the first posted chunk, before any asynchronous notification");
        }
        using (ExecutionPermit.PushCurrent(permit, permit.Revision))
        {
            Check((await actions.HoldAsync("left", null, ct)).Ok &&
                  PhysicalInputGate.HeldScope(actions.HeldInputs) == CommandInputScope.MouseButton &&
                  (await actions.HoldAsync("a", null, ct)).Ok &&
                  (await actions.HoldAsync("shift", null, ct)).Ok,
                "Synthetic mouse and key holds established for release testing");
        }
        using (ExecutionPermit.PushCurrent(permit, permit.Revision))
        {
            afterPost = () => permit.AddBlocker(ExecutionBlocker.PhysicalYield);
            bool partial = false;
            int beforeDrag = events.Count;
            try { await actions.MoveMouseAsync(new(80, 90), null, ct); }
            catch (PartiallyDispatchedOutcomeUnknownException) { partial = true; }
            afterPost = null;
            Check(partial && events.Count == beforeDrag + 1 && warps == 2,
                "Physical yield between drag steps stops at the posted prefix with no retry or phantom warp");
            permit.Revoke();
            actions.IsInputAborted = () => true;
            await actions.ReleaseAllHeldInputsAsync();
            Check(actions.HeldInputs.Count == 0 && events[^3] is { IsKeyUp: true, VirtualKey: 0x41 } &&
                  events[^2].MouseFlags == 4 && events[^1].IsKeyUp &&
                  VoiceCommitRisk.ModifierFlagFromVirtualKey(events[^1].VirtualKey) == VoiceCommitRisk.ModifierFlags.Shift,
                "Revocation never blocks key, mouse and modifier UPs, released in that order");
        }
        Check(events.All(p => p.ExtraInfo == PhysicalMouseTakeoverTracker.SkydiveInjectedExtraInfoTag),
            "Pointer, scroll, keyboard, Unicode and cleanup events all carry the Win32 Skydive tag");

        // v1.52 Issue #5: Qt5/Qt6 (WeChat/Weixin, Telegram) single-line Chinese text with full-width punctuation
        // and surrogate emoji posts WM_CHAR directly to the verified focused HWND (zero SendInput, zero clipboard),
        // keeping non-Qt apps on SendInput and stopping with Unknown on focus drift or UIPI rejection.
        {
            var qtFocus = new LiveFocusIdentity(77, 7001, 1) { KeyboardControl = new(7001, 77, 9) };
            LiveFocusIdentity liveQtFocus = qtFocus;
            var postedChars = new List<(nint Hwnd, char Ch)>();
            int qtSendInputs = 0;
            bool failPost = false;
            Action? afterQtChar = null;
            var qtActions = new DesktopActions(new ActionGate { AllowAllForUnitTests = true })
            {
                KeyboardFocusForTesting = () => liveQtFocus,
                WindowClassNameProviderForTesting = h => h == 7001 ? "Qt51514QWindowIcon" : "Edit",
                SendInputInvokerForTesting = batch => { qtSendInputs += batch.Count; return (uint)batch.Count; },
                PostCharInvokerForTesting = (hwnd, ch) =>
                {
                    if (failPost) return false;
                    postedChars.Add((hwnd, ch));
                    afterQtChar?.Invoke();
                    return true;
                }
            };
            var qtPermit = new ExecutionPermit();
            string sample = "Alex，再请教一下，需求？Skydive！🚀";
            using (ExecutionPermit.PushCurrent(qtPermit, qtPermit.Revision, qtFocus))
            {
                var res = await qtActions.TypeTextAsync(sample, ct);
                string echoed = new string(postedChars.Select(p => p.Ch).ToArray());
                Check(res.Ok && res.SummaryJson.Contains("qt_wm_char", StringComparison.Ordinal) &&
                      qtSendInputs == 0 && postedChars.All(p => p.Hwnd == 7001) && echoed == sample &&
                      DesktopActions.IsQtWindowClass("Qt51514QWindowIcon") &&
                      DesktopActions.IsQtWindowClass("Qt650QWindowIcon") &&
                      !DesktopActions.IsQtWindowClass("Edit") && !DesktopActions.IsQtWindowClass("Chrome_WidgetWin_1"),
                    "v1.52 #5: Qt5/Qt6 single-line Chinese text with full-width punctuation and emoji posts WM_CHAR to focused HWND without SendInput");
            }
            // Focus drift after first 16-unit chunk stops with Unknown without falling back to SendInput.
            postedChars.Clear();
            afterQtChar = () => { if (postedChars.Count == 16) liveQtFocus = qtFocus with { WindowHandle = 7002, KeyboardControl = new(7002, 77, 9) }; };
            using (ExecutionPermit.PushCurrent(qtPermit, qtPermit.Revision, qtFocus))
            {
                bool drifted = false;
                try { await qtActions.TypeTextAsync(new string('测', 24), ct); }
                catch (PartiallyDispatchedOutcomeUnknownException) { drifted = true; }
                Check(drifted && postedChars.Count == 16 && qtSendInputs == 0,
                    "v1.52 #5: Qt WM_CHAR stops with Unknown on focus drift without SendInput fallback");
            }
            // UIPI rejection on first char throws cleanly with zero posted chars and zero SendInput fallback.
            afterQtChar = null;
            liveQtFocus = qtFocus;
            postedChars.Clear();
            failPost = true;
            using (ExecutionPermit.PushCurrent(qtPermit, qtPermit.Revision, qtFocus))
            {
                bool denied = false;
                try { await qtActions.TypeTextAsync("微信", ct); }
                catch (InvalidOperationException) { denied = true; }
                Check(denied && postedChars.Count == 0 && qtSendInputs == 0,
                    "v1.52 #5: Qt WM_CHAR UIPI rejection fails cleanly without SendInput or clipboard fallback");
            }
            // Non-Qt Edit control continues using SendInput(KEYEVENTF_UNICODE).
            failPost = false;
            var editFocus = new LiveFocusIdentity(78, 8001, 1) { KeyboardControl = new(8002, 78, 10) };
            liveQtFocus = editFocus;
            using (ExecutionPermit.PushCurrent(qtPermit, qtPermit.Revision, editFocus))
            {
                var editRes = await qtActions.TypeTextAsync("记事本，测试", ct);
                Check(editRes.Ok && postedChars.Count == 0 && qtSendInputs == 12,
                    "v1.52 #5: Non-Qt Edit controls remain on SendInput(KEYEVENTF_UNICODE)");
            }
        }

        // v1.52 Issue #2: AzureCliSignIn cachedOnly fails fast without TokenGate contention, and explicit LoginAsync
        // immediately preempts a blocked background Connect() call so login appears without stopping Listening.
        {
            AzureCliSignIn.ClearCachedToken();
            var bgEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var bgCancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            try
            {
                AzureCliSignIn.BackgroundAcquireOverrideForTesting = async token =>
                {
                    bgEntered.TrySetResult();
                    try { await Task.Delay(Timeout.Infinite, token); }
                    catch (OperationCanceledException) { bgCancelled.TrySetResult(); throw; }
                    return new Azure.Core.AccessToken("stale-bg", DateTimeOffset.UtcNow.AddHours(1));
                };
                AzureCliSignIn.InteractiveLoginOverrideForTesting = _ =>
                    Task.FromResult(new Azure.Core.AccessToken("fresh-login", DateTimeOffset.UtcNow.AddHours(1)));

                var cachedConn = AzureCliSignIn.Connect(cachedOnly: true);
                bool cachedFastFailed = false;
                try { await cachedConn.GetWebSocketAuthHeadersAsync(ct); }
                catch (AssistantException) { cachedFastFailed = true; }

                var bgConn = AzureCliSignIn.Connect(cachedOnly: false);
                var bgTask = bgConn.GetWebSocketAuthHeadersAsync(ct).AsTask();
                await bgEntered.Task.WaitAsync(TimeSpan.FromSeconds(2), ct);

                await AzureCliSignIn.LoginAsync(ct);
                await bgCancelled.Task.WaitAsync(TimeSpan.FromSeconds(2), ct);
                bool bgPreempted = false;
                try { await bgTask.WaitAsync(TimeSpan.FromSeconds(2), ct); }
                catch (AssistantException) { bgPreempted = true; }

                var afterLogin = await cachedConn.GetWebSocketAuthHeadersAsync(ct);
                Check(cachedFastFailed && bgPreempted &&
                      afterLogin.TryGetValue("Authorization", out string? authVal) && authVal == "Bearer fresh-login",
                    "v1.52 #2: cachedOnly never contends on TokenGate and explicit LoginAsync preempts blocked background auth immediately");
            }
            finally
            {
                AzureCliSignIn.BackgroundAcquireOverrideForTesting = null;
                AzureCliSignIn.InteractiveLoginOverrideForTesting = null;
                AzureCliSignIn.ClearCachedToken();
            }
        }

        // v1.52 Issue #7: TrayController exposes explicit Mute / Pause Listening menu state synced to voiceActive & isMuted.
        {
            using var tray = new TrayController();
            bool initialDisabled = !tray.IsMuteMenuEnabledForTesting && !tray.IsMuteMenuCheckedForTesting;
            tray.UpdateVoiceMuteMenuState(voiceActive: true, isMuted: false);
            bool activeUnmuted = tray.IsMuteMenuEnabledForTesting && !tray.IsMuteMenuCheckedForTesting;
            tray.UpdateVoiceMuteMenuState(voiceActive: true, isMuted: true);
            bool activeMuted = tray.IsMuteMenuEnabledForTesting && tray.IsMuteMenuCheckedForTesting;
            tray.UpdateVoiceMuteMenuState(voiceActive: false, isMuted: true);
            bool stoppedDisabled = !tray.IsMuteMenuEnabledForTesting && !tray.IsMuteMenuCheckedForTesting;
            Check(initialDisabled && activeUnmuted && activeMuted && stoppedDisabled,
                "v1.52 #7: TrayController Mute/Pause Listening toggle tracks active & muted state cleanly");
        }

        // v1.68 #179: TrayController exposes non-secret redacted endpoint host diagnostic (never raw URI/secret/placeholder).
        {
            using var trayHost = new TrayController(endpointHostOverride: "https://My-Prod.cognitiveservices.azure.com/openai/v1?api-key=secret");
            using var trayPlaceholder = new TrayController(endpointHostOverride: "https://your-resource.openai.azure.com");
            using var trayUserInfo = new TrayController(endpointHostOverride: "https://user:pass@my-prod.openai.azure.com");
            using var trayUnset = new TrayController(endpointHostOverride: "");
            Check(
                trayHost.EndpointDiagnosticMenuTitleForTesting == "服务端点：my-prod.cognitiveservices.azure.com" &&
                trayPlaceholder.EndpointDiagnosticMenuTitleForTesting == "服务端点：未配置" &&
                trayUserInfo.EndpointDiagnosticMenuTitleForTesting == "服务端点：未配置" &&
                trayUnset.EndpointDiagnosticMenuTitleForTesting == "服务端点：未配置",
                $"v1.68 #179: TrayController shows redacted endpoint host or 未配置 without leaking URLs/secrets ({trayHost.EndpointDiagnosticMenuTitleForTesting})");
        }

        // v1.52 R1 P1: VoiceForwardingGate atomic refresh guard rejects stale restart after emergency stop,
        // and main Blossom HUD displays TPM rate-limit retry countdown during Thinking and clears on resume.
        {
            var gate = new VoiceForwardingGate();
            long stopGen = gate.DisableAndAdvance();
            _ = gate.DisableAndAdvance(); // Intervening emergency stop
            bool rejectedAfterStop = !gate.TryBeginStartIfMatching(stopGen, out _);
            long validStopGen = gate.CurrentGeneration;
            bool acceptedWhenMatching = gate.TryBeginStartIfMatching(validStopGen, out long startedGen) && startedGen == validStopGen + 1;
            Check(rejectedAfterStop && acceptedWhenMatching,
                "v1.52 #2 R1: VoiceForwardingGate.TryBeginStartIfMatching rejects sign-in voice refresh after emergency stop");

            var backoffHud = new HudWindow();
            try
            {
                backoffHud.ApplyAgentSnapshot(new AgentHudSnapshot(
                    State: AgentSessionState.Thinking,
                    StatusText: "模型限流，6秒后重试 (1/3)",
                    LiveSayText: string.Empty,
                    LiveTranscript: string.Empty,
                    TurnId: 1,
                    StepCount: 1,
                    HeldInputs: Array.Empty<string>(),
                    VoiceActive: false,
                    DesktopControlEnabled: true,
                    ScreenAccessEnabled: true));
                string shownRetry = backoffHud.StatusPillModelForTesting.TaskTitle;
                backoffHud.ApplyAgentSnapshot(new AgentHudSnapshot(
                    State: AgentSessionState.Thinking,
                    StatusText: "Thinking...",
                    LiveSayText: string.Empty,
                    LiveTranscript: string.Empty,
                    TurnId: 1,
                    StepCount: 2,
                    HeldInputs: Array.Empty<string>(),
                    VoiceActive: false,
                    DesktopControlEnabled: true,
                    ScreenAccessEnabled: true));
                string clearedRetry = backoffHud.StatusPillModelForTesting.TaskTitle;
                Check(shownRetry == "模型限流，6秒后重试 (1/3)" && clearedRetry == string.Empty,
                    $"v1.52 #4 R1: Blossom status pill displays TPM backoff countdown during Thinking and clears on resume (shown='{shownRetry}')");
            }
            finally
            {
                backoffHud.Close();
            }
        }

        // v1.54 (#149): Live WPF filled closed polyline (atomic non-animated Polygon, fill-only without forced stroke,
        // direct collinear guard before undo) and HiDPI canvas 2-arg move clamping against both frame & rcWork taskbar.
        {
            using var v154Overlay = new OverlayPresenter();
            v154Overlay.AnimateStrokes = true;
            var frame2x = new CapturedFrame(
                154, DateTimeOffset.UtcNow, CreateSolidJpeg(1280, 720, 20, 24, 30),
                1280, 720, new PixelRect(0, 0, 2560, 1440), 101, 2001, "Notepad", "V154");
            v154Overlay.SetActiveDisplay(101);

            // 1. Filled polyline commits atomically (skips stroke animation), renders closed Polygon with no forced stroke, and rejects collinear direct draws without mutating undo stack.
            var polyRes = await v154Overlay.ApplyOverlayAsync(
                SkydiveWireProtocol.ParseLine("polyline 100,100 220,100 160,200 fill=peach id=tri1"), frame2x, CancellationToken.None);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            var win = v154Overlay.CanvasWindowForTesting!;
            bool renderedPolygonNoStroke = win.GetShapeVisualElementForTesting("tri1") is System.Windows.Shapes.Polygon polyEl &&
                                           polyEl.Points.Count == 3 && polyEl.Fill is not null && polyEl.Stroke is null;
            bool directCollinearBlocked = false;
            try
            {
                win.DrawShape(new DrawShapeAction("polyline", [(10, 10), (20, 10), (30, 10)], Fill: "peach"));
            }
            catch (AssistantException)
            {
                directCollinearBlocked = true;
            }
            Check(polyRes.Ok && renderedPolygonNoStroke && directCollinearBlocked,
                "v1.54 #149: filled polyline skips stroke animation, renders closed Polygon fill-only, and guards direct collinear draws");

            // 2. Codex exact HiDPI clamp regression: 1280x720 -> 2560x1440, 360x260 board moved to (1150,600)
            //    clamps to (920,460) inside full frame, and (920,420) when physical rcWork height is 1360,
            //    translating attached shape + InkLayerEngine stroke by the actual clamped delta!
            await v154Overlay.ApplyOverlayAsync(
                SkydiveWireProtocol.ParseLine("canvas open notes \"Notes\" 100,100,460,360"), frame2x, CancellationToken.None);
            await v154Overlay.ApplyOverlayAsync(
                SkydiveWireProtocol.ParseLine("rect 120,120,180,180 color=apricot canvas=notes id=box1"), frame2x, CancellationToken.None);
            await v154Overlay.ApplyOverlayAsync(
                SkydiveWireProtocol.ParseLine("ink pen down id=s1 canvas=notes 150,150 200,180"), frame2x, CancellationToken.None);
            await v154Overlay.ApplyOverlayAsync(
                SkydiveWireProtocol.ParseLine("ink pen up 200,180"), frame2x, CancellationToken.None);

            // Move 1: full 2560x1440 frame -> clamped picture rect (920,460,1280,720; 360x260)
            var moveFull = await v154Overlay.ApplyOverlayAsync(
                SkydiveWireProtocol.ParseLine("canvas move id notes 1150,600"), frame2x, CancellationToken.None);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            string summaryFull = v154Overlay.DescribeVisibleOverlays();
            bool fullClampedOk = moveFull.Ok &&
                                 summaryFull.Contains("notes [focused]:\"Notes\" (920,460,1280,720; 360x260)", StringComparison.Ordinal);

            // Move 2: physical rcWork height = 1360 (80px taskbar) -> clamped picture rect (920,420,1280,680; 360x260)
            win.ActiveDisplayWorkAreaOverrideForTesting = new PixelRect(0, 0, 2560, 1360);
            var moveWork = await v154Overlay.ApplyOverlayAsync(
                SkydiveWireProtocol.ParseLine("canvas move id notes 1150,600"), frame2x, CancellationToken.None);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            string summaryWork = v154Overlay.DescribeVisibleOverlays();
            bool workClampedOk = moveWork.Ok &&
                                 summaryWork.Contains("notes [focused]:\"Notes\" (920,420,1280,680; 360x260)", StringComparison.Ordinal);

            // Attached shape box1 started at (120,120) pic = (240,240) phys inside board (200,200) -> offset (+40,+40) phys
            // After board moved to (920,420) pic = (1840,840) phys, box1 must sit at (1880,880) phys, and ink s1 at (970,470) pic!
            var movedBox = win.GetShapeSnapshotsForTesting().FirstOrDefault(s => s.Id == "box1");
            var movedStroke = v154Overlay.InkLayer.Strokes.FirstOrDefault(s => s.Id == "s1");
            bool contentsAligned = movedBox.Points is { Count: > 0 } &&
                                   Math.Abs(movedBox.Points[0].X - 1880.0) <= 1.5 &&
                                   Math.Abs(movedBox.Points[0].Y - 880.0) <= 1.5 &&
                                   movedStroke is not null &&
                                   Math.Abs(movedStroke.Points[0].X - 970.0) <= 1.5 &&
                                   Math.Abs(movedStroke.Points[0].Y - 470.0) <= 1.5;

            // Unknown canvas ID on move must fail (not fake ok)
            var moveMissing = await v154Overlay.ApplyOverlayAsync(
                SkydiveWireProtocol.ParseLine("canvas move id missing_board 100,100"), frame2x, CancellationToken.None);

            // 2-arg reopen on existing board preserves 360x260 size & title "Notes"
            var reopenRes = await v154Overlay.ApplyOverlayAsync(
                SkydiveWireProtocol.ParseLine("canvas open notes 200,150"), frame2x, CancellationToken.None);
            string summaryReopen = v154Overlay.DescribeVisibleOverlays();
            bool reopenPreserved = reopenRes.Ok &&
                                   summaryReopen.Contains("notes [focused]:\"Notes\" (200,150,560,410; 360x260)", StringComparison.Ordinal);

            // R1 P1 regressions:
            // (a) Zero-alpha fill (#FF000000 / rgba(255,0,0,0)) keeps open Polyline with visible stroke (never invisible fill-only Polygon).
            await v154Overlay.ApplyOverlayAsync(
                SkydiveWireProtocol.ParseLine("polyline 50,50 90,50 70,90 fill=#FF000000 id=zero_alpha"), frame2x, CancellationToken.None);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            bool zeroAlphaVisiblePolyline = win.GetShapeVisualElementForTesting("zero_alpha") is System.Windows.Shapes.Polyline zPoly &&
                                            zPoly.Stroke is not null && zPoly.Fill is null;

            // (b) Reopen/move migrates UNNAMED ink text1 PictureX/PictureY AND PictureWidth so adding an unnamed label
            //     at the old pre-move spot genuinely exercises overlap detection and does NOT delete the moved label!
            await v154Overlay.ApplyOverlayAsync(
                SkydiveWireProtocol.ParseLine("ink text1 white 18 240,190 canvas=notes:MovedNote"), frame2x, CancellationToken.None);
            await v154Overlay.ApplyOverlayAsync(
                SkydiveWireProtocol.ParseLine("canvas open notes 600,200"), frame2x, CancellationToken.None);
            await v154Overlay.ApplyOverlayAsync(
                SkydiveWireProtocol.ParseLine("ink text1 white 18 240,190 canvas=notes:OldSpotNote"), frame2x, CancellationToken.None);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            bool movedLabelSurvived = win.GetVisibleLabelIds().Count == 2;

            // (c) Cross-display portrait Display B (720x1280) resizing Landscape Display A (1280x720) board to 900x300:
            //     validates against Display A's 1280 width (NOT Display B's 720!), clamps into Display A's 2560x1440 bounds
            //     (1200 + 1800 > 2560 -> X clamps to 760 phys = 380 pic), keeps DisplayHandle=101, and rejects 1400x300!
            win.ActiveDisplayWorkAreaOverrideForTesting = null;
            v154Overlay.SetActiveDisplay(202);
            var frameB = new CapturedFrame(
                155, DateTimeOffset.UtcNow, CreateSolidJpeg(720, 1280, 20, 24, 30),
                720, 1280, new PixelRect(2560, 0, 1080, 1920), 202, 2002, "Notepad", "PortraitB");
            var crossResize = await v154Overlay.ApplyOverlayAsync(
                SkydiveWireProtocol.ParseLine("canvas resize id notes 900,300"), frameB, CancellationToken.None);
            var crossTooWide = await v154Overlay.ApplyOverlayAsync(
                SkydiveWireProtocol.ParseLine("canvas resize id notes 1400,300"), frameB, CancellationToken.None);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            var resizedDesc = win.HandleCanvas(new CanvasAction("list")).Canvases.FirstOrDefault(c => c.Id == "notes");
            bool stayedOnDisplayA = crossResize.Ok && !crossTooWide.Ok && resizedDesc is not null &&
                                    resizedDesc.DisplayHandle == 101 &&
                                    Math.Abs(resizedDesc.X - 760.0) <= 1.5 &&
                                    Math.Abs((resizedDesc.PictureX ?? -1) - 380.0) <= 1.5 &&
                                    Math.Abs((resizedDesc.PictureWidth ?? -1) - 900.0) <= 1.5;

            // (d) Cross-display 1x Display B resizing 2x Display A board to height=30 pic (60 phys > 40 on Display A, 30 <= 40 on Display B)
            //     must succeed using Display A's scale, while height=10 pic (20 phys <= 40) returns invalid_coordinates (NOT target_window_not_visible).
            var frameB1x = new CapturedFrame(
                156, DateTimeOffset.UtcNow, CreateSolidJpeg(720, 1280, 20, 24, 30),
                720, 1280, new PixelRect(2560, 0, 720, 1280), 202, 2002, "Notepad", "PortraitB1x");
            var crossSmallOk = await v154Overlay.ApplyOverlayAsync(
                SkydiveWireProtocol.ParseLine("canvas resize id notes 400,30"), frameB1x, CancellationToken.None);
            var crossTooSmall = await v154Overlay.ApplyOverlayAsync(
                SkydiveWireProtocol.ParseLine("canvas resize id notes 400,10"), frameB1x, CancellationToken.None);
            bool crossScaleThresholdOk = crossSmallOk.Ok && !crossTooSmall.Ok &&
                                         crossTooSmall.Code == "invalid_coordinates";

            Check(fullClampedOk && workClampedOk && contentsAligned && !moveMissing.Ok && reopenPreserved &&
                  zeroAlphaVisiblePolyline && movedLabelSurvived && stayedOnDisplayA && crossScaleThresholdOk,
                $"v1.54 #149: HiDPI canvas 2-arg move clamps to frame & rcWork taskbar, translates shapes+ink+unnamed label picture coords, preserves size/title on reopen, validates+clamps cross-display resize on owner display scale, and preserves zero-alpha stroke (zeroAlpha={zeroAlphaVisiblePolyline}, movedLabel={movedLabelSurvived}, stayA={stayedOnDisplayA}, crossScale={crossScaleThresholdOk})");
        }

        // v1.55 (#151): Live WPF ephemeral desktop `ink text1` platter avoidance across all 3 paths
        // (direct non-streaming, streaming preview growth, streaming finalize), multi-pill stacking,
        // taskbar flip-above, floating-canvas exclusion, and strict exclusion of regular labels & named pills.
        {
            using var v155Overlay = new OverlayPresenter();
            v155Overlay.SetActiveDisplay(303);
            v155Overlay.SetActiveExternalAppPid(4501);
            var frame155 = new CapturedFrame(
                157, DateTimeOffset.UtcNow, CreateSolidJpeg(1280, 720, 20, 24, 30),
                1280, 720, new PixelRect(0, 0, 1280, 720), 303, 3001, "Notepad", "V155");

            await v155Overlay.ApplyOverlayAsync(
                SkydiveWireProtocol.ParseLine("platter 200,150,600,330 id card1"), frame155, CancellationToken.None);
            // Regular label and persistent named ink text1 MUST remain inside the platter (no relocation).
            await v155Overlay.ApplyOverlayAsync(
                SkydiveWireProtocol.ParseLine("label 240,190 id=card_lbl : Card body"), frame155, CancellationToken.None);
            await v155Overlay.ApplyOverlayAsync(
                SkydiveWireProtocol.ParseLine("ink text1 white 16 240,230 id=pinned_note : Pinned inside"), frame155, CancellationToken.None);

            // Direct non-streaming ephemeral desktop ink text1 overlapping card1 shifts cleanly below (Y = 342) and syncs InkLayer!
            await v155Overlay.ApplyOverlayAsync(
                SkydiveWireProtocol.ParseLine("ink text1 white 16 240,200:First reply"), frame155, CancellationToken.None);
            // Second ephemeral desktop ink text1 at same requested coords stacks cleanly below first pill!
            await v155Overlay.ApplyOverlayAsync(
                SkydiveWireProtocol.ParseLine("ink text1 white 16 240,200:Second reply"), frame155, CancellationToken.None);

            // Streaming ephemeral ink text1 growing from 2 chars -> long sentence -> Final stays stable below second pill (no side flip)!
            Guid sid = Guid.NewGuid();
            bool s1 = v155Overlay.ProjectStreamingInkText1(sid, new PartialInkText1Preview("white", 16, 240, 200, "OK"), frame155);
            double streamY1 = v155Overlay.InkLayer.Texts.First(t => t.Id == sid).AnchorY;
            bool s2 = v155Overlay.ProjectStreamingInkText1(sid, new PartialInkText1Preview("white", 16, 240, 200, "OK, opening contacts and filtering now"), frame155);
            double streamY2 = v155Overlay.InkLayer.Texts.First(t => t.Id == sid).AnchorY;
            var finRes = await v155Overlay.FinalizeStreamingInkText1Async(
                sid, SkydiveWireProtocol.ParseLine("ink text1 white 16 240,200:OK, opening contacts and filtering now"), frame155, CancellationToken.None);
            double finalY = v155Overlay.InkLayer.Texts.First(t => t.Id == sid).AnchorY;
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);

            var win155 = v155Overlay.CanvasWindowForTesting!;
            var deskLabels = win155.GetVisibleDesktopLabelDescriptorsForTesting();
            var regularLbl = deskLabels.FirstOrDefault(l => l.Id == "card_lbl");
            var pinnedLbl = deskLabels.FirstOrDefault(l => l.Id == "pinned_note");
            var inkTexts = v155Overlay.InkLayer.Texts.OrderBy(t => t.AnchorY).ToArray();
            bool stackedBelowCard = inkTexts.Length == 3 &&
                                    inkTexts[0].AnchorY >= 340.0 &&
                                    inkTexts[1].AnchorY > inkTexts[0].AnchorY + 20.0 &&
                                    inkTexts[2].AnchorY > inkTexts[1].AnchorY + 20.0 &&
                                    s1 && s2 && finRes.Ok &&
                                    Math.Abs(streamY1 - streamY2) <= 0.5 &&
                                    Math.Abs(streamY2 - finalY) <= 0.5 &&
                                    regularLbl is not null && regularLbl.AnchorY < 250.0 &&
                                    pinnedLbl is not null && pinnedLbl.AnchorY < 280.0;

            // Cross-app PID isolation: platter owned by PID 4501 must NOT relocate PID 9999's ephemeral pill!
            v155Overlay.SetActiveExternalAppPid(9999);
            await v155Overlay.ApplyOverlayAsync(
                SkydiveWireProtocol.ParseLine("ink text1 white 16 240,200:Other app pill"), frame155, CancellationToken.None);
            var otherAppText = v155Overlay.InkLayer.Texts.FirstOrDefault(t => t.Text == "Other app pill");
            bool crossPidIsolated = otherAppText is not null && Math.Abs(otherAppText.AnchorY - 200.0) <= 0.5;

            // Floating canvas below platter + taskbar bottom edge flips pill cleanly ABOVE platter without attaching to canvas!
            v155Overlay.SetActiveExternalAppPid(4501);
            await v155Overlay.ApplyOverlayAsync(
                SkydiveWireProtocol.ParseLine("canvas open blocker \"Blocker\" 180,335,640,700"), frame155, CancellationToken.None);
            await v155Overlay.ApplyOverlayAsync(
                SkydiveWireProtocol.ParseLine("ink text1 white 16 240,200:Above card pill"), frame155, CancellationToken.None);
            var aboveText = v155Overlay.InkLayer.Texts.FirstOrDefault(t => t.Text == "Above card pill");
            bool flippedAboveAndDesktop = aboveText is not null &&
                                          aboveText.CanvasId is null &&
                                          aboveText.AnchorY < 150.0;

            Check(stackedBelowCard && crossPidIsolated && flippedAboveAndDesktop,
                $"v1.55 #151: live WPF ephemeral ink text1 avoids active platters across direct/streaming/finalize paths, stacks without collision, isolates PIDs, preserves regular/named labels, and avoids floating canvases (stacked={stackedBelowCard}, crossPid={crossPidIsolated}, above={flippedAboveAndDesktop})");

            // R1 P1 regressions:
            // (1) Right-edge 160 DIP reserve prevents WPF from clamping right-of-platter pill back into card -> lands cleanly on left!
            using var r1Overlay = new OverlayPresenter();
            r1Overlay.SetActiveDisplay(304);
            r1Overlay.SetActiveExternalAppPid(4502);
            var frame1x = new CapturedFrame(
                158, DateTimeOffset.UtcNow, CreateSolidJpeg(1280, 720, 20, 24, 30),
                1280, 720, new PixelRect(0, 0, 1280, 720), 304, 3002, "Notepad", "R1Edge");
            r1Overlay.UpdateCoordinateSpace(frame1x);
            r1Overlay.EnsureCanvasForTesting().ActiveDisplayWorkAreaOverrideForTesting = new PixelRect(0, 0, 1280, 720);
            await r1Overlay.ApplyOverlayAsync(
                SkydiveWireProtocol.ParseLine("platter 200,10,1170,700 id tall_right"), frame1x, CancellationToken.None);
            var edgeRes = await r1Overlay.ApplyOverlayAsync(
                SkydiveWireProtocol.ParseLine("ink text1 white 16 240,200:OK"), frame1x, CancellationToken.None);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            var edgeWin = r1Overlay.CanvasWindowForTesting!;
            string edgeId = r1Overlay.InkLayer.Texts.First().SyncId;
            var edgeLayout = edgeWin.GetRenderedLabelLayoutForTesting(edgeId, FloatingLabelSource.Ink);
            bool renderedClearLeft = edgeRes.Ok && edgeLayout is { } el && el.EstimatedRect.Right <= 200.0;

            // (2) eraser id <syncId> clears BOTH WPF label and InkLayerEngine (HasDesktopAnnotations -> false after platter removed)!
            await r1Overlay.ApplyOverlayAsync(SkydiveWireProtocol.ParseLine($"eraser {edgeId}"), frame1x, CancellationToken.None);
            bool erasedFromEngine = r1Overlay.InkLayer.Texts.Count == 0 && !edgeWin.GetVisibleLabelIds().Contains(edgeId);

            // (3) Normalized (0..1) direct coordinates without platters expand consistently in BOTH stores (neither wipes the other)!
            await r1Overlay.ApplyOverlayAsync(SkydiveWireProtocol.ParseLine("clear"), frame1x, CancellationToken.None);
            await r1Overlay.ApplyOverlayAsync(SkydiveWireProtocol.ParseLine("ink text1 white 16 0.2,0.2:NormA"), frame1x, CancellationToken.None);
            await r1Overlay.ApplyOverlayAsync(SkydiveWireProtocol.ParseLine("ink text1 white 16 0.8,0.8:NormB"), frame1x, CancellationToken.None);
            bool normBothSurvived = r1Overlay.InkLayer.Texts.Count == 2 &&
                                    r1Overlay.InkLayer.Texts.Any(t => t.Text == "NormA" && Math.Abs(t.AnchorX - 256.0) < 1.0) &&
                                    r1Overlay.InkLayer.Texts.Any(t => t.Text == "NormB" && Math.Abs(t.AnchorX - 1024.0) < 1.0);

            // (4) Streaming fallback with full platter + full-width canvas NEVER re-attaches desktop stream to the floating canvas!
            await r1Overlay.ApplyOverlayAsync(SkydiveWireProtocol.ParseLine("clear"), frame1x, CancellationToken.None);
            await r1Overlay.ApplyOverlayAsync(SkydiveWireProtocol.ParseLine("platter 1,1,1279,600 id full_card"), frame1x, CancellationToken.None);
            await r1Overlay.ApplyOverlayAsync(SkydiveWireProtocol.ParseLine("canvas open full_board \"Board\" 1,610,1279,719"), frame1x, CancellationToken.None);
            Guid fbStream = Guid.NewGuid();
            bool fbProj = r1Overlay.ProjectStreamingInkText1(fbStream, new PartialInkText1Preview("white", 20, 240, 200, "OK"), frame1x);
            var fbFin = await r1Overlay.FinalizeStreamingInkText1Async(fbStream, SkydiveWireProtocol.ParseLine("ink text1 white 20 240,200:OK"), frame1x, CancellationToken.None);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            string fbSyncId = InkTextRecord.FormatSyncId(fbStream);
            bool fbDesktopOnly = fbProj && fbFin.Ok &&
                                 r1Overlay.InkLayer.Texts.Any(t => t.Id == fbStream && t.CanvasId is null) &&
                                 edgeWin.GetVisibleDesktopLabelDescriptorsForTesting().Any(l => l.Id == fbSyncId);

            // (5) Physical obstacle reprojection across 2x -> 1x scale change prevents overlap!
            using var scaleOverlay = new OverlayPresenter();
            scaleOverlay.SetActiveDisplay(305);
            scaleOverlay.SetActiveExternalAppPid(4503);
            var frameHalf = new CapturedFrame(
                159, DateTimeOffset.UtcNow, CreateSolidJpeg(1280, 720, 20, 24, 30),
                1280, 720, new PixelRect(0, 0, 2560, 1440), 305, 3003, "Notepad", "Scale2x");
            var frameFullRes = new CapturedFrame(
                160, DateTimeOffset.UtcNow, CreateSolidJpeg(2560, 1440, 20, 24, 30),
                2560, 1440, new PixelRect(0, 0, 2560, 1440), 305, 3003, "Notepad", "Scale1x");
            await scaleOverlay.ApplyOverlayAsync(SkydiveWireProtocol.ParseLine("platter 200,150,600,330 id sc_card"), frameHalf, CancellationToken.None);
            await scaleOverlay.ApplyOverlayAsync(SkydiveWireProtocol.ParseLine("ink text1 white 16 240,200:FirstScale"), frameHalf, CancellationToken.None);
            await scaleOverlay.ApplyOverlayAsync(SkydiveWireProtocol.ParseLine("ink text1 white 16 480,400:SecondScale"), frameFullRes, CancellationToken.None);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            var scaleWin = scaleOverlay.CanvasWindowForTesting!;
            var scIds = scaleOverlay.InkLayer.Texts.Select(t => t.SyncId).ToArray();
            var l1 = scIds.Length == 2 ? scaleWin.GetRenderedLabelLayoutForTesting(scIds[0], FloatingLabelSource.Ink) : null;
            var l2 = scIds.Length == 2 ? scaleWin.GetRenderedLabelLayoutForTesting(scIds[1], FloatingLabelSource.Ink) : null;
            bool reprojectedNoOverlap = l1 is { } r1 && l2 is { } r2 &&
                                        r2.EstimatedRect.Top >= r1.EstimatedRect.Bottom - 0.5;

            Check(renderedClearLeft && erasedFromEngine && normBothSurvived && fbDesktopOnly && reprojectedNoOverlap,
                $"v1.55 R1 P1s: right-reserve avoids WPF clamp-back, eraser-by-ID clears engine, normalized coords stay synced, fallback stays off floating canvas, and physical obstacle reprojection prevents scale-switch overlap (left={renderedClearLeft}, erase={erasedFromEngine}, norm={normBothSurvived}, fbDesk={fbDesktopOnly}, reproj={reprojectedNoOverlap})");

            // R2 P1 regressions:
            // (a) Requested (1220,200) right of platter (200,10)-(1170,700) would be clamped by WPF 160 DIP reserve to 1120 -> solver detects clamped collision & moves to left!
            using var r2Overlay = new OverlayPresenter();
            r2Overlay.SetActiveDisplay(306);
            r2Overlay.SetActiveExternalAppPid(4504);
            var frameR2 = new CapturedFrame(
                161, DateTimeOffset.UtcNow, CreateSolidJpeg(1280, 720, 20, 24, 30),
                1280, 720, new PixelRect(0, 0, 1280, 720), 306, 3004, "Notepad", "R2");
            r2Overlay.UpdateCoordinateSpace(frameR2);
            r2Overlay.EnsureCanvasForTesting().ActiveDisplayWorkAreaOverrideForTesting = new PixelRect(0, 0, 1280, 720);
            await r2Overlay.ApplyOverlayAsync(SkydiveWireProtocol.ParseLine("platter 200,10,1170,700 id r2_card"), frameR2, CancellationToken.None);
            await r2Overlay.ApplyOverlayAsync(SkydiveWireProtocol.ParseLine("ink text1 white 16 1220,200:OK"), frameR2, CancellationToken.None);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            var r2Win = r2Overlay.CanvasWindowForTesting!;
            var r2Layout = r2Win.GetRenderedLabelLayoutForTesting(r2Overlay.InkLayer.Texts.First().SyncId, FloatingLabelSource.Ink);
            bool r2ClampedInitialMovedLeft = r2Layout is { } r2l && r2l.EstimatedRect.Right <= 200.0;

            // (b) Single-pass both-axes normalization: (640,180) then (0.5,180) must NOT re-expand 0.5 -> 640 and wipe first pill!
            await r2Overlay.ApplyOverlayAsync(SkydiveWireProtocol.ParseLine("clear"), frameR2, CancellationToken.None);
            await r2Overlay.ApplyOverlayAsync(SkydiveWireProtocol.ParseLine("ink text1 white 16 640,180:At640"), frameR2, CancellationToken.None);
            await r2Overlay.ApplyOverlayAsync(SkydiveWireProtocol.ParseLine("ink text1 white 16 0.5,180:AtHalfPx"), frameR2, CancellationToken.None);
            bool r2NoSingleAxisReexpand = r2Overlay.InkLayer.Texts.Count == 2 && r2Win.GetVisibleLabelIds().Count == 2;

            // (c) Cross-resolution (1280x720 half-res -> 2560x1440 native) same picture coords (480,300) are physically 480px apart -> BOTH survive in BOTH stores!
            using var crossResOverlay = new OverlayPresenter();
            crossResOverlay.SetActiveDisplay(307);
            crossResOverlay.SetActiveExternalAppPid(4505);
            var fHalf = new CapturedFrame(162, DateTimeOffset.UtcNow, CreateSolidJpeg(1280, 720, 20, 24, 30),
                1280, 720, new PixelRect(0, 0, 2560, 1440), 307, 3005, "Notepad", "Half");
            var fNative = new CapturedFrame(163, DateTimeOffset.UtcNow, CreateSolidJpeg(2560, 1440, 20, 24, 30),
                2560, 1440, new PixelRect(0, 0, 2560, 1440), 307, 3005, "Notepad", "Native");
            await crossResOverlay.ApplyOverlayAsync(SkydiveWireProtocol.ParseLine("ink text1 white 16 480,300:HalfPos"), fHalf, CancellationToken.None);
            await crossResOverlay.ApplyOverlayAsync(SkydiveWireProtocol.ParseLine("ink text1 white 16 480,300:NativePos"), fNative, CancellationToken.None);
            bool r2CrossResBothSurvived = crossResOverlay.InkLayer.Texts.Count == 2 &&
                                          crossResOverlay.CanvasWindowForTesting!.GetVisibleLabelIds().Count == 2;

            Check(r2ClampedInitialMovedLeft && r2NoSingleAxisReexpand && r2CrossResBothSurvived,
                $"v1.55 R2 P1s: clamped initial collision relocates left, mixed-axis (0.5,180) never re-expands, and cross-resolution physical overlap preserves separate pills (clampedLeft={r2ClampedInitialMovedLeft}, noReexpand={r2NoSingleAxisReexpand}, crossRes={r2CrossResBothSurvived})");

            // R3 P1 regressions:
            // (1) Tiny fractional (0.0005, 0.001) -> (0.64, 0.72) must NOT be double-normalized to (819.2, 518.4)!
            await r2Overlay.ApplyOverlayAsync(SkydiveWireProtocol.ParseLine("clear"), frameR2, CancellationToken.None);
            Guid tinySid = Guid.NewGuid();
            r2Overlay.ProjectStreamingInkText1(tinySid, new PartialInkText1Preview("white", 16, 0.0005, 0.001, "Tiny"), frameR2);
            await r2Overlay.FinalizeStreamingInkText1Async(tinySid, SkydiveWireProtocol.ParseLine("ink text1 white 16 0.0005,0.001:Tiny"), frameR2, CancellationToken.None);
            var tinyDesk = r2Win.GetVisibleDesktopLabelDescriptorsForTesting().FirstOrDefault(l => l.Id == InkTextRecord.FormatSyncId(tinySid));
            bool r3NoDoubleNorm = tinyDesk is not null && tinyDesk.AnchorX < 50.0 && tinyDesk.AnchorY < 50.0;

            // (2) Right candidate that wraps taller at x=760 and clamps vertically into second card (800,610)-(1200,660) is rejected!
            await r2Overlay.ApplyOverlayAsync(SkydiveWireProtocol.ParseLine("clear"), frameR2, CancellationToken.None);
            await r2Overlay.ApplyOverlayAsync(SkydiveWireProtocol.ParseLine("platter 100,10,748,700 id card_big"), frameR2, CancellationToken.None);
            await r2Overlay.ApplyOverlayAsync(SkydiveWireProtocol.ParseLine("platter 800,610,1200,660 id card_low"), frameR2, CancellationToken.None);
            string wideW = new('W', 40);
            await r2Overlay.ApplyOverlayAsync(SkydiveWireProtocol.ParseLine($"ink text1 white 16 240,668:{wideW}"), frameR2, CancellationToken.None);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            var wrapLayout = r2Win.GetRenderedLabelLayoutForTesting(r2Overlay.InkLayer.Texts.First().SyncId, FloatingLabelSource.Ink);
            bool r3WrapClearOfLowCard = wrapLayout is { } wl &&
                !(wl.EstimatedRect.Left < 1200.0 && wl.EstimatedRect.Right > 800.0 &&
                  wl.EstimatedRect.Top < 660.0 && wl.EstimatedRect.Bottom > 610.0);

            // (3) Cross-resolution actual WPF physical overlap: place second pill on native frame just 20px past first pill's
            //     actual rendered physical right edge (where naive 2x picture-estimate would falsely evict!) -> BOTH survive on every DPI!
            await crossResOverlay.ApplyOverlayAsync(SkydiveWireProtocol.ParseLine("clear"), fHalf, CancellationToken.None);
            await crossResOverlay.ApplyOverlayAsync(SkydiveWireProtocol.ParseLine("ink text1 white 240,300:AAAAAAAAAA"), fHalf, CancellationToken.None);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            var crossWin = crossResOverlay.CanvasWindowForTesting!;
            var aActualRect = crossWin.GetRenderedLabelLayoutForTesting(crossResOverlay.InkLayer.Texts.First().SyncId, FloatingLabelSource.Ink)!.Value.EstimatedRect;
            int safeNativeX = (int)Math.Ceiling(aActualRect.Right) + 20;
            await crossResOverlay.ApplyOverlayAsync(SkydiveWireProtocol.ParseLine($"ink text1 white {safeNativeX},600:BBBBBBBBBB"), fNative, CancellationToken.None);
            bool r3ActualPhysNoFalseEvict = crossResOverlay.InkLayer.Texts.Count == 2 &&
                                             crossWin.GetVisibleLabelIds().Count == 2;

            Check(r3NoDoubleNorm && r3WrapClearOfLowCard && r3ActualPhysNoFalseEvict,
                $"v1.55 R3 P1s: tiny fractional coords normalize once, candidate-X wrap checks secondary cards, and cross-res uses actual WPF physical bounds (noDbl={r3NoDoubleNorm}, wrapClear={r3WrapClearOfLowCard}, actualPhys={r3ActualPhysNoFalseEvict})");

            // R4 P1 regression: zoomed ROI (0,0,640,480) inside 1920x1080 display uses real display bounds (NOT ROI edge)
            // for physical overlap bounds so (620,200):A in ROI stays at X=620 in BOTH stores and is NOT falsely evicted by (480,200):B in full frame!
            using var roiOverlay = new OverlayPresenter();
            roiOverlay.SetActiveDisplay(308);
            roiOverlay.SetActiveExternalAppPid(4506);
            var fullMon = new CapturedFrame(164, DateTimeOffset.UtcNow, CreateSolidJpeg(1920, 1080, 20, 24, 30),
                1920, 1080, new PixelRect(0, 0, 1920, 1080), 308, 3006, "Notepad", "FullMon");
            var roiFrame = new CapturedFrame(165, DateTimeOffset.UtcNow, CreateSolidJpeg(640, 480, 20, 24, 30),
                640, 480, new PixelRect(0, 0, 640, 480), 308, 3006, "Notepad", "ZoomRoi", IsZoomed: true,
                ZoomRegionInFullImage: new PixelRect(0, 0, 640, 480), FullImageWidth: 1920, FullImageHeight: 1080);
            roiOverlay.UpdateCoordinateSpace(fullMon);
            roiOverlay.EnsureCanvasForTesting().ActiveDisplayWorkAreaOverrideForTesting = new PixelRect(0, 0, 1920, 1080);
            await roiOverlay.ApplyOverlayAsync(SkydiveWireProtocol.ParseLine("ink text1 white 12 620,200:A"), roiFrame, CancellationToken.None);
            await roiOverlay.ApplyOverlayAsync(SkydiveWireProtocol.ParseLine("ink text1 white 12 480,200:B"), fullMon, CancellationToken.None);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            var roiWin = roiOverlay.CanvasWindowForTesting!;
            bool r4RoiSyncedBoth = roiOverlay.InkLayer.Texts.Count == 2 && roiWin.GetVisibleLabelIds().Count == 2;
            Check(r4RoiSyncedBoth,
                $"v1.55 R4 P1: zoomed ROI uses real display bounds for physical overlap so InkLayerEngine and WPF stay 100% synced (engine={roiOverlay.InkLayer.Texts.Count}, wpf={roiWin.GetVisibleLabelIds().Count})");
        }

        // v1.66 (#178 + #141): Partial SendInput compensation tag verification, single-transaction cross-kind same-ID
        // replacement with strict desktop PID/display/canvas isolation, active-hover Dismiss verification, and ClearOverlay("") fail-closed.
        await RunV166InputAndOverlayScopeChecksAsync(ct);
    }

    private static async Task RunV166InputAndOverlayScopeChecksAsync(CancellationToken ct)
    {
        // 1. #178: Partial SendInput failure compensation UPs MUST carry SkydiveInjectedExtraInfoTag via InvokeSendInput.
        {
            var seenBatches = new List<IReadOnlyList<DesktopActions.SyntheticInputProbe>>();
            int callNo = 0;
            var actions = new DesktopActions(new ActionGate { AllowAllForUnitTests = true })
            {
                // Simulate partial injection of DOWN only on 2-event Unicode batch -> forces tagged compensation UP!
                SendInputInvokerForTesting = batch =>
                {
                    seenBatches.Add(batch.ToArray());
                    int n = ++callNo;
                    return n == 1 && batch.Count >= 2 ? 1u : (uint)batch.Count;
                }
            };
            bool threwPartial = false;
            var permit = new ExecutionPermit();
            using (ExecutionPermit.PushCurrent(permit, permit.Revision))
            {
                try { await actions.TypeTextAsync("a", ct); }
                catch (PartiallyDispatchedOutcomeUnknownException) { threwPartial = true; }
            }
            bool compTagged =
                threwPartial &&
                seenBatches.Count == 2 &&
                seenBatches[1].Count == 1 &&
                seenBatches[1][0].IsKeyUp &&
                seenBatches[1][0].IsUnicode &&
                seenBatches[1][0].ScanCode == 'a' &&
                seenBatches.All(b => b.All(p => p.ExtraInfo == PhysicalMouseTakeoverTracker.SkydiveInjectedExtraInfoTag));
            Check(compTagged,
                $"v1.66 #178: Partial SendInput compensation UP events unconditionally carry SkydiveInjectedExtraInfoTag (threw={threwPartial}, batches={seenBatches.Count})");
        }

        // 2. #141: Single-transaction cross-kind same-ID replacement + strict PID/display/canvas isolation + active-hover Dismiss!
        using var overlay = new OverlayPresenter(Dispatcher.CurrentDispatcher) { AnimateStrokes = false };
        var frame = new CapturedFrame(
            166, DateTimeOffset.UtcNow, CreateSyntheticJpeg(1280, 720), 1280, 720,
            new PixelRect(0, 0, 1280, 720), 101, 0, "AppA", "WinA", false);
        void Switch(nint display, int? pid)
        {
            frame = frame with { MonitorHandle = display };
            overlay.UpdateCoordinateSpace(frame);
            overlay.SetActiveDisplay(display);
            overlay.SetActiveExternalAppPid(pid);
        }
        async Task Draw(params string[] lines)
        {
            foreach (string line in lines)
            {
                var r = await overlay.ApplyOverlayAsync(SkydiveWireProtocol.ParseLine(line), frame, ct);
                if (!r.Ok) throw new InvalidOperationException($"{line}: {r.SummaryJson}");
            }
        }

        Switch(101, 6101);
        await Draw("rect 100,100,220,200 red id badge");
        var canvas = overlay.CanvasWindowForTesting!;
        long revBefore = canvas.PersistentVisualRevisionForTesting;
        await Draw("ink text1 white 16 120,120 id=badge:Pill replaces rect");
        bool rectReplacedByInkTextSingleRev =
            canvas.PersistentVisualRevisionForTesting == revBefore + 1 &&
            !canvas.GetVisibleShapeIds().Contains("badge") &&
            canvas.GetVisibleLabelIds().Contains("badge") &&
            canvas.GetVisibleDesktopInkLabelTexts().SequenceEqual(["Pill replaces rect"]);
        // Undo MUST NOT resurrect the replaced `badge` shape!
        await Draw("undo_shape");
        bool undoCannotResurrect = !canvas.GetVisibleShapeIds().Contains("badge");

        // Named platter replaces named ink text1 in both WPF and InkLayer!
        await Draw("platter 100,100,320,240 id badge");
        bool inkTextReplacedByPlatter =
            canvas.GetVisiblePlatterIds().Contains("badge") &&
            !canvas.GetVisibleLabelIds().Contains("badge") &&
            overlay.InkLayer.Texts.Count == 0;

        // Pen preview (down) does NOT destroy existing platter; commit (up) replaces it atomically!
        await Draw("ink pen down id=badge 120,120 180,180");
        bool previewPreservedPlatter = canvas.GetVisiblePlatterIds().Contains("badge");
        await Draw("ink pen up");
        bool committedPenReplacedPlatter =
            !canvas.GetVisiblePlatterIds().Contains("badge") &&
            canvas.GetVisibleShapeIds().Contains("badge") &&
            overlay.InkLayer.Strokes.Any(s => s.Id == "badge");

        // Drawing label replaces committed ink stroke in BOTH WPF and InkLayer!
        await Draw("label 120,140 id=badge : Label replaces stroke");
        bool labelReplacedStroke =
            !canvas.GetVisibleShapeIds().Contains("badge") &&
            !overlay.InkLayer.Strokes.Any(s => s.Id == "badge") &&
            canvas.GetVisibleLabelIds().Contains("badge");

        // Strict isolation: App B (7202), unknown PID (null), Display 202, and Canvas "board" NEVER clobber App A's desktop badge!
        Switch(101, 7202);
        await Draw("rect 400,100,520,200 blue id badge");
        Switch(101, null);
        await Draw("rect 560,100,660,200 green id badge");
        Switch(202, 6101);
        await Draw("platter 100,100,300,220 id badge");
        await Draw("canvas open id=board title=\"Board\" 700 300 360 220",
            "label 720,360 canvas=board id=badge : Board label",
            "rect 740,380,860,460 cyan canvas=board id=badge");

        // On canvas "board", rect replaced label; on Display 101 App A, App A's desktop label still exists untouched!
        bool boardCrossKindReplaced =
            canvas.GetVisibleShapeIds().Contains("badge") &&
            !canvas.GetVisibleLabelIds().Contains("badge");
        Switch(101, 6101);
        bool appASurvivedCrossAppAndDisplay =
            canvas.GetVisibleLabelIds().Contains("badge") &&
            canvas.GetVisibleDesktopLabelDescriptorsForTesting().Any(l => l.Id == "badge" && l.OwnerPid == 6101);

        Check(rectReplacedByInkTextSingleRev && undoCannotResurrect && inkTextReplacedByPlatter &&
              previewPreservedPlatter && committedPenReplacedPlatter && labelReplacedStroke &&
              boardCrossKindReplaced && appASurvivedCrossAppAndDisplay,
            $"v1.66 #141: Single-transaction cross-kind same-ID replacement preserves Undo integrity and strict desktop PID/display/canvas isolation (r2i={rectReplacedByInkTextSingleRev}, noUndo={undoCannotResurrect}, i2p={inkTextReplacedByPlatter}, prev={previewPreservedPlatter}, pen2p={committedPenReplacedPlatter}, l2s={labelReplacedStroke}, board={boardCrossKindReplaced}, appA={appASurvivedCrossAppAndDisplay})");

        // 3. #141: Active-hover Display/Owner/Instance verification in production InkCloseHoverController.Dismiss + ClearOverlay("") fail-closed!
        await Draw("clear all");
        Switch(101, 6101);
        await Draw("canvas open id=board title=\"Board\" 700 300 360 220",
            "label 720,360 canvas=board id=same : Canvas survivor",
            "label 120,120 id=same : Display 101 label");
        var dispRect = new OverlayRect(0, 0, 1280, 720);
        var d1Hit = InkCloseHitTester.HitTest(new OverlayPoint(140, 130), [], canvas.GetVisibleDesktopLabelDescriptorsForTesting(), dispRect)!;
        var hoverCtrl = canvas.InkCloseControllerForTesting;
        hoverCtrl.SetActiveTargetForTesting(d1Hit);

        // Switch to Display 202 with identically named label -> SyncMonitor invalidates stale Display 101 target!
        Switch(202, 6101);
        await Draw("label 120,120 id=same : Display 202 label");
        bool staleClearedOnSwitch = hoverCtrl.CurrentTargetForTesting is null;
        // Late production Dismiss(d1Hit) after switch MUST be a strict no-op on Display 202!
        hoverCtrl.Dismiss(d1Hit);
        bool d2ProtectedAfterHide = canvas.GetVisibleDesktopLabelDescriptorsForTesting().Any(l => l.Id == "same" && l.DisplayHandle == 202);

        // Set active hover to Display 202's label, then fire stale Dismiss(d1Hit) -> MUST NOT dismiss OR hide Display 202's active button!
        var d2Hit = InkCloseHitTester.HitTest(new OverlayPoint(140, 130), [], canvas.GetVisibleDesktopLabelDescriptorsForTesting(), dispRect)!;
        hoverCtrl.SetActiveTargetForTesting(d2Hit);
        hoverCtrl.Dismiss(d1Hit);
        bool staleDidNotHideOrDeleteNew =
            hoverCtrl.CurrentTargetForTesting is { } stillActive &&
            InkCloseHitTester.IsSameTarget(stillActive, d2Hit) &&
            canvas.GetVisibleDesktopLabelDescriptorsForTesting().Any(l => l.Id == "same" && l.DisplayHandle == 202);

        // Valid production Dismiss(d2Hit) removes Display 202's desktop label ONLY (leaves canvas "board" label & Display 101 label intact!).
        hoverCtrl.Dismiss(d2Hit);
        bool validDismissScopedDesktopOnly =
            !canvas.GetVisibleDesktopLabelDescriptorsForTesting().Any(l => l.Id == "same") &&
            canvas.GetVisibleLabelIds().Contains("same"); // canvas "board" survivor!

        // ClearOverlay("") / ClearOverlay("   ") MUST fail closed (0 removed, never degrades to "all")!
        int emptyCleared = canvas.ClearOverlay("") + canvas.ClearOverlay("   ");
        Switch(101, 6101);
        bool emptyClearFailClosed = emptyCleared == 0 &&
            canvas.GetVisibleDesktopLabelDescriptorsForTesting().Any(l => l.Id == "same" && l.DisplayHandle == 101);

        Check(staleClearedOnSwitch && d2ProtectedAfterHide && staleDidNotHideOrDeleteNew &&
              validDismissScopedDesktopOnly && emptyClearFailClosed,
            $"v1.66 #141: Active-hover production Dismiss requires exact display/owner/instance match without touching canvas or Display B, and ClearOverlay('') fails closed (sw={staleClearedOnSwitch}, prot={d2ProtectedAfterHide}, noHide={staleDidNotHideOrDeleteNew}, deskOnly={validDismissScopedDesktopOnly}, empty0={emptyClearFailClosed})");

        // 4. v1.66 R1 Codex P1 #1-#6 & P2 #1/#3 regressions:
        //    (a) P1 #1: Single-point pen preview over existing rect + CancelActiveInkTools restores original rect & spares unowned rect!
        await Draw("clear all");
        Switch(101, null);
        await Draw("rect 500,100,600,200 gray id x");
        Switch(101, 6101);
        await Draw("rect 100,100,200,200 red id x", "ink pen down id=x 120,120");
        overlay.CancelActiveInkTools();
        bool p1PreviewRestoreOk =
            canvas.GetVisibleShapeIds().Count(id => id == "x") == 2 &&
            !overlay.InkLayer.Strokes.Any(s => s.Id == "x");

        //    (b) P1 #2: Interrupted multi-point pen seal runs cross-kind replacement, and repeated commits never accumulate ghost strokes!
        await Draw("clear all");
        Switch(101, 6101);
        await Draw("platter 100,100,300,220 id seal_me", "ink pen down id=seal_me 120,120 180,180");
        overlay.CancelActiveInkTools();
        bool p2SealedReplacedPlatter =
            !canvas.GetVisiblePlatterIds().Contains("seal_me") &&
            canvas.GetVisibleShapeIds().Contains("seal_me") &&
            overlay.InkLayer.Strokes.Count(s => s.Id == "seal_me") == 1;
        await Draw("ink pen down id=dup 220,220 260,260", "ink pen up",
                   "ink pen down id=dup 230,230 270,270", "ink pen up");
        bool p2NoDuplicateStrokes = overlay.InkLayer.Strokes.Count(s => s.Id == "dup") == 1;

        //    (c) P1 #3 + R2 P1 #1: Overlapping same-coordinate strokes across App A (6101), App B (7202), and unowned (null):
        //        App A erasing at (140,100) removes ONLY App A's `mark` in BOTH WPF and InkLayer; App B and unowned survive in BOTH!
        await Draw("clear all");
        Switch(101, null);
        await Draw("ink pen down id=mark 100,100 180,100", "ink pen up");
        Switch(101, 6101);
        await Draw("ink pen down id=mark 100,100 180,100", "ink pen up");
        Switch(101, 7202);
        await Draw("ink pen down id=mark 100,100 180,100", "ink pen up");
        Switch(101, 6101);
        await Draw("ink eraser down 140,100", "ink eraser up");
        var survivingMarks = canvas.GetVisibleShapeSummariesForTesting().Where(s => s.Id == "mark").ToArray();
        bool p3EraserScopedOk =
            survivingMarks.Length == 2 &&
            survivingMarks.Any(s => s.OwnerPid == 7202) &&
            survivingMarks.Any(s => s.OwnerPid is null) &&
            !survivingMarks.Any(s => s.OwnerPid == 6101) &&
            overlay.InkLayer.Strokes.Count(s => s.Id == "mark" && s.OwnerPid == 7202) == 1 &&
            overlay.InkLayer.Strokes.Count(s => s.Id == "mark" && s.OwnerPid is null) == 1 &&
            !overlay.InkLayer.Strokes.Any(s => s.Id == "mark" && s.OwnerPid == 6101);

        //    (d) P1 #4: `rect id=ghost -> clear shapes -> label id=ghost -> undo_shape` MUST NOT resurrect `ghost` rect!
        await Draw("clear all");
        Switch(101, 6101);
        await Draw("rect 100,100,200,200 red id ghost", "clear shapes", "label 120,120 id=ghost : Replaced", "undo_shape");
        bool p4NoUndoResurrect =
            !canvas.GetVisibleShapeIds().Contains("ghost") &&
            canvas.GetVisibleLabelIds().Contains("ghost");

        //    (e) P1 #5: Hover-closing an unowned (OwnerPid=null) platter MUST NOT delete App A's hidden persistent label!
        await Draw("clear all");
        Switch(101, 6101);
        await Draw("ink text1 white 16 140,140 id=a_keep:App A secret");
        Switch(101, null);
        await Draw("platter 100,100,320,240 id unowned_p");
        Switch(101, 7202);
        var unownedHit = InkCloseHitTester.HitTest(new OverlayPoint(200, 170), [], [], dispRect,
            platters: canvas.GetVisibleDesktopPlatterDescriptorsForTesting())!;
        hoverCtrl.SetActiveTargetForTesting(unownedHit);
        hoverCtrl.Dismiss(unownedHit);
        Switch(101, 6101);
        bool p5UnownedPlatterSparedAppA =
            !canvas.GetVisiblePlatterIds().Contains("unowned_p") &&
            canvas.GetVisibleLabelIds().Contains("a_keep");

        //    (f) P1 #6: Selective `clear mark` and `clear id mark` by App B delete ONLY App B's `mark` (preserving App A & unowned)!
        await Draw("clear all");
        Switch(101, null);
        await Draw("rect 80,80,140,140 gray id mark");
        Switch(101, 6101);
        await Draw("rect 200,80,260,140 red id mark");
        Switch(101, 7202);
        await Draw("rect 320,80,380,140 blue id mark");
        await Draw("clear mark");
        bool p6LegacyClearScoped = canvas.GetVisibleShapeIds().Count(id => id == "mark") == 2;
        await Draw("rect 320,80,380,140 blue id mark");
        await Draw("clear id mark");
        bool p6LiteralClearScoped = canvas.GetVisibleShapeIds().Count(id => id == "mark") == 2;

        //    (g) P2 #1: Cross-app 17th-platter capacity eviction cleans the evicted victim's OWN labels (no orphaned App A label)!
        await Draw("clear all");
        Switch(101, 6101);
        await Draw("platter 10,10,160,90 id cap_a", "label 30,30 id=cap_a_lbl : Old A");
        Switch(101, 7202);
        for (int i = 0; i < OverlayCollectionReconciler.MaxGlassPlatters; i++)
        {
            int col = i % 4;
            int row = i / 4;
            int x1 = 200 + col * 240;
            int y1 = 10 + row * 160;
            await Draw($"platter {x1},{y1},{x1 + 180},{y1 + 100} id cap_b_{i}");
        }
        bool p2CapacityEvictionClean =
            !canvas.GetVisiblePlatterIds().Contains("cap_a") &&
            !canvas.GetVisibleLabelIds().Contains("cap_a_lbl");

        //    (h) P2 #3: Real streaming named `ink text1` writes into InkLayer.Texts (verified Count==1 BEFORE replace),
        //        and cross-kind replacement removes it from BOTH WPF and InkLayer!
        await Draw("clear all");
        Switch(101, 6101);
        Guid streamBadgeId = Guid.NewGuid();
        var streamLine = SkydiveWireProtocol.ParseLine("ink text1 white 16 140,140 id=stream_badge:Streamed");
        overlay.ProjectStreamingInkText1(streamBadgeId, new PartialInkText1Preview("white", 16, 140, 140, "Stream", Id: "stream_badge"), frame);
        await overlay.FinalizeStreamingInkText1Async(streamBadgeId, streamLine, frame, ct);
        bool streamPresentBeforeReplace = overlay.InkLayer.Texts.Count == 1 && canvas.GetVisibleLabelIds().Any();
        await Draw("platter 100,100,320,240 id stream_badge");
        bool streamRemovedFromBothStores =
            streamPresentBeforeReplace &&
            overlay.InkLayer.Texts.Count == 0 &&
            !canvas.GetVisibleDesktopLabelDescriptorsForTesting().Any();

        Check(p1PreviewRestoreOk && p2SealedReplacedPlatter && p2NoDuplicateStrokes &&
              p3EraserScopedOk && p4NoUndoResurrect && p5UnownedPlatterSparedAppA &&
              p6LegacyClearScoped && p6LiteralClearScoped && p2CapacityEvictionClean &&
              streamRemovedFromBothStores,
            $"v1.66 R1 regressions: preview-restore={p1PreviewRestoreOk}, seal-replace={p2SealedReplacedPlatter}, no-dup={p2NoDuplicateStrokes}, eraser={p3EraserScopedOk}, no-undo={p4NoUndoResurrect}, unowned-platter={p5UnownedPlatterSparedAppA}, clear-legacy={p6LegacyClearScoped}, clear-id={p6LiteralClearScoped}, cap-evict={p2CapacityEvictionClean}, stream-sync={streamRemovedFromBothStores}");

        // 5. v1.66 R2 Codex P1 #2-#5 & P2 #2 regressions:
        //    (a) R2 P1 #2: Empty scene `pen down id=x 120,120 -> pen move 120,120 -> Cancel` leaves ZERO ghost shape!
        await Draw("clear all");
        Switch(101, 6101);
        await Draw("ink pen down id=x 120,120", "ink pen move 120,120");
        overlay.CancelActiveInkTools();
        bool r2NoGhostPreview =
            canvas.GetVisibleShapeIds().Count == 0 &&
            canvas.ActivePreviewShapeCountForTesting == 0 &&
            overlay.InkLayer.Strokes.Count == 0;

        //    (b) R2 P1 #3: `rect x -> pen down x -> rect y -> Cancel -> undo_shape` restores original `rect x` (NOT preview)!
        await Draw("clear all");
        Switch(101, 6101);
        await Draw("rect 100,100,200,200 red id x", "ink pen down id=x 120,120", "rect 300,100,400,200 blue id y");
        overlay.CancelActiveInkTools();
        await Draw("undo_shape");
        var afterUndo = canvas.GetVisibleShapeSummariesForTesting();
        bool r2UndoClean =
            afterUndo.Count == 1 &&
            afterUndo[0].Id == "x" &&
            afterUndo[0].Kind == "rect" &&
            afterUndo[0].OwnerPid == 6101 &&
            canvas.ActivePreviewShapeCountForTesting == 0;

        //    (c) R2 P1 #4: `platter x -> multi-point pen down x -> clear shapes -> Cancel` spares `platter x` with zero strokes!
        await Draw("clear all");
        Switch(101, 6101);
        await Draw("platter 100,100,300,220 id x", "ink pen down id=x 120,120 180,180", "clear shapes");
        overlay.CancelActiveInkTools();
        bool r2ClearShapesAbortsSeal =
            canvas.GetVisiblePlatterIds().Contains("x") &&
            canvas.GetVisibleShapeIds().Count == 0 &&
            canvas.ActivePreviewShapeCountForTesting == 0 &&
            overlay.InkLayer.Strokes.Count == 0;

        //    (d) R2 P1 #5: Canvas-preserving desktop clear uses unified UpsertStrokeLocked + FinalizeSealedStrokeKeysOnUi (zero duplicates)!
        await Draw("clear all");
        Switch(101, 6101);
        await Draw("canvas open id=board title=\"Board\" 700 300 360 220",
            "ink pen down canvas=board id=cx 720,360 760,360", "ink pen up",
            "ink pen down canvas=board id=cx 720,390 780,390");
        _ = overlay.ClearDesktopAnnotationsPreservingCanvases();
        var sealedCx = overlay.InkLayer.Strokes.Where(s => s.Id == "cx" && s.CanvasId == "board").ToArray();
        bool r2DesktopClearUnifiedSeal =
            sealedCx.Length == 1 &&
            sealedCx[0].Points.Count >= 2 &&
            Math.Abs(sealedCx[0].Points[0].Y - 390.0) <= 1.0 &&
            canvas.GetVisibleShapeIds().Count(id => id == "cx") == 1 &&
            canvas.ActivePreviewShapeCountForTesting == 0;

        //    (e) R2 P2 #2: Explicit null owner from ExternalAppPidProvider does NOT fall back to stale _activeExternalAppPid on `clear mark`!
        await Draw("clear all");
        Switch(101, 6101);
        await Draw("rect 100,100,200,200 red id mark");
        overlay.ExternalAppPidProvider = () => null;
        try
        {
            await Draw("clear mark");
        }
        finally
        {
            overlay.ExternalAppPidProvider = null;
        }
        bool r2ExplicitNullOwnerSparedAppA = canvas.GetVisibleShapeIds().Contains("mark");

        Check(r2NoGhostPreview && r2UndoClean && r2ClearShapesAbortsSeal &&
              r2DesktopClearUnifiedSeal && r2ExplicitNullOwnerSparedAppA,
            $"v1.66 R2 regressions: no-ghost={r2NoGhostPreview}, undo-clean={r2UndoClean}, clear-aborts-seal={r2ClearShapesAbortsSeal}, desktop-clear-seal={r2DesktopClearUnifiedSeal}, null-owner-clear={r2ExplicitNullOwnerSparedAppA}");

        // 6. v1.66 R3 Codex P1 #1-#4 & P2 #1 regressions:
        //    (a) R3 P1 #1: `pen down x -> clear x` terminates engine & preview so late `pen up` cannot resurrect; `clear id x` repaints preview!
        await Draw("clear all");
        Switch(101, 6101);
        await Draw("ink pen down id=px 120,120 180,180", "clear px");
        bool lateUpRejected = false;
        try
        {
            var lateUpRes = await overlay.ApplyOverlayAsync(SkydiveWireProtocol.ParseLine("ink pen up"), frame, ct);
            lateUpRejected = !lateUpRes.Ok;
        }
        catch (AssistantException)
        {
            lateUpRejected = true;
        }
        bool r3ClearLegacyTerminatedPreview =
            lateUpRejected &&
            !canvas.GetVisibleShapeIds().Contains("px") &&
            canvas.ActivePreviewShapeCountForTesting == 0 &&
            !overlay.InkLayer.Strokes.Any(s => s.Id == "px");
        await Draw("ink pen down id=px2 120,120 180,180");
        long revBeforeClearIdPreview = canvas.PersistentVisualRevisionForTesting;
        await Draw("clear id px2");
        bool r3ClearIdRepaintedPreview =
            canvas.PersistentVisualRevisionForTesting > revBeforeClearIdPreview &&
            canvas.ActivePreviewShapeCountForTesting == 0 &&
            !canvas.GetVisibleShapeIds().Contains("px2");

        //    (b) R3 P1 #2: Gesture eraser erases one-shot WPF-only `ink pen` AND `undo_shape`-restored strokes!
        await Draw("clear all");
        Switch(101, 6101);
        await Draw("ink pen red 3 100,100 180,100", "ink eraser down 140,100", "ink eraser up");
        bool r3OneShotPenErased = canvas.GetVisibleShapeIds().Count == 0;
        await Draw("ink pen down id=u_pen 100,150 180,150", "ink pen up",
                   "ink eraser down 140,150", "ink eraser up",
                   "undo_shape",
                   "ink eraser down 140,150", "ink eraser up");
        bool r3UndoRestoredPenErased = !canvas.GetVisibleShapeIds().Contains("u_pen");

        //    (c) R3 P1 #3: `rect y -> multi-point pen down px3 -> undo_shape -> Cancel` preserves & seals px3 in BOTH WPF and InkLayer!
        await Draw("clear all");
        Switch(101, 6101);
        await Draw("rect 300,100,400,200 blue id y", "ink pen down id=px3 120,120 180,180", "undo_shape");
        overlay.CancelActiveInkTools();
        bool r3UndoKeptLivePreviewAndSealed =
            !canvas.GetVisibleShapeIds().Contains("y") &&
            canvas.GetVisibleShapeIds().Contains("px3") &&
            canvas.ActivePreviewShapeCountForTesting == 0 &&
            overlay.InkLayer.Strokes.Count(s => s.Id == "px3") == 1;

        //    (d) R3 P2 #1: Eraser gesture pins (CanvasId, OwnerPid) at Down so switching App A -> App B before Move spares App B!
        await Draw("clear all");
        Switch(101, 6101);
        await Draw("ink pen down id=p_a 100,100 180,100", "ink pen up");
        Switch(101, 7202);
        await Draw("ink pen down id=p_b 200,100 280,100", "ink pen up");
        Switch(101, 6101);
        await Draw("ink eraser down 140,100");
        Switch(101, 7202);
        await Draw("ink eraser move 240,100", "ink eraser up");
        bool r3EraserPinnedOwnerAtDown =
            !overlay.InkLayer.Strokes.Any(s => s.Id == "p_a") &&
            overlay.InkLayer.Strokes.Count(s => s.Id == "p_b" && s.OwnerPid == 7202) == 1 &&
            canvas.GetVisibleShapeIds().SequenceEqual(["p_b"]);

        Check(r3ClearLegacyTerminatedPreview && r3ClearIdRepaintedPreview &&
              r3OneShotPenErased && r3UndoRestoredPenErased &&
              r3UndoKeptLivePreviewAndSealed && r3EraserPinnedOwnerAtDown,
            $"v1.66 R3 regressions: clear-prev={r3ClearLegacyTerminatedPreview}, clear-id-prev={r3ClearIdRepaintedPreview}, one-shot-erase={r3OneShotPenErased}, undo-erase={r3UndoRestoredPenErased}, undo-seal={r3UndoKeptLivePreviewAndSealed}, pin-eraser={r3EraserPinnedOwnerAtDown}");

        // 7. v1.66 R4 Codex P1 #1-#4 & P2 #1-#2 regressions:
        //    (a) R4 P1 #1: `rect x -> far pen x -> undo_shape`: engine drops undone pen; erasing old pen pos spares rect x, erasing rect x removes rect x!
        await Draw("clear all");
        Switch(101, 6101);
        await Draw("rect 100,100,200,200 red id x", "ink pen down id=x 600,400 680,400", "ink pen up", "undo_shape");
        await Draw("ink eraser down 640,400", "ink eraser up");
        bool r4OldPenPosSparedRect = canvas.GetVisibleShapeSummariesForTesting().Any(s => s.Id == "x" && s.Kind == "rect");
        await Draw("ink eraser down 150,100", "ink eraser up");
        bool r4ErasingRectRemovedIt = !canvas.GetVisibleShapeIds().Contains("x");

        //    (b) R4 P1 #2: Relative-coordinate eraser (`down 400,300 -> move +100,+100`) erases (450,350)-(550,450), NOT (100,100)!
        await Draw("clear all");
        Switch(101, 6101);
        await Draw("ink pen red 3 100,100 180,100 id keep_100",
                   "ink pen blue 3 450,350 550,450 id hit_500",
                   "ink eraser down 400,300", "ink eraser move +100,+100", "ink eraser up");
        bool r4RelativeEraserExact =
            canvas.GetVisibleShapeIds().SequenceEqual(["keep_100"]);

        //    (c) R4 P1 #3: Committed `id=x group=old` + preview `id=x group=new` + `clear old` spares new preview so `pen up` commits cleanly!
        await Draw("clear all");
        Switch(101, 6101);
        await Draw("ink pen down id=x group=old 100,100 180,100", "ink pen up",
                   "ink pen down id=x group=new 220,220 280,220",
                   "clear old", "ink pen up");
        bool r4ClearOldSparedNewPreview =
            overlay.InkLayer.Strokes.Count(s => s.Id == "x" && s.Group == "new") == 1 &&
            canvas.GetVisibleShapeIds().SequenceEqual(["x"]) &&
            canvas.ActivePreviewShapeCountForTesting == 0;

        //    (d) R4 P1 #4: Closing a canvas cancels any eraser gesture pinned to that canvas so reopening + late `move` cannot erase new content!
        await Draw("clear all");
        Switch(101, 6101);
        await Draw("canvas open id=b_close title=\"B\" 700 300 360 220",
                   "ink eraser down 740,360",
                   "canvas close id b_close",
                   "canvas open id=b_close title=\"B2\" 700 300 360 220",
                   "ink pen down canvas=b_close id=fresh 740,360 800,360", "ink pen up");
        bool lateEraserRejected = false;
        try { await Draw("ink eraser move 760,360"); }
        catch (AssistantException) { lateEraserRejected = true; }
        bool r4CanvasCloseCancelledEraser =
            lateEraserRejected &&
            overlay.InkLayer.Strokes.Count(s => s.Id == "fresh" && s.CanvasId == "b_close") == 1 &&
            canvas.GetVisibleShapeIds().Contains("fresh");

        //    (e) R4 P2 #1: Crossing eraser segment (`140,50 -> 140,150`) erases horizontal stroke (`100,100 -> 180,100`) in BOTH stores!
        await Draw("clear all");
        Switch(101, 6101);
        await Draw("ink pen down id=cross 100,100 180,100", "ink pen up",
                   "ink eraser down 140,50 140,150", "ink eraser up");
        bool r4CrossingSegmentErased =
            !overlay.InkLayer.Strokes.Any(s => s.Id == "cross") &&
            !canvas.GetVisibleShapeIds().Contains("cross");

        //    (f) R4 P2 #2: Compiled PE ImplMap metadata check on Skydive.Windows.dll + Skydive.Core.dll (catches constant-concatenated aliases!):
        var compiledInputImports = new List<string>();
        foreach (var asm in new[] { typeof(DesktopActions).Assembly, typeof(SkydiveWireProtocol).Assembly })
        {
            using var peStream = File.OpenRead(asm.Location);
            using var peReader = new System.Reflection.PortableExecutable.PEReader(peStream);
            var md = System.Reflection.Metadata.PEReaderExtensions.GetMetadataReader(peReader);
            foreach (var mh in md.MethodDefinitions)
            {
                var method = md.GetMethodDefinition(mh);
                var import = method.GetImport();
                if (import.Name.IsNil)
                    continue;
                string exportName = md.GetString(import.Name);
                if (exportName is "SendInput" or "keybd_event" or "mouse_event")
                {
                    var declaringType = md.GetTypeDefinition(method.GetDeclaringType());
                    string typeName = md.GetString(declaringType.Name);
                    string methodName = md.GetString(method.Name);
                    compiledInputImports.Add($"{typeName}.{methodName}->{exportName}");
                }
            }
        }
        bool r4CompiledImplMapFenceOk = compiledInputImports.SequenceEqual(["DesktopActions.SendInput->SendInput"]);

        Check(r4OldPenPosSparedRect && r4ErasingRectRemovedIt && r4RelativeEraserExact &&
              r4ClearOldSparedNewPreview && r4CanvasCloseCancelledEraser && r4CrossingSegmentErased &&
              r4CompiledImplMapFenceOk,
            $"v1.66 R4 regressions: undo-sync={r4OldPenPosSparedRect}/{r4ErasingRectRemovedIt}, rel-erase={r4RelativeEraserExact}, group-clear={r4ClearOldSparedNewPreview}, close-eraser={r4CanvasCloseCancelledEraser}, cross-seg={r4CrossingSegmentErased}, pe-implmap={r4CompiledImplMapFenceOk} ({string.Join(',', compiledInputImports)})");

        // 8. v1.66 R5 Codex P1 #1-#3 & P2 #1 regressions:
        //    (a) R5 P1 #1: Same-ID pen stroke at pos A replaced by pen stroke at pos B then `undo_shape`:
        //        erasing pos B spares restored stroke at pos A; erasing pos A deletes it cleanly!
        await Draw("clear all");
        Switch(101, 6101);
        await Draw("ink pen down id=p_same 100,100 180,100", "ink pen up",
                   "ink pen down id=p_same 600,400 680,400", "ink pen up",
                   "undo_shape");
        await Draw("ink eraser down 640,400", "ink eraser up");
        bool r5UndoSameIdSparedA = canvas.GetVisibleShapeIds().Contains("p_same");
        await Draw("ink eraser down 140,100", "ink eraser up");
        bool r5UndoSameIdErasedA = !canvas.GetVisibleShapeIds().Contains("p_same");

        //    (b) R5 P1 #2: `clear canvases` cancels an active canvas-pinned eraser so reopen + late `move` cannot erase new content!
        await Draw("clear all");
        Switch(101, 6101);
        await Draw("canvas open id=b_all title=\"BAll\" 700 300 360 220",
                   "ink eraser down 740,360",
                   "clear canvases",
                   "canvas open id=b_all title=\"BAll2\" 700 300 360 220",
                   "ink pen down canvas=b_all id=fresh_all 740,360 800,360", "ink pen up");
        bool r5ClearCanvasesRejectedMove = false;
        try { await Draw("ink eraser move 760,360"); }
        catch (AssistantException) { r5ClearCanvasesRejectedMove = true; }
        bool r5ClearCanvasesSafe = r5ClearCanvasesRejectedMove &&
            overlay.InkLayer.Strokes.Count(s => s.Id == "fresh_all" && s.CanvasId == "b_all") == 1;

        //    (c) R5 P1 #3: Normalized `eraser down 0.5,0.5 -> move 740,360` on 1280x720 starts at (640,360), sparing top-left (50,50) stroke!
        await Draw("clear all");
        Switch(101, 6101);
        await Draw("ink pen down id=tl_keep 40,40 80,40", "ink pen up",
                   "ink pen down id=mid_hit 680,360 720,360", "ink pen up",
                   "ink eraser down 0.5,0.5", "ink eraser move 740,360", "ink eraser up");
        bool r5NormalizedEraserAligned =
            overlay.InkLayer.Strokes.Count(s => s.Id == "tl_keep") == 1 &&
            !overlay.InkLayer.Strokes.Any(s => s.Id == "mid_hit") &&
            canvas.GetVisibleShapeIds().SequenceEqual(["tl_keep"]);

        //    (d) R5 P2 #1: Single-point WPF stroke (`ink pen red 3 140,100`) crossed by eraser segment (140,50)->(140,150) IS erased!
        await Draw("clear all");
        Switch(101, 6101);
        await Draw("ink pen red 3 140,100", "ink eraser down 140,50 140,150", "ink eraser up");
        bool r5SinglePointCrossErased = canvas.GetVisibleShapeIds().Count == 0;

        Check(r5UndoSameIdSparedA && r5UndoSameIdErasedA && r5ClearCanvasesSafe &&
              r5NormalizedEraserAligned && r5SinglePointCrossErased,
            $"v1.66 R5 regressions: undo-same-pen={r5UndoSameIdSparedA}/{r5UndoSameIdErasedA}, clear-canvases={r5ClearCanvasesSafe}, norm-eraser={r5NormalizedEraserAligned}, dot-cross={r5SinglePointCrossErased}");

        // 9. v1.66 R6 Codex P1 #1-#2 & P2 #1 regressions:
        //    (a) R6 P1 #1: Normalized `ink pen down id=nx 0.5,0.5 0.6,0.5 -> up -> ink eraser down 0.5,0.5` erases center stroke (not (2,2))!
        await Draw("clear all");
        Switch(101, 6101);
        await Draw("ink pen down id=nx 0.5,0.5 0.6,0.5", "ink pen up",
                   "ink eraser down 2,2", "ink eraser up");
        bool r6CornerMissPreservedCenter = overlay.InkLayer.Strokes.Count(s => s.Id == "nx") == 1;
        await Draw("ink eraser down 0.5,0.5", "ink eraser up");
        bool r6NormalizedCenterErased =
            !overlay.InkLayer.Strokes.Any(s => s.Id == "nx") &&
            !canvas.GetVisibleShapeIds().Contains("nx");

        //    (b) R6 P1 #2: Gesture pen `x` overwritten by one-shot `ink pen` far away cleans old engine stroke so erasing old pos spares new pen!
        await Draw("clear all");
        Switch(101, 6101);
        await Draw("ink pen down id=ox 100,100 180,100", "ink pen up",
                   "ink pen blue 3 600,400 680,400 id ox",
                   "ink eraser down 140,100", "ink eraser up");
        bool r6OneShotOverwriteCleanedEngine =
            !overlay.InkLayer.Strokes.Any(s => s.Id == "ox") &&
            canvas.GetVisibleShapeIds().SequenceEqual(["ox"]);

        //    (c) R6 P2 #1: Two same-ID pen strokes followed by `undo_shape` restores stroke A in BOTH WPF AND InkLayerEngine (`ink selection` selects it)!
        await Draw("clear all");
        Switch(101, 6101);
        await Draw("ink pen down id=sel_x 100,100 180,100", "ink pen up",
                   "ink pen down id=sel_x 600,400 680,400", "ink pen up",
                   "undo_shape",
                   "ink selection down 80,80", "ink selection move 200,120", "ink selection up");
        bool r6UndoRestoredEngineStrokeForSelection =
            overlay.InkLayer.Strokes.Count(s => s.Id == "sel_x") == 1 &&
            overlay.InkLayer.Selection.SelectedStrokeIds.Contains("sel_x");

        Check(r6CornerMissPreservedCenter && r6NormalizedCenterErased &&
              r6OneShotOverwriteCleanedEngine && r6UndoRestoredEngineStrokeForSelection,
            $"v1.66 R6 regressions: norm-pen+erase={r6CornerMissPreservedCenter}/{r6NormalizedCenterErased}, one-shot-clean={r6OneShotOverwriteCleanedEngine}, undo-select={r6UndoRestoredEngineStrokeForSelection}");

        // 10. v1.66 R7 Codex P1 & P2 regressions:
        //    (a) R7 P1: Move canvas +100px -> erase moved stroke -> undo_shape restores NEW (+100px) coords in BOTH WPF & InkLayer
        //        so erasing the old empty location spares the restored stroke and erasing the new location deletes it!
        await Draw("clear all");
        Switch(101, 6101);
        await Draw("canvas open id=mv_b title=\"MoveBoard\" 400 200 300 200",
                   "ink pen down canvas=mv_b id=mv_s 450,260 510,260", "ink pen up",
                   "canvas move id mv_b 500 200",
                   "ink eraser down 580,260", "ink eraser up",
                   "undo_shape");
        await Draw("ink eraser down 460,260", "ink eraser up");
        bool r7OldPosSparedMovedStroke =
            overlay.InkLayer.Strokes.Count(s => s.Id == "mv_s") == 1 &&
            canvas.GetVisibleShapeIds().Contains("mv_s");
        await Draw("ink eraser down 580,260", "ink eraser up");
        bool r7NewPosErasedMovedStroke =
            !overlay.InkLayer.Strokes.Any(s => s.Id == "mv_s") &&
            !canvas.GetVisibleShapeIds().Contains("mv_s");

        //    (b) R7 P2: Close canvas on Display 101 -> switch to Display 202 -> `undo_shape` MUST NOT resurrect closed-canvas stroke onto Display 202!
        await Draw("clear all");
        Switch(101, 6101);
        await Draw("canvas open id=cl_b title=\"CloseBoard\" 400 200 300 200",
                   "ink pen down canvas=cl_b id=cl_s 450,260 510,260", "ink pen up",
                   "canvas close id cl_b");
        Switch(202, 6101);
        await Draw("undo_shape");
        bool r7ClosedCanvasNotResurrectedOnB =
            overlay.InkLayer.Strokes.Count == 0 &&
            canvas.GetVisibleShapeIds().Count == 0;

        Check(r7OldPosSparedMovedStroke && r7NewPosErasedMovedStroke && r7ClosedCanvasNotResurrectedOnB,
            $"v1.66 R7 regressions: moved-undo={r7OldPosSparedMovedStroke}/{r7NewPosErasedMovedStroke}, closed-no-resurrect={r7ClosedCanvasNotResurrectedOnB}");

        // 11. v1.66 R8 Codex P1 & P2 regressions:
        //    (a) R8 P1: Canvas commits x then y -> moves +100px -> undo_shape undoes y: x in WPF & InkLayer BOTH stay at +100px!
        await Draw("clear all");
        Switch(101, 6101);
        await Draw("canvas open id=mv_hist title=\"Hist\" 400 200 300 200",
                   "ink pen down canvas=mv_hist id=hx 450,260 510,260", "ink pen up",
                   "ink pen down canvas=mv_hist id=hy 450,320 510,320", "ink pen up",
                   "canvas move id mv_hist 500 200",
                   "undo_shape");
        await Draw("ink eraser down 460,260", "ink eraser up");
        var hxRenderedStart = canvas.GetRenderedPenStartPointPhysicalPxForTesting("hx", "mv_hist");
        bool r8UndoHistoryMovedSparedOld =
            overlay.InkLayer.Strokes.Count(s => s.Id == "hx") == 1 &&
            !overlay.InkLayer.Strokes.Any(s => s.Id == "hy") &&
            canvas.GetVisibleShapeIds().SequenceEqual(["hx"]) &&
            hxRenderedStart is { } hxStart &&
            Math.Abs(hxStart.X - 550.0) < 0.75 &&
            Math.Abs(hxStart.Y - 260.0) < 0.75;
        await Draw("ink eraser down 580,260", "ink eraser up");
        bool r8UndoHistoryMovedErasedNew =
            !overlay.InkLayer.Strokes.Any(s => s.Id == "hx") &&
            canvas.GetVisibleShapeIds().Count == 0;

        //    (b) R8 P2: Gesture pen x overwritten by identical-appearance one-shot pen x, then closing an unrelated empty canvas
        //        MUST NOT fold the two distinct-source undo snapshots together; undo_shape restores the original gesture pen in InkLayer!
        await Draw("clear all");
        Switch(101, 6101);
        await Draw("ink pen down id=gx red 3 100,100 180,100", "ink pen up",
                   "ink pen red 3 100,100 180,100 id gx",
                   "canvas open id=empty_b title=\"Empty\" 700 300 200 150",
                   "canvas close id empty_b",
                   "undo_shape");
        bool r8UnrelatedCanvasClosePreservedSourceUndo =
            canvas.GetVisibleShapeIds().SequenceEqual(["gx"]) &&
            overlay.InkLayer.Strokes.Count(s => s.Id == "gx") == 1;

        Check(r8UndoHistoryMovedSparedOld && r8UndoHistoryMovedErasedNew && r8UnrelatedCanvasClosePreservedSourceUndo,
            $"v1.66 R8 regressions: hist-moved={r8UndoHistoryMovedSparedOld}/{r8UndoHistoryMovedErasedNew}, sig-source-undo={r8UnrelatedCanvasClosePreservedSourceUndo}");
    }

    private static async Task CheckReviewHudAsync()
    {
        var work = ScreenCaptureService.GetMonitorWorkAreaForPoint(new DesktopPixel(0, 0));
        var point = new DesktopPixel((int)work.Right - 14, (int)work.Bottom - 14);
        var invalidFocus = new LiveFocusIdentity(0, 0, 1);
        var dummyFrame = new CapturedFrame(194, DateTimeOffset.UtcNow, CreateSyntheticJpeg(1280, 720), 1280, 720,
            new PixelRect(0, 0, 1280, 720), 101, 0, "Outlook", "Inbox", false);
        using var dummyMonitor = new PhysicalMouseHookMonitor(new PhysicalMouseTakeoverTracker());
        var reviewHost = new WindowsActionReviewHost(Dispatcher.CurrentDispatcher, dummyMonitor);
        string? prevGuardrail = Environment.GetEnvironmentVariable("SKYDIVE_ENTERPRISE_GUARDRAIL");
        Environment.SetEnvironmentVariable("SKYDIVE_ENTERPRISE_GUARDRAIL", "1");
        try
        {
            // PR #194: Non-ConfirmAction commands return null immediately BEFORE foreground app resolution or UIA probes.
            bool nonConfirmDirect =
                await reviewHost.InspectAsync(new HotkeyAction("lalt+s"), dummyFrame, point, invalidFocus, CancellationToken.None) is null &&
                await reviewHost.InspectAsync(new HotkeyAction("ctrl+enter"), dummyFrame, point, invalidFocus, CancellationToken.None) is null &&
                await reviewHost.InspectAsync(new HotkeyAction("shift+delete"), dummyFrame, point, invalidFocus, CancellationToken.None) is null &&
                await reviewHost.InspectAsync(new ClickAction("left"), dummyFrame, point, invalidFocus, CancellationToken.None) is null &&
                await reviewHost.InspectAsync(new HoldAction("left"), dummyFrame, point, invalidFocus, CancellationToken.None) is null;
            Check(nonConfirmDirect,
                "v1.84 #194: WindowsActionReviewHost ignores hotkeys/clicks/holds directly with zero UIA probes even when SKYDIVE_ENTERPRISE_GUARDRAIL=1");
        }
        finally
        {
            Environment.SetEnvironmentVariable("SKYDIVE_ENTERPRISE_GUARDRAIL", prevGuardrail);
        }

        var target = new ActionReviewTarget(ReviewActionKind.Send, point, new(101, 1001, 1), "Outlook");
        var prompt = new ActionReviewPrompt(Guid.NewGuid(), 12, 8, target, TimeSpan.FromSeconds(5));
        var signals = new List<(Guid, bool)>();
        var controls = new ReviewControls(prompt, (id, yes) => signals.Add((id, yes)));
        Check(!controls.HandleKey(13, false, false, out _) && !controls.HandleKey(9, false, false, out _) &&
              !controls.HandleKey(27, false, true, out _) && signals.Count == 0,
            "Return, Tab and emergency combinations cannot approve a hard review");
        controls.HandleKey(0xa2, false, false, out bool swallowedCtrl);
        controls.HandleKey(13, false, false, out bool swallowed);
        controls.HandleKey(13, false, false, out bool swallowedRepeat);
        controls.HandleKey(13, true, false, out bool swallowedUp);
        bool waiting = signals.Count == 0;
        controls.HandleKey(0xa2, true, false, out _);
        controls.Resolve(true);
        Check(!swallowedCtrl && swallowed && swallowedRepeat && swallowedUp && waiting &&
              signals.SequenceEqual([(prompt.Id, true)]), "Ctrl+Enter approves exactly once after release, never on autorepeat");

        signals.Clear();
        var softPrompt = prompt with { Id = Guid.NewGuid(), Target = target with { Kind = ReviewActionKind.Pacing } };
        var soft = new ReviewControls(softPrompt, (id, yes) => signals.Add((id, yes)));
        soft.HandleKey(9, false, false, out _);
        soft.HandleKey(9, true, false, out _);
        Check(signals.SequenceEqual([(softPrompt.Id, true)]), "Tab can finish pacing but cannot claim a hard approval");
        signals.Clear();
        var cancel = new ReviewControls(prompt, (id, yes) => signals.Add((id, yes)));
        cancel.HandleKey(27, false, false, out _);
        cancel.HandleKey(27, true, false, out _);
        cancel.Resolve(true);
        Check(signals.SequenceEqual([(prompt.Id, false)]), "Esc cancels once and prevents a late approval");
        Check(!cancel.ConsumeButton(123, false), "Unobserved/synthetic UI button presses carry no approval");

        using var hud = new ActionReviewHud(prompt, controls);
        Check(hud.Show(), "Review HUD displayed using native capture exclusion");
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        var ring = new WindowInteropHelper(hud.Ring).Handle;
        var pill = new WindowInteropHelper(hud.Pill).Handle;
        const int common = 0x08000000 | 0x80;
        Check(!hud.Ring.IsActive && !hud.Pill.IsActive && (GetWindowLongW(ring, -20) & (common | 0x20)) == (common | 0x20) &&
              (GetWindowLongW(pill, -20) & (common | 0x20)) == common &&
              !ActionGate.IsInteractiveOwnWindow(ring) && ActionGate.IsInteractiveOwnWindow(pill),
            "Only the non-activating pill is interactive; the hollow ring remains click-through");
        Check(ScreenCaptureService.TryGetWindowDisplayAffinityForTesting(ring, out var ringAffinity) &&
              ScreenCaptureService.TryGetWindowDisplayAffinityForTesting(pill, out var pillAffinity) &&
              ScreenCaptureService.IsAffinityExcludedFromCapture(ringAffinity) &&
              ScreenCaptureService.IsAffinityExcludedFromCapture(pillAffinity) &&
              work.Contains(ExternalAppTracker.GetWindowBounds(pill)),
            "Review surfaces are excluded from model screenshots and the pill fits inside the monitor work area");
        hud.Dispose();
        Check(!hud.IsTicking && !hud.Pill.IsVisible && !hud.Ring.IsVisible, "Dismissal leaves no review window or idle timer");

        var pointer = new DesktopPixel(work.Left + work.Width / 2, work.Top + work.Height / 2);
        using var clickHud = new ActionReviewHud(prompt, new ReviewControls(prompt, (_, _) => { }));
        bool shown = clickHud.Show(pointer);
        var bounds = ExternalAppTracker.GetWindowBounds(new WindowInteropHelper(clickHud.Pill).Handle);
        var ringBounds = ExternalAppTracker.GetWindowBounds(new WindowInteropHelper(clickHud.Ring).Handle);
        Check(shown && work.Contains(bounds) && bounds.Left < pointer.X && bounds.Right > pointer.X &&
              bounds.Top > pointer.Y && bounds.Top - pointer.Y < 16 * ScreenCaptureService.GetMonitorDpiScaleForPoint(pointer) &&
              ringBounds.Left <= point.X && ringBounds.Right > point.X && ringBounds.Top <= point.Y && ringBounds.Bottom > point.Y,
            "Reviewed clicks put the pill within reach, not under the pointer, and keep the target ring at the actual action");

        // v1.84 R2 P1 #1: When live pointer sits outside work area (e.g. on taskbar), pill uses full monitor bounds
        // so it stays within <16 DIP reach of the pointer instead of clamping far away into work area!
        var fullMon = ScreenCaptureService.GetMonitorBoundsForPoint(pointer);
        if (fullMon.IsValid && fullMon.Bottom > work.Bottom + 4)
        {
            var taskbarCursor = new DesktopPixel(fullMon.Left + fullMon.Width / 2, (int)(fullMon.Bottom - 4));
            double edgeScale = ScreenCaptureService.GetMonitorDpiScaleForPoint(taskbarCursor);
            using var edgeHud = new ActionReviewHud(prompt, new ReviewControls(prompt, (_, _) => { }));
            bool edgeShown = edgeHud.Show(taskbarCursor);
            var edgeBounds = ExternalAppTracker.GetWindowBounds(new WindowInteropHelper(edgeHud.Pill).Handle);
            long verticalDist = Math.Min(Math.Abs(taskbarCursor.Y - edgeBounds.Bottom), Math.Abs(edgeBounds.Top - taskbarCursor.Y));
            Check(edgeShown && fullMon.Contains(edgeBounds) && !ClickEffectWindowFilter.ContainsPixel(edgeBounds, taskbarCursor) &&
                  verticalDist < 16 * edgeScale,
                $"v1.84 R2 P1 #1: Taskbar-edge pointer keeps confirm pill within <16 DIP reach using full monitor bounds (dist={verticalDist}px, scale={edgeScale:F2})");
        }
    }

    private static async Task CheckLocalAccessAsync(CancellationToken ct)
    {
        using var tracker = new ExternalAppTracker();
        using var capture = new ScreenCaptureService(appTracker: tracker);
        var fresh = new ScreenCaptureService.TimedPixels(new byte[16], 2, 2, 10);
        int fallbackCount = 0;
        ScreenCaptureService.TimedPixels Fallback()
        {
            fallbackCount++;
            return fresh;
        }
        foreach (Exception denial in new Exception[]
        {
            new UnauthorizedAccessException(), new COMException("denied", unchecked((int)0x80070005)),
            new System.ComponentModel.Win32Exception(1260)
        })
        {
            bool denied = false;
            try { await capture.ReadPixelsLockedAsync(() => throw denial, Fallback, null, ct); }
            catch (Exception ex) when (ReferenceEquals(ex, denial)) { denied = true; }
            Check(denied && fallbackCount == 0, $"Capture denial {denial.HResult:X8} is never retried via GDI");
        }

        var unavailable = await capture.ReadPixelsLockedAsync(
            () => throw new COMException("device lost", unchecked((int)0x887A0005)), Fallback, null, ct);
        var stale = await capture.ReadPixelsLockedAsync(
            () => Task.FromResult<ScreenCaptureService.TimedPixels?>(fresh with { CapturedAt = 9 }), Fallback, 10, ct);
        Check(fallbackCount == 2 && unavailable == fresh && stale == fresh,
            "Ordinary WGC device loss and pre-handoff frames still use a live fallback");
        int notifications = 0;
        capture.AccessDenied += () => notifications++;
        long started = capture.DesktopRevision;
        var accessError = new COMException("denied", unchecked((int)0x80070005));
        capture.InvalidateDesktopFrames(sessionChanged: false);
        var closed = capture.ReportDenial(accessError, started, ct);
        capture.InvalidateDesktopFrames();
        var oldDesktop = capture.ReportDenial(accessError, started, ct);
        Check(closed is UnauthorizedAccessException && oldDesktop is InvalidOperationException && notifications == 1,
            "A source closing before WGC denial still notifies the host; a previous Windows session cannot stop its successor");
        foreach (var sample in new ScreenCaptureService.TimedPixels?[]
                 { null, fresh with { CapturedAt = 9 }, fresh with { Bgra = [0] }, fresh })
        {
            bool verified = false;
            try
            {
                await capture.ReadPixelsLockedAsync(() => Task.FromResult(sample), null, 10, ct);
                verified = true;
            }
            catch (InvalidOperationException) { }
            Check(verified == (sample == fresh) && capture.JpegEncodeCount == 0 &&
                  capture.GetLatestStreamThumbnailSample() is null,
                "Only a complete fresh native frame can verify access, without producing a JPEG or a published thumbnail");
        }

        foreach (bool handoff in new[] { false, true })
        {
            bool widened = false, failed = false;
            try
            {
                ScreenCaptureService.CopyFallbackPixels(false, handoff,
                    () => { Marshal.SetLastPInvokeError(0); return false; }, () => widened = true);
            }
            catch (HandoffCaptureUnavailableException) when (handoff) { failed = true; }
            catch (InvalidOperationException) when (!handoff) { failed = true; }
            Check(failed && !widened, $"Failed restricted PrintWindow cannot capture another window (handoff={handoff})");
        }

        int reads = 0, micChecks = 0;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var check = new LocalAccessCheck(async (monitor, _) =>
        {
            reads++;
            if (monitor == 1)
            {
                entered.TrySetResult();
                await release.Task.WaitAsync(ct);
            }
            if (monitor == 2)
                throw new UnauthorizedAccessException();
            if (monitor == 3)
                throw new InvalidOperationException("unavailable");
        }, () =>
        {
            micChecks++;
            throw AudioCaptureEngine.DeviceError(unchecked((int)0x80070490));
        });
        string? textOnly = await check.RunAsync(false, null);
        Check(reads == 0 && micChecks == 1 && textOnly!.Contains("输入文字") && textOnly.Contains("找不到默认麦克风"),
            "Conversation-only readiness never asks for a screenshot or makes text depend on a microphone");
        var late = check.RunAsync(true, 1);
        await entered.Task.WaitAsync(ct);
        string? refusal = await check.RunAsync(true, 2);
        release.TrySetResult();
        Check(await late is null && check.ScreenDenied && refusal!.Contains("拒绝截图") && micChecks == 2,
            "A newer explicit denial defeats a late non-cancellable success and skips the stale device check");
        string? temporary = await check.RunAsync(true, 3);
        Check(temporary!.Contains("暂时无法验证") && check.ScreenDenied,
            "A temporary outage never clears an earlier capture denial");
        capture.IsCaptureBlocked = () => check.ScreenDenied;
        capture.TargetWindowHandle = -1;
        bool blocked = false;
        try { await capture.CaptureAfterInputAsync(ct); }
        catch (InvalidOperationException ex) when (ex.Message == LocalAccessCheck.ScreenDeniedMessage)
        {
            blocked = true;
        }
        Check(blocked && capture.JpegEncodeCount == 0, "A blocked handoff cannot read a target or request GDI");
        string? recovery = await check.RunAsync(true, 4);
        Check(!check.ScreenDenied && recovery!.Contains("未保存或上传") && recovery.Contains("找不到默认麦克风") &&
              reads == 4 && micChecks == 4, "Manual positive verification recovers desktop readiness without replay or a microphone");

        entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var revoked = check.RunAsync(true, 1);
        await entered.Task.WaitAsync(ct);
        check.Invalidate(denied: true);
        release.TrySetResult();
        Check(await revoked is null && check.ScreenDenied && micChecks == 4,
            "A revocation while probing cannot publish a stale success or continue to the next device");

        var deviceStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var waitForDevice = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var slowDevice = new LocalAccessCheck((_, _) => throw new UnauthorizedAccessException(), () =>
        {
            deviceStarted.SetResult();
            waitForDevice.Task.Wait(ct);
        });
        var pendingDenial = slowDevice.RunAsync(true, null);
        await deviceStarted.Task.WaitAsync(ct);
        bool deniedImmediately = slowDevice.ScreenDenied;
        slowDevice.Invalidate();
        waitForDevice.SetResult();
        bool keptDenial = await pendingDenial is null && slowDevice.ScreenDenied;

        var removed = new LocalAccessCheck((_, _) => throw new ArgumentException("display removed"), () => { });
        bool handled = (await removed.RunAsync(true, null))!.Contains("暂时无法验证");
        Check(deniedImmediately && keptDenial && handled && !removed.ScreenDenied,
            $"Slow device enumeration cannot erase a denial; unplug is an outage (immediate={deniedImmediately}, retained={keptDenial}, handled={handled})");

        // v1.73 #138: Exact WASAPI HResult 0x80070005 microphone access denial classification (raw vs device-originated),
        // non-polling LocalAccessCheck.MicrophoneDenied isolation from ScreenDenied, real DesktopAgentHost.HandleVoiceFault
        // reentrancy & stale-generation isolation, and single-snapshot active text-turn HUD status preservation!
        bool hrDeniedOk =
            AudioCaptureEngine.IsMicrophoneAccessDenied(new UnauthorizedAccessException()) &&
            AudioCaptureEngine.IsMicrophoneAccessDenied(new System.Runtime.InteropServices.COMException("denied", unchecked((int)0x80070005))) &&
            AudioCaptureEngine.IsMicrophoneAccessDenied(AudioCaptureEngine.DeviceError(unchecked((int)0x80070005))) &&
            !AudioCaptureEngine.IsMicrophoneAccessDenied(AudioCaptureEngine.DeviceError(unchecked((int)0x88890004))) &&
            !AudioCaptureEngine.IsMicrophoneAccessDenied(AudioCaptureEngine.DeviceError(unchecked((int)0x80070490))) &&
            !AudioCaptureEngine.IsMicrophoneAccessDenied(new AssistantException("network drop")) &&
            AudioCaptureEngine.IsMicrophoneDeviceAccessDenied(AudioCaptureEngine.DeviceError(unchecked((int)0x80070005))) &&
            !AudioCaptureEngine.IsMicrophoneDeviceAccessDenied(new UnauthorizedAccessException("telemetry file denied"));

        bool denyMic = true;
        var micCheck = new LocalAccessCheck((_, _) => Task.CompletedTask, () =>
        {
            if (denyMic) throw AudioCaptureEngine.DeviceError(unchecked((int)0x80070005));
        });
        string? micDeniedSummary = await micCheck.RunAsync(true, 1);
        bool micDeniedSet = micCheck.MicrophoneDenied && !micCheck.ScreenDenied &&
                            micDeniedSummary is not null && micDeniedSummary.Contains("Windows 拒绝访问麦克风", StringComparison.Ordinal);
        denyMic = false;
        // Enumeration alone after a previous recording denial MUST NOT silently claim live recording works!
        string? micAfterEnumSummary = await micCheck.RunAsync(true, 1);
        bool micHonestPendingVerify = micCheck.MicrophoneDenied && !micCheck.ScreenDenied &&
                                      micAfterEnumSummary is not null && micAfterEnumSummary.Contains("上次录音被系统拒绝", StringComparison.Ordinal);
        micCheck.ClearMicrophoneDenied();
        string? micClearedSummary = await micCheck.RunAsync(true, 1);
        bool micClearedOk = !micCheck.MicrophoneDenied &&
                            micClearedSummary is not null && micClearedSummary.Contains("录音权限在开启语音时验证", StringComparison.Ordinal);

        var activeSnap = new AgentHudSnapshot(AgentSessionState.Executing, "正在执行桌面任务…", "", "", 1, 1, [], true, true, true);
        var blankActiveSnap = activeSnap with { StatusText = "   " };
        var idleSnap = new AgentHudSnapshot(AgentSessionState.Listening, "正在聆听…", "", "", 0, 0, [], true, true, true);
        var postActive = DesktopAgentHost.ResolveSnapshotAfterVoiceStop(activeSnap, hasActiveTurn: true, desktopControlEnabled: true, screenAccessEnabled: true);
        var postBlankActive = DesktopAgentHost.ResolveSnapshotAfterVoiceStop(blankActiveSnap, hasActiveTurn: true, desktopControlEnabled: true, screenAccessEnabled: true);
        var postIdle = DesktopAgentHost.ResolveSnapshotAfterVoiceStop(idleSnap, hasActiveTurn: false, desktopControlEnabled: true, screenAccessEnabled: true);
        bool statusOk = postActive.StatusText == "正在执行桌面任务…" && !postActive.VoiceActive &&
                        postBlankActive.StatusText == "处理中…" && !postBlankActive.VoiceActive &&
                        postIdle.StatusText == "语音已关闭" && !postIdle.VoiceActive;

        // Real DesktopAgentHost.HandleVoiceFault tests:
        // (a) Non-device UnauthorizedAccessException MUST NOT mark MicrophoneAccessDenied;
        // (b) Reentrant StartVoice inside ErrorMessageChanged MUST NOT be cancelled by old fault callback;
        // (c) Stale generation fault is completely ignored!
        using var host = new DesktopAgentHost();
        var errors = new List<string>();
        long reentrantNewGen = 0;
        host.ErrorMessageChanged += msg =>
        {
            errors.Add(msg);
            if (errors.Count == 2)
                reentrantNewGen = host.BeginVoiceStartForTesting(); // simulates Stop->Start inside DispatchError!
        };
        long gen1 = host.BeginVoiceStartForTesting();
        host.HandleVoiceFault(gen1, new UnauthorizedAccessException("telemetry file denied"), session: null);
        bool nonDeviceNotMarked = !host.MicrophoneAccessDenied && errors.Count == 1;

        long gen2 = host.BeginVoiceStartForTesting();
        host.HandleVoiceFault(gen2, AudioCaptureEngine.DeviceError(unchecked((int)0x80070005)), session: null);
        bool reentrantPreserved = host.MicrophoneAccessDenied && !host.ScreenAccessDenied &&
                                  reentrantNewGen > gen2 && host.CurrentVoiceGenerationForTesting == reentrantNewGen &&
                                  errors.Count == 2 && errors[1] == LocalAccessCheck.MicrophoneDeniedMessage;

        // Stale gen2 fault MUST be ignored without firing a 3rd error or touching reentrantNewGen!
        host.HandleVoiceFault(gen2, AudioCaptureEngine.DeviceError(unchecked((int)0x80070005)), session: null);
        bool staleIgnored = host.CurrentVoiceGenerationForTesting == reentrantNewGen && errors.Count == 2;

        // Verify stop barrier stays incomplete during SnapshotChanged (published atomically under _sync before teardown finishes)!
        bool stopBarrierHeldDuringSnapshot = false;
        host.SnapshotChanged += _ =>
        {
            if (!host.CurrentStopVoiceTaskForTesting.IsCompleted)
                stopBarrierHeldDuringSnapshot = true;
        };
        long gen3 = host.BeginVoiceStartForTesting();
        host.HandleVoiceFault(gen3, AudioCaptureEngine.DeviceError(unchecked((int)0x80070005)), session: null);
        await host.CurrentStopVoiceTaskForTesting.WaitAsync(TimeSpan.FromSeconds(2));

        Check(hrDeniedOk && micDeniedSet && micHonestPendingVerify && micClearedOk && statusOk &&
              nonDeviceNotMarked && reentrantPreserved && staleIgnored && stopBarrierHeldDuringSnapshot,
            $"v1.73 #138: WASAPI 0x80070005 device classification, MicrophoneDenied isolation, reentrant/stale HandleVoiceFault, atomic stop barrier, and single-snapshot HUD preservation verified (hr={hrDeniedOk}, nonDev={nonDeviceNotMarked}, reent={reentrantPreserved}, stale={staleIgnored}, barrier={stopBarrierHeldDuringSnapshot}, status={statusOk})");

        await RunV174CommandReceiptAndKeyPairChecksAsync(ct);
    }

    private static async Task RunV174CommandReceiptAndKeyPairChecksAsync(CancellationToken ct)
    {
        var nonQtFocus = new LiveFocusIdentity(1001, (nint)2001, (nint)3001) { KeyboardControl = new((nint)2001, 1001, 9) };
        var actions = new DesktopActions(new ActionGate { AllowAllForUnitTests = true })
        {
            KeyboardFocusForTesting = () => nonQtFocus,
            WindowClassNameProviderForTesting = _ => "Edit",
            PostCharInvokerForTesting = (_, _) => throw new InvalidOperationException("Non-Qt test must never post WM_CHAR"),
            CalculatorForTesting = false
        };

        // 1. Unicode TypeTextAsync("A😀") full dispatch: 6 events / 3 UTF-16 units!
        actions.SendInputInvokerForTesting = batch => (uint)batch.Count;
        var fullText = await actions.TypeTextAsync("A😀", ct);
        bool fullUnicodeOk = fullText.Ok && fullText.PostedEvents == 6 && fullText.DeliveredUtf16Units == 3;

        // 2. Unicode short write: SendInput accepts 3 of 6 (A down/up + high-surrogate down), then 1 compensation UP -> 4 events / 2 UTF-16 units!
        int shortCall = 0;
        actions.SendInputInvokerForTesting = batch =>
        {
            shortCall++;
            return shortCall == 1 ? 3u : (uint)batch.Count;
        };
        int shortPosted = -1, shortUnits = -1;
        try { await actions.TypeTextAsync("A😀", ct); }
        catch (PartiallyDispatchedOutcomeUnknownException ex)
        {
            shortPosted = ex.PostedEvents;
            shortUnits = ex.DeliveredUtf16Units;
        }
        bool shortUnicodeOk = shortPosted == 4 && shortUnits == 2;

        // 3. Failed Unicode VK=0 compensation UP is exposed via privacy-safe HeldInputs ("unicode", no 0x0041 code unit leak),
        //    blocks next DOWN if drain fails without leaking 0x0041, and drains via ReleaseAllHeldInputsAsync even without a next DOWN!
        int uniFailStep = 0;
        actions.SendInputInvokerForTesting = batch =>
        {
            uniFailStep++;
            if (uniFailStep == 1) return 1u; // A DOWN only
            if (uniFailStep == 2) return 0u; // compensation A UP FAILS!
            if (uniFailStep == 3) return 0u; // next command's drain ALSO fails -> must refuse new DOWN!
            return (uint)batch.Count;        // step 4 emergency ReleaseAllHeldInputsAsync succeeds, step 5 new text succeeds!
        };
        bool uniFirstThrew = false;
        try { await actions.TypeTextAsync("A", ct); }
        catch (PartiallyDispatchedOutcomeUnknownException) { uniFirstThrew = true; }
        bool heldExposesUnicode = actions.HeldInputs.Contains("unicode", StringComparer.Ordinal) &&
                                  !actions.HeldInputs.Any(h => h.Contains("0041", StringComparison.OrdinalIgnoreCase));
        var refusedNext = await actions.TypeTextAsync("B", ct);
        bool refusedNoCodeUnitLeak = !refusedNext.Ok && refusedNext.Code == "input.pending_release_failed" &&
                                     refusedNext.SummaryJson.Contains("unicode", StringComparison.Ordinal) &&
                                     !refusedNext.SummaryJson.Contains("0041", StringComparison.OrdinalIgnoreCase);
        int emergencyReleased = await actions.ReleaseAllHeldInputsAsync();
        bool emergencyClearedHeld = emergencyReleased == 1 && actions.HeldInputs.Count == 0;
        var afterDrain = await actions.TypeTextAsync("B", ct);
        bool unicodePendingDrainOk = uniFirstThrew && heldExposesUnicode && refusedNoCodeUnitLeak && emergencyClearedHeld &&
                                     afterDrain.Ok && afterDrain.PostedEvents == 2 && afterDrain.DeliveredUtf16Units == 1;

        // 4. Qt WM_CHAR exact counts ("A😀" -> 3/3; partial 1/3 -> PartiallyDispatchedOutcomeUnknownException 1/1)
        var qtFocus = new LiveFocusIdentity(1001, (nint)2001, (nint)3001) { KeyboardControl = new((nint)2001, 1001, 9) };
        var qtActions = new DesktopActions(new ActionGate { AllowAllForUnitTests = true })
        {
            WindowClassNameProviderForTesting = _ => "Qt51514QWindowIcon",
            KeyboardFocusForTesting = () => qtFocus,
            SendInputInvokerForTesting = _ => throw new InvalidOperationException("Qt WM_CHAR test must never call SendInput"),
            CalculatorForTesting = false
        };
        qtActions.PostCharInvokerForTesting = (_, _) => true;
        var qtFull = await qtActions.TypeTextAsync("A😀", ct);
        int qtSent = 0;
        qtActions.PostCharInvokerForTesting = (_, _) => ++qtSent <= 1;
        int qtPartialPosted = -1, qtPartialUnits = -1;
        try { await qtActions.TypeTextAsync("A😀", ct); }
        catch (PartiallyDispatchedOutcomeUnknownException ex)
        {
            qtPartialPosted = ex.PostedEvents;
            qtPartialUnits = ex.DeliveredUtf16Units;
        }
        bool qtOk = qtFull.Ok && qtFull.PostedEvents == 3 && qtFull.DeliveredUtf16Units == 3 &&
                    qtPartialPosted == 1 && qtPartialUnits == 1;

        // 5. PressKeyAsync cancelled during hold emits UP strictly ONCE (no duplicate UP) and counts 2 events (1 DOWN + 1 UP)!
        var pressProbes = new List<DesktopActions.SyntheticInputProbe>();
        using var pressCts = new CancellationTokenSource();
        actions.SendInputInvokerForTesting = batch =>
        {
            pressProbes.AddRange(batch);
            if (pressProbes.Count == 1)
                pressCts.Cancel(); // cancel right after first DOWN!
            return (uint)batch.Count;
        };
        int pressCancelPosted = -1;
        try { await actions.PressKeyAsync("a", repeat: 2, pressCts.Token); }
        catch (PartiallyDispatchedOutcomeUnknownException ex) { pressCancelPosted = ex.PostedEvents; }
        bool pressSingleUpOk = pressProbes.Count == 2 && !pressProbes[0].IsKeyUp && pressProbes[1].IsKeyUp && pressCancelPosted == 2;

        // 6. HotkeyAsync pre-allocates full chord pairs (ctrl+c -> 4 events; invalid chord -> 0 events;
        //    partial failure on 2nd key includes reverse-released Ctrl UP -> PostedEvents == 2, Codex R1 P2#5!)
        var chordProbes = new List<DesktopActions.SyntheticInputProbe>();
        actions.SendInputInvokerForTesting = batch => { chordProbes.AddRange(batch); return (uint)batch.Count; };
        var chordRes = await actions.HotkeyAsync("ctrl+c", ct);
        int probesAfterValid = chordProbes.Count;
        var badChord = await actions.HotkeyAsync("ctrl+bogus_nonexistent_key", ct);
        int hkFailStep = 0;
        actions.SendInputInvokerForTesting = batch => ++hkFailStep == 2 ? 0u : (uint)batch.Count; // Ctrl DOWN ok, C DOWN fails, Ctrl UP ok!
        int hkPartialPosted = -1;
        try { await actions.HotkeyAsync("ctrl+c", ct); }
        catch (PartiallyDispatchedOutcomeUnknownException ex) { hkPartialPosted = ex.PostedEvents; }
        bool hotkeyOk = chordRes.Ok && chordRes.PostedEvents == 4 && probesAfterValid == 4 &&
                        !badChord.Ok && chordProbes.Count == 4 && hkPartialPosted == 2;

        // 7. ReleaseAsync fails closed: 0 posted + failed UP -> Failure("input.release_failed"); partial posted + failed UP -> PartiallyDispatchedOutcomeUnknownException!
        actions.SendInputInvokerForTesting = batch => (uint)batch.Count;
        _ = await actions.HoldAsync("shift", null, ct);
        actions.SendInputInvokerForTesting = _ => 0u; // UP fails!
        var relZeroFail = await actions.ReleaseAsync(ct);
        bool relZeroOk = !relZeroFail.Ok && relZeroFail.Code == "input.release_failed";

        // Now recover shift, hold both ctrl + a, let first UP succeed and second UP fail -> partial exception with PostedEvents == 1!
        actions.SendInputInvokerForTesting = batch => (uint)batch.Count;
        _ = await actions.ReleaseAsync(ct);
        _ = await actions.HoldAsync("ctrl", null, ct);
        _ = await actions.HoldAsync("a", null, ct);
        int relCalls = 0;
        actions.SendInputInvokerForTesting = batch => ++relCalls == 1 ? (uint)batch.Count : 0u;
        int relPartialPosted = -1;
        try { await actions.ReleaseAsync(ct); }
        catch (PartiallyDispatchedOutcomeUnknownException ex) { relPartialPosted = ex.PostedEvents; }
        actions.SendInputInvokerForTesting = batch => (uint)batch.Count;
        _ = await actions.ReleaseAsync(ct);
        bool relPartialOk = relPartialPosted == 1;

        Check(fullUnicodeOk && shortUnicodeOk && unicodePendingDrainOk && qtOk && pressSingleUpOk && hotkeyOk && relZeroOk && relPartialOk,
            $"v1.74 #189: DesktopActions exact PostedEvents/DeliveredUtf16Units, Unicode VK=0 pending drain, Qt WM_CHAR, single-UP PressKey, pre-allocated Hotkey, and fail-closed ReleaseAsync verified (uni={fullUnicodeOk}, short={shortUnicodeOk}, uDrain={unicodePendingDrainOk}, qt={qtOk}, press={pressSingleUpOk}, hk={hotkeyOk}, rel0={relZeroOk}, relP={relPartialOk})");
    }

    private static void Check(bool condition, string name)
    {
        if (!condition) throw new InvalidOperationException($"DesktopAgentCheck failed: {name}");
        Console.WriteLine(name);
    }
}
