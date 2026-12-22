using System.ComponentModel;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Threading;
using Microsoft.Win32;
using Skydive.Core;

namespace Skydive.Windows;

public partial class MainWindow : Window
{
    private static readonly ScreenshotMap Sample = new(960, 720, -1920, -240, 1920, 1080);
    private readonly DispatcherTimer _watch = new() { Interval = TimeSpan.FromMilliseconds(100) };
    private PracticeWindow? _practice;
    private CancellationTokenSource? _grant;
    private WindowFrame? _frame;
    private HighlightWindow? _highlight;
    private PixelRect? _marked;
    private InputRehearsal? _plan;
    private long _sampleId;

    internal AssistantPane Assistant { get; }

    public MainWindow() : this(new AssistantPane()) { }

    internal MainWindow(AssistantPane assistant)
    {
        Assistant = assistant;
        InitializeComponent();
        AssistantTab.Content = assistant;
        PlanScript.Text = "move 120,90 2\r\nclick\r\nclick\r\nmove 180 160\r\nhold left\r\n" +
                          "move +80,+40\r\nrelease\r\ntext C:\\new\\tools  你好 🚀\r\npress return";
        PlanScript.TextChanged += (_, _) => InvalidatePlan();
        Deactivated += (_, _) => InvalidatePlan();
        Closed += (_, _) => InvalidatePlan();
        Height = Math.Clamp(SystemParameters.WorkArea.Height - 20, MinHeight, Height);
        if (!WindowOcr.HasPackageIdentity)
        {
            AllowOcr.IsEnabled = false;
            OcrLabel.Text = "当前仅使用 UI Automation。系统 OCR 需要 MSIX 包身份。";
        }
        _watch.Tick += CheckTarget;
        SourceInitialized += (_, _) => HwndSource.FromHwnd(new WindowInteropHelper(this).Handle)?.AddHook(WindowMessage);
        StateChanged += (_, _) =>
        {
            if (WindowState == WindowState.Minimized) Assistant.StopVoice();
        };
        SystemEvents.SessionSwitch += OnSessionSwitch;
        Closed += (_, _) =>
        {
            SystemEvents.SessionSwitch -= OnSessionSwitch;
            Stop("已关闭。");
            Assistant.Dispose();
        };
        FrameInfo.Text =
            $"截图 {Sample.ImageWidth} × {Sample.ImageHeight} → 桌面区域 {Sample.DesktopWidth} × {Sample.DesktopHeight}\n" +
            $"左上角 ({Sample.DesktopLeft}, {Sample.DesktopTop})，横向 {(double)Sample.DesktopWidth / Sample.ImageWidth:0.##} 倍，纵向 {(double)Sample.DesktopHeight / Sample.ImageHeight:0.##} 倍";
        XInput.TextChanged += (_, _) => UpdateResult();
        YInput.TextChanged += (_, _) => UpdateResult();
        UpdateResult();
    }

    private void OnSessionSwitch(object sender, SessionSwitchEventArgs e)
    {
        if (e.Reason is SessionSwitchReason.SessionLock or SessionSwitchReason.SessionLogoff
            or SessionSwitchReason.ConsoleDisconnect or SessionSwitchReason.RemoteDisconnect)
            Dispatcher.InvokeAsync(() =>
            {
                InvalidatePlan();
                Assistant.StopVoice();
            }, DispatcherPriority.Send);
    }

    internal void HideTools()
    {
        Assistant.LeavePage();
        ClearSelection();
        _practice?.Close();
        Pages.SelectedIndex = 0;
        Assistant.AttachmentPicker.IsExpanded = false;
        Hide();
    }

    private void PageChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded || e.OriginalSource != Pages) return;
        if (Pages.SelectedIndex != 0) Assistant.LeavePage();
        if (Pages.SelectedIndex != 1 && _grant != null) Stop("已切换页面，本次定位已停止。");
        if (!RehearsalTab.IsSelected) InvalidatePlan();
    }

    private RehearsalFrame? CurrentSample() =>
        IsActive && IsVisible && RehearsalTab.IsSelected && WindowState != WindowState.Minimized
            ? new RehearsalFrame(new WindowInteropHelper(this).Handle, _sampleId, Sample.ImageWidth, Sample.ImageHeight)
            : null;

    private void StartPlan(object sender, RoutedEventArgs e)
    {
        InvalidatePlan();
        PlanOutput.Clear();
        _sampleId++;
        if (CurrentSample() is not { } sample)
        {
            PlanStatus.Text = "请先切回离线演练页面。";
            return;
        }
        try
        {
            _plan = new InputRehearsal(sample, PlanScript.Text);
            PlanStart.IsEnabled = false;
            PlanNext.IsEnabled = true;
            PlanStatus.Text = "检查通过。点“下一步”模拟一条指令，不会向桌面输入。";
        }
        catch (AssistantException error)
        {
            PlanStatus.Text = error.Message;
        }
    }

    private void AdvancePlan(object sender, RoutedEventArgs e)
    {
        if (_plan is not { } plan) return;
        try
        {
            string label = plan.Advance(CurrentSample(), sender == PlanConfirm);
            PlanOutput.AppendText(label + Environment.NewLine);
            PlanOutput.ScrollToEnd();
            PlanStart.IsEnabled = plan.Finished;
            PlanNext.IsEnabled = !plan.Finished && !plan.NeedsConfirmation;
            PlanConfirm.IsEnabled = plan.NeedsConfirmation;
            PlanStatus.Text = plan.Finished ? "演练结束，未操作桌面。" :
                plan.NeedsConfirmation ? "下一步是回车，请单独确认或停止演练。" :
                plan.HoldingLeft ? "模拟按住左键，停止时会自动释放。" : "仅模拟 · 点“下一步”继续。";
        }
        catch (AssistantException error)
        {
            InvalidatePlan();
            PlanStatus.Text = error.Message;
        }
    }

    private void StopPlan(object sender, RoutedEventArgs e) => InvalidatePlan();

    private void InvalidatePlan()
    {
        if (_plan is null) return;
        bool released = _plan.Stop();
        _plan = null;
        PlanOutput.Clear();
        PlanNext.IsEnabled = PlanConfirm.IsEnabled = false;
        PlanStart.IsEnabled = true;
        PlanStatus.Text = released ? "演练已停止，已模拟释放左键。" : "演练已结束，请重新检查计划。";
    }

    private void ListTargets(object sender, RoutedEventArgs e)
    {
        Targets.ItemsSource = null;
        try
        {
            var targets = WindowAccess.ListWindows();
            Targets.ItemsSource = targets;
            Status.Text = targets.Count == 0
                ? "未找到可用的窗口。请打开普通应用，或使用练习窗口。"
                : $"列出 {targets.Count} 个窗口。已过滤最小化、受限及无法确认身份的窗口。";
            Targets.IsDropDownOpen = targets.Count > 0;
        }
        catch (Win32Exception error)
        {
            Status.Text = $"无法列出窗口（Windows 错误 {error.NativeErrorCode}）。";
        }
    }

    private void OpenPractice(object sender, RoutedEventArgs e)
    {
        if (_practice is null)
        {
            _practice = new PracticeWindow { Owner = this };
            _practice.Closed += (_, _) =>
            {
                _practice = null;
                if (Targets.SelectedItem is WindowTarget target && target.ProcessId == Environment.ProcessId)
                {
                    Stop("练习窗口已关闭。");
                    Targets.ItemsSource = null;
                }
            };
            _practice.Show();
        }
        _practice.WindowState = WindowState.Normal;
        try
        {
            Targets.ItemsSource = new[] { WindowAccess.Practice(new WindowInteropHelper(_practice).Handle) };
            Targets.SelectedIndex = 0;
            Query.Text = "高亮右侧的设置";
            Status.Text = "点击“允许本次定位并高亮”，试试能否找到右边的按钮。";
        }
        catch (LocatorException error)
        {
            Status.Text = error.Message;
        }
    }

    private void TargetChanged(object sender, SelectionChangedEventArgs e)
    {
        AllowOcr.IsChecked = false;
        if (Targets.SelectedItem is WindowTarget)
            Status.Text = "已选择目标，尚未读取控件。请确认目标和控件名称。";
    }

    private async void Locate(object sender, RoutedEventArgs e) => await LocateAsync();

    internal async Task LocateAsync()
    {
        if (_grant != null) return;
        if (Targets.SelectedItem is not WindowTarget target || string.IsNullOrWhiteSpace(Query.Text))
        {
            Status.Text = "请先选择一个窗口并输入控件名称。";
            return;
        }

        using var grant = new CancellationTokenSource();
        _grant = grant;
        bool allowOcr = AllowOcr.IsChecked == true;
        AllowOcr.IsChecked = false;
        Options.IsEnabled = LocateButton.IsEnabled = false;
        Status.Text = "正在核对所选窗口并查找可见控件…";
        try
        {
            var frame = await WindowAccess.ActivateAsync(target, grant.Token, message => Status.Text = message);
            grant.Token.ThrowIfCancellationRequested();
            _frame = frame;
            _watch.Start();
            var result = await WindowLocator.FindAsync(frame, Query.Text, allowOcr, grant.Token);
            frame.RequireCurrent(grant.Token);
            if (result.Match.Kind != MatchKind.Found)
            {
                Status.Text = result.Match.Kind switch
                {
                    MatchKind.Ambiguous => "发现多个同名目标，未高亮。请指定左侧、右侧、上方或下方。",
                    MatchKind.InvalidQuery => "请在方位后面输入完整的控件名称。",
                    _ => $"{result.Source} 没有找到完全匹配的可见控件。请核对名称或切换窗口。"
                };
                return;
            }

            var bounds = result.Match.Bounds;
            if (!WindowAccess.IsUncovered(frame, bounds))
                throw new LocatorException("目标被遮挡或超出窗口，未显示高亮。");

            _marked = bounds;
            _highlight = new HighlightWindow();
            _highlight.ShowAt(bounds);
            Status.Text = $"{result.Source} 已定位，蓝框显示 3 秒。切换或移动窗口会立即取消。";
            await Task.Delay(TimeSpan.FromSeconds(3), grant.Token);
            grant.Token.ThrowIfCancellationRequested();
            Status.Text = $"{result.Source} 定位完成。高亮已清除，本次授权已结束。";
        }
        catch (OperationCanceledException) when (grant.IsCancellationRequested)
        {
            // Stop has already reported the reason and revoked this particular grant.
        }
        catch (LocatorException error)
        {
            if (!grant.IsCancellationRequested) Status.Text = error.Message;
        }
        catch (Exception error) when (error is ElementNotAvailableException or COMException or Win32Exception
            or UnauthorizedAccessException or InvalidOperationException or ArgumentException or NotSupportedException)
        {
            if (!grant.IsCancellationRequested)
                Status.Text = $"无法完成定位，请检查目标状态和系统权限（0x{error.HResult:X8}）。";
        }
        finally
        {
            if (_grant == grant) Stop(Status.Text);
        }
    }

    private void CheckTarget(object? sender, EventArgs e)
    {
        if (_frame is not { } frame) return;
        if (WindowAccess.Current(frame.Target) != frame)
            Stop("目标失焦、移动或不再可用，本次定位已停止。");
        else if (_marked is { } box && !WindowAccess.IsUncovered(frame, box))
            Stop("目标控件被遮挡，本次定位已停止。");
    }

    private nint WindowMessage(nint hwnd, int message, nint wParam, nint lParam, ref bool handled)
    {
        const int displayChange = 0x007E, endSession = 0x0016, powerBroadcast = 0x0218, suspend = 4;
        if (message == displayChange || message == endSession || (message == powerBroadcast && wParam == suspend))
        {
            if (_grant != null) Stop("显示设置或系统会话已变化，本次定位已停止。");
            InvalidatePlan();
            Assistant.LeavePage();
        }
        return 0;
    }

    private void Clear(object sender, RoutedEventArgs e) => ClearSelection();

    private void ClearSelection()
    {
        Stop("已停止并清除窗口选择和查询。");
        Targets.ItemsSource = null;
        Query.Clear();
        AllowOcr.IsChecked = false;
    }

    private void Stop(string message)
    {
        var previous = _grant;
        _grant = null;
        _watch.Stop();
        _frame = null;
        _marked = null;
        previous?.Cancel();
        _highlight?.Close();
        _highlight = null;
        Options.IsEnabled = LocateButton.IsEnabled = true;
        Status.Text = message;
    }

    private void UpdateResult()
    {
        if (!double.TryParse(XInput.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out double x) ||
            !double.TryParse(YInput.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out double y) ||
            !double.IsFinite(x) || !double.IsFinite(y))
        {
            Result.Text = "请输入有限数字，小数点请用英文句点。";
            return;
        }

        Result.Text = Sample.TryMap(x, y, out var pixel)
            ? $"({pixel.X}, {pixel.Y})"
            : $"超出截图范围：0 ≤ X < {Sample.ImageWidth}，0 ≤ Y < {Sample.ImageHeight}。";
    }
}
