using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Threading;
using Skydive.Core;
using Skydive.Windows;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        if (args is ["--sample-window"]) return ShowSample();
        if (args is ["--scroll-offline"])
        {
            ScrollChecks.RunAsync().GetAwaiter().GetResult();
            return 0;
        }
        if (args is not ["--interactive"] and not ["--interactive", "--capture-sample"] and not ["--voice-ui"] and not ["--desktop-agent"])
        {
            Console.Error.WriteLine("Use --scroll-offline, --voice-ui, --desktop-agent or --interactive [--capture-sample].");
            return 2;
        }
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        app.Startup += async (_, _) =>
        {
            try
            {
                if (args is ["--voice-ui"])
                {
                    using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                    await AssistantChecks.RunAsync(null, limit.Token);
                }
                else if (args is ["--desktop-agent"])
                {
                    using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(45));
                    await DesktopAgentChecks.RunAsync(limit.Token);
                }
                else
                {
                    await CheckHudAsync();
                    await ExerciseLookupAsync(app, args.Length == 2);
                    await CheckExternalWindowAsync(capture: args.Length == 2);
                }
                app.Shutdown(0);
            }
            catch (Exception error)
            {
                Console.Error.WriteLine(error);
                app.Shutdown(1);
            }
        };
        return app.Run();
    }

    private static async Task CheckHudAsync()
    {
        var hud = new HudWindow();
        hud.Show();
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        // The HWND includes transparent shadow padding; only the visible capsule is the compact control.
        Check(hud.Topmost && hud.Bar.IsVisible && hud.Bar.ActualWidth is > 0 and < 260 && hud.Bar.ActualHeight is > 0 and < 100 &&
              ActionGate.IsInteractiveOwnWindow(new WindowInteropHelper(hud).Handle) &&
              !hud.Editor.IsVisible && !hud.Card.IsVisible && !hud.Panel.IsVisible,
            "Startup shows only a compact interactive floating bar");
        double center = hud.Left + hud.ActualWidth / 2;
        hud.ComposeButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        hud.Draft.AppendText("draft");
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Check(hud.Editor.IsVisible && hud.SendButton.IsVisible && hud.Panel.Assistant.Question.Text == "draft" &&
              Math.Abs(hud.Left + hud.ActualWidth / 2 - center) < 1,
            "HUD expands around the same center and shares the editable draft");
        hud.OpenPanel(attach: true);
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        var assistant = hud.Panel.Assistant;
        Check(!hud.IsVisible && hud.Panel.IsVisible && assistant.AttachmentPicker.IsExpanded &&
              assistant.Picture.Source == null && assistant.ConfirmPicture.IsChecked == false,
            "Opening attachment tools neither captures nor approves an image");
        assistant.Question.Text = "edited";
        hud.Panel.ReturnButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Check(hud.IsVisible && !hud.Panel.IsVisible && hud.Draft.Text == "edited" &&
              !assistant.AttachmentPicker.IsExpanded, "Return keeps edits, not attachment state");
        hud.OpenPanel(locate: true);
        Check(hud.Panel.Pages.SelectedIndex == 1, "Local lookup remains available from the HUD");
        var panel = hud.Panel;
        panel.RehearsalTab.IsSelected = true;
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        panel.PlanScript.Text = @"text C:\new\tools  🚀" + Environment.NewLine + "press return";
        panel.PlanStart.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        panel.PlanNext.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Check(panel.PlanOutput.Text.Contains(@"C:\new\tools  🚀") && !panel.PlanNext.IsEnabled &&
              panel.PlanConfirm.IsEnabled && assistant.Question.Text == "edited",
            "Local text stays out of chat and requires separate return confirmation");
        panel.PlanConfirm.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Check(!panel.PlanConfirm.IsEnabled && panel.PlanStart.IsEnabled, "Confirmation is consumed");
        panel.PlanScript.Text = "move 1 2\nhold left\nmove 3 4\nrelease";
        panel.PlanStart.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        panel.PlanNext.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        panel.PlanNext.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Check(panel.PlanStatus.Text.Contains("按住"), "Hold is simulated in the rehearsal tab");
        panel.Pages.SelectedIndex = 0;
        Check(panel.PlanStatus.Text.Contains("释放") && panel.PlanOutput.Text.Length == 0 &&
              !panel.PlanNext.IsEnabled && !panel.PlanConfirm.IsEnabled && assistant.Picture.Source == null,
            "Leaving rehearsal releases the synthetic button and revokes the plan");
        bool closed = false;
        hud.Closed += (_, _) => closed = true;
        hud.Panel.Close();
        Check(closed && !Application.Current.Windows.Cast<Window>().Contains(hud),
            "Closing the full panel also closes the HUD");

        Check(Microphone.DeviceError(unchecked((int)0x80070490)).Message.Contains("找不到默认麦克风") &&
              Microphone.DeviceError(unchecked((int)0x80070005)).Message.Contains("拒绝访问") &&
              Microphone.DeviceError(unchecked((int)0x88890008)).Message.Contains("音频格式"),
            "Missing endpoint, access denial and unsupported format have distinct actions");
    }

    private static async Task ExerciseLookupAsync(Application app, bool checkCapture)
    {
        var main = new MainWindow();
        main.Show();
        Check(main.Pages.SelectedIndex == 0 && main.Assistant.Picture.Source == null, "Chat starts without a screenshot");
        main.Pages.SelectedIndex = 1;
        Check(main.Targets.Items.Count == 0 && main.AllowOcr.IsChecked == false, "No selection or capture on launch");
        main.PracticeButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        var fixture = app.Windows.OfType<PracticeWindow>().Single();
        var target = (WindowTarget)main.Targets.SelectedItem;
        Check(WindowAccess.ExternalWindow(target.Handle) is null, "The normal window list excludes our own process");
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var frame = await WindowAccess.ActivateAsync(target, limit.Token, Console.WriteLine);
        Check(WindowAccess.Current(target with { Started = target.Started - 1 }) is null,
            "A reused process identity is rejected");
        Check((frame with { Dpi = frame.Dpi + 1 }) != WindowAccess.Current(target), "DPI is bound to the frame");
        var ambiguous = await WindowLocator.FindAsync(frame, "设置", false, limit.Token);
        Check(ambiguous.Match.Kind == MatchKind.Ambiguous, "Duplicate names do not select an arbitrary control");
        var day = await WindowLocator.FindAsync(frame, "21", false, limit.Token);
        Check(day.Match.Kind == MatchKind.Found && ContainsCenter(day.Match.Bounds, fixture.Day), "Exact day, not time");
        var secret = await WindowLocator.FindAsync(frame, "保护字段", false, limit.Token);
        Check(secret.Match.Kind == MatchKind.NotFound, "Password field is not a localization candidate");
        try
        {
            await WindowLocator.FindAsync(frame, "missing", true, limit.Token);
            throw new InvalidOperationException("OCR was not blocked on a protected form");
        }
        catch (LocatorException error) when (error.Message.Contains("敏感"))
        {
            Console.WriteLine("Protected form rejected before capture");
        }
        if (checkCapture)
        {
            try
            {
                await WindowLocator.PreviewAsync(frame, limit.Token);
                throw new InvalidOperationException("Protected form was made available for sharing");
            }
            catch (LocatorException error) when (error.Message.Contains("无法分享"))
            {
                Console.WriteLine("Protected sample cannot become a chat attachment");
            }
        }

        await main.LocateAsync().WaitAsync(limit.Token);
        if (!main.Status.Text.Contains("定位完成") || app.Windows.OfType<HighlightWindow>().Any())
            throw new InvalidOperationException($"Unexpected highlight termination: {main.Status.Text} " +
                $"(original frame current: {WindowAccess.Current(target) == frame})");
        Console.WriteLine("Highlight expires without drawing over its own target");
        var pending = main.LocateAsync();
        while (!pending.IsCompleted && !app.Windows.OfType<HighlightWindow>().Any())
            await Task.Delay(30, limit.Token);
        var highlight = app.Windows.OfType<HighlightWindow>().SingleOrDefault()
            ?? throw new InvalidOperationException("Missing highlight: " + main.Status.Text);
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Check(WindowAccess.Current(target) == frame, "Overlay does not steal focus");
        var origin = highlight.PointToScreen(new Point(0, 0));
        var corner = highlight.PointToScreen(new Point(highlight.ActualWidth, highlight.ActualHeight));
        Check(PixelRect.TryEnclose(origin.X, origin.Y, corner.X, corner.Y, out var box)
            && ContainsCenter(box, fixture.RightSetting) && !ContainsCenter(box, fixture.LeftSetting),
            "Overlay covers only the right match");
        fixture.Left -= 16;
        await pending.WaitAsync(TimeSpan.FromSeconds(1));
        Check(!highlight.IsVisible && WindowAccess.Current(target) != frame, "Moving the target invalidates the frame");

        var sameTitle = new PracticeWindow();
        sameTitle.Show();
        var secondTarget = WindowAccess.Practice(new WindowInteropHelper(sameTitle).Handle);
        await WindowAccess.ActivateAsync(secondTarget, limit.Token, Console.WriteLine);
        Check(WindowAccess.Current(target) is null, "A window with the same caption cannot take over a grant");
        sameTitle.Close();

        var cancelled = main.LocateAsync();
        main.ClearButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await cancelled.WaitAsync(TimeSpan.FromSeconds(1));
        Check(main.Targets.Items.Count == 0 && main.Query.Text == "" && !app.Windows.OfType<HighlightWindow>().Any(),
            "Revocation drops the pending result");
        main.Close();
    }

    private static bool ContainsCenter(PixelRect box, FrameworkElement control)
    {
        var center = control.PointToScreen(new Point(control.ActualWidth / 2, control.ActualHeight / 2));
        return center.X >= box.Left && center.X < box.Right && center.Y >= box.Top && center.Y < box.Bottom;
    }

    private static int ShowSample()
    {
        var app = new Application();
        var list = new ListBox { ItemsSource = Enumerable.Range(1, 40).Select(n => $"Row {n}"), Margin = new Thickness(16) };
        var button = new Button { Content = "Synthetic sample", FontSize = 22, Margin = new Thickness(30) };
        DockPanel.SetDock(button, Dock.Top);
        var sample = new Window
        {
            Title = "Skydive WGC fixture", Width = 350, Height = 360,
            Content = new DockPanel { Children = { button, list } }
        };
        sample.ContentRendered += (_, _) =>
        {
            ((ListBoxItem)list.ItemContainerGenerator.ContainerFromIndex(2)).Focus();
            Console.WriteLine(new WindowInteropHelper(sample).Handle);
            list.AddHandler(ScrollViewer.ScrollChangedEvent, new ScrollChangedEventHandler((_, e) =>
            {
                if (e.VerticalChange != 0) Console.WriteLine(e.VerticalChange > 0 ? "down" : "up");
            }));
        };
        var expiry = new DispatcherTimer { Interval = TimeSpan.FromSeconds(30) };
        expiry.Tick += (_, _) => sample.Close();
        expiry.Start();
        return app.Run(sample);
    }

    private static async Task CheckExternalWindowAsync(bool capture)
    {
        var executable = Path.ChangeExtension(typeof(Program).Assembly.Location, ".exe");
        using var process = Process.Start(new ProcessStartInfo(executable, "--sample-window")
        {
            UseShellExecute = false, RedirectStandardOutput = true, CreateNoWindow = true
        }) ?? throw new InvalidOperationException("Could not start test window");
        try
        {
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(25));
            string? line = await process.StandardOutput.ReadLineAsync(limit.Token);
            if (!nint.TryParse(line, out var handle) || WindowAccess.ExternalWindow(handle) is not { } target ||
                target.ProcessId != process.Id || target.Title != "Skydive WGC fixture")
                throw new InvalidOperationException("The test window's identity was not confirmed");

            var frame = await WindowAccess.ActivateAsync(target, limit.Token, Console.WriteLine);
            var result = await WindowLocator.FindAsync(frame, "Synthetic sample", false, limit.Token);
            Check(result.Match.Kind == MatchKind.Found && WindowAccess.IsUncovered(frame, result.Match.Bounds),
                "Located the button in a different process without enumerating other apps");
            await AssistantChecks.CheckScrollAsync(target, process.StandardOutput, limit.Token);
            await AssistantChecks.RunAsync(capture ? frame : null, limit.Token);
        }
        finally
        {
            if (!process.HasExited) process.CloseMainWindow();
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(16));
        }
    }

    private static void Check(bool passed, string description)
    {
        if (!passed) throw new InvalidOperationException(description);
        Console.WriteLine(description);
    }
}
