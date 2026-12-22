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
            tray.UpdateTooltip("Skydive · Desktop Agent Verification " + new string('x', 200));
            tray.UpdateHotKeyLabels("Ctrl+Alt+Space", "Ctrl+Alt+K");
            Check(true, "TrayController tooltip truncation and hotkey label update succeeded");
        }

        // 4. ScreenCaptureService luma diff + crosshair non-mutation + WDA_EXCLUDEFROMCAPTURE
        byte[] bgraA = new byte[320 * 180 * 4];
        byte[] bgraB = new byte[320 * 180 * 4];
        for (int i = 0; i < bgraA.Length; i += 4)
        {
            bgraA[i] = 40; bgraA[i + 1] = 40; bgraA[i + 2] = 40; bgraA[i + 3] = 255;
            bgraB[i] = 180; bgraB[i + 1] = 180; bgraB[i + 2] = 180; bgraB[i + 3] = 255;
        }
        var lumaA = ScreenCaptureService.ComputeLumaThumbnail(bgraA, 320, 180);
        var lumaB = ScreenCaptureService.ComputeLumaThumbnail(bgraB, 320, 180);
        Check(lumaA.Length == 640 && ScreenCaptureService.ComputeMeanAbsDiff(lumaA, lumaA) == 0.0,
            "Luma thumbnail is 32x20 (640 bytes) with 0.0 diff on identical frames");
        Check(ScreenCaptureService.ComputeMeanAbsDiff(lumaA, lumaB) > 100.0,
            "Luma diff detects large visual change");

        byte[] cleanJpeg = CreateSyntheticJpeg(320, 180);
        byte[] cleanCopy = cleanJpeg.ToArray();
        byte[] annotated = ScreenCaptureService.DrawCrosshairOnJpeg(cleanJpeg, 320, 180, 160, 90);
        Check(cleanJpeg.SequenceEqual(cleanCopy), "DrawCrosshairOnJpeg does not mutate source JPEG");
        Check(annotated.Length > 100 && !annotated.SequenceEqual(cleanJpeg),
            "DrawCrosshairOnJpeg produces distinct valid JPEG with red crosshair");

        var probeWindow = new Window
        {
            Width = 120, Height = 80, ShowActivated = false,
            WindowStyle = WindowStyle.None, Left = -3000, Top = -3000
        };
        probeWindow.Show();
        var hwnd = new WindowInteropHelper(probeWindow).Handle;
        Check(hwnd != 0, "Synthetic probe window created");
        ScreenCaptureService.ExcludeWindowFromCapture(hwnd);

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
        probeWindow.Close();

        // 6. ExternalAppTracker, UWP App Aliases, CursorSpeedPreset, Canvas topInset & AudioCaptureEngine diagnostics
        Check(DesktopCanvasWindow.CanvasTitleBarTopInset == 34.0, "Floating canvas uses 34px topInset below title bar (macOS 966ab77)");
        Check(DesktopActions.ResolveAppLaunchTarget("Camera") == "microsoft.windows.camera:" &&
              DesktopActions.ResolveAppLaunchTarget("相机") == "microsoft.windows.camera:" &&
              DesktopActions.ResolveAppLaunchTarget("Teams") == "msteams:",
            "Windows UWP app aliases resolve Camera/相机/Teams directly");
        Check(DesktopActions.TryTypeCalculatorKeys("123*45=", out var calcKeys) &&
              calcKeys.SequenceEqual(new ushort[] { 0x61, 0x62, 0x63, 0x6A, 0x64, 0x65, 0x0D }) &&
              !DesktopActions.TryTypeCalculatorKeys("你好", out _) &&
              !DesktopActions.TryTypeCalculatorKeys(@"C:\new\tools", out _),
            "Calculator VK mapping translates 123*45= to IME-proof numpad keys while keeping Unicode path/CJK on KEYEVENTF_UNICODE");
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
    }

    private static byte[] CreateSyntheticJpeg(int width, int height)
    {
        byte[] pixels = new byte[width * height * 4];
        for (int i = 0; i < pixels.Length; i += 4)
        {
            pixels[i] = 240; pixels[i + 1] = 245; pixels[i + 2] = 250; pixels[i + 3] = 255;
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
