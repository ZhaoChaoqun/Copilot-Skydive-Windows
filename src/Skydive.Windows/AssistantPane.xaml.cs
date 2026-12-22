using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Skydive.Core;

namespace Skydive.Windows;

public partial class AssistantPane : UserControl, IDisposable
{
    internal delegate Task<string> Listen(AzureConnection connection, IProgress<VoiceUpdate> progress,
        CancellationToken cancellation);

    private readonly AzureResponses _service;
    private readonly Listen _listen;
    private readonly ObservableCollection<TextExchange> _history = [];
    private readonly DispatcherTimer _watch = new() { Interval = TimeSpan.FromMilliseconds(100) };
    private readonly DispatcherTimer _expiry = new() { Interval = TimeSpan.FromMinutes(2) };
    private AzureConnection? _connection;
    private CancellationTokenSource? _operation;
    private VoiceConsent? _consent;
    private VoiceScrollSession? _voiceControl;
    private long _frameId;
    internal bool VoiceActive { get; private set; }
    private WindowImage? _queued;
    private WindowFrame? _capturing;
    private Window? _detail;

    internal event Action<string>? HudMessage;

    public AssistantPane() : this(new AzureResponses()) { }

    internal AssistantPane(AzureResponses service, AzureConnection? connection = null, Listen? listen = null)
    {
        _service = service;
        _connection = connection;
        _listen = listen ?? Microphone.ListenAsync;
        InitializeComponent();
        History.ItemsSource = _history;
        Destination.Text = $"{AzureConnection.Resource} · {AzureConnection.ChatModel} · Entra ID";
        VoiceButton.ToolTip = "语音片段发给 MAI，终稿自动发给 Terra。再次点击停止并撤销窗口权限。";
        _watch.Tick += (_, _) =>
        {
            if (_capturing is { } frame && (WindowAccess.Current(frame.Target) != frame || _voiceControl?.UserTookOver == true))
            {
                Cancel("窗口变化、失焦或用户已接管，操作已停止，授权已撤销。");
                HudMessage?.Invoke(Status.Text);
            }
        };
        _expiry.Tick += (_, _) =>
        {
            ClearPicture();
            if (_operation == null) Status.Text = "图片预览已过期。如需分享，请重新截取。";
        };
    }

    private AzureConnection Connection => _connection ??= AzureCliSignIn.Connect();

    private async void Login(object sender, RoutedEventArgs e)
    {
        ResetConversation();
        _connection = null;
        using var run = Begin("请在 Azure CLI 登录窗口选择工作账号…");
        try
        {
            await AzureCliSignIn.LoginAsync(run.Token);
            if (_operation == run) Status.Text = "Azure CLI 已登录，可以打字或开启语音对话。";
        }
        catch (OperationCanceledException) when (run.IsCancellationRequested) { }
        catch (AssistantException error)
        {
            if (_operation == run) Status.Text = error.Message;
        }
        finally
        {
            if (_operation == run) End();
        }
    }

    private void ListWindows(object sender, RoutedEventArgs e)
    {
        ClearPicture();
        Targets.ItemsSource = null;
        try
        {
            var windows = WindowAccess.ListWindows();
            Targets.ItemsSource = windows;
            Targets.IsDropDownOpen = windows.Count > 0;
            Status.Text = windows.Count == 0 ? "没有可用窗口。" : "选择来源后点击“截取并预览”，不会自动发送。";
        }
        catch (Win32Exception error)
        {
            Status.Text = $"无法列出窗口（Windows 错误 {error.NativeErrorCode}）。";
        }
    }

    private async void Capture(object sender, RoutedEventArgs e) => await CaptureAsync();

    internal async Task CaptureAsync()
    {
        if (_operation != null) return;
        if (Targets.SelectedItem is not WindowTarget target)
        {
            Status.Text = "请先选择本次要截取的窗口。";
            return;
        }
        ClearPicture();
        ClearActive();
        Targets.ItemsSource = null;
        using var run = Begin("仅在本地检查并截取所选窗口…");
        try
        {
            var frame = await WindowAccess.ActivateAsync(target, run.Token, message => Status.Text = message);
            run.Token.ThrowIfCancellationRequested();
            _capturing = frame;
            _watch.Start();
            var image = await WindowLocator.PreviewAsync(frame, run.Token);
            frame.RequireCurrent(run.Token);
            _watch.Stop();
            _capturing = null;
            ShowPreview(image);
            AttachmentPicker.IsExpanded = false;
            Window.GetWindow(this)?.Activate();
            Status.Text = "仅在本机预览，尚未发送。请核对图片，确认不含敏感信息。";
            Feed.ScrollToEnd();
        }
        catch (OperationCanceledException) when (run.IsCancellationRequested) { }
        catch (LocatorException error)
        {
            if (_operation == run) Status.Text = error.Message;
        }
        catch (Exception error) when (error is ElementNotAvailableException or COMException or Win32Exception
            or UnauthorizedAccessException or InvalidOperationException or ArgumentException or NotSupportedException or IOException)
        {
            if (_operation == run) Status.Text = $"无法预览该窗口，未发送图片（0x{error.HResult:X8}）。";
        }
        finally
        {
            if (_operation == run) End();
        }
    }

    private void ShowPreview(WindowImage image)
    {
        using var stream = new MemoryStream(image.Jpeg, writable: false);
        var preview = new BitmapImage();
        preview.BeginInit();
        preview.CacheOption = BitmapCacheOption.OnLoad;
        preview.StreamSource = stream;
        preview.EndInit();
        preview.Freeze();
        if (preview.PixelWidth != image.Width || preview.PixelHeight != image.Height)
            throw new LocatorException("预览尺寸不一致，已丢弃图片。");
        Picture.Width = PictureCanvas.Width = image.Width;
        Picture.Height = PictureCanvas.Height = image.Height;
        Picture.Source = preview;
        PictureInfo.Text = $"仅本机预览 · {image.Width} × {image.Height}";
        PreviewPanel.Visibility = ConfirmPicture.Visibility = Visibility.Visible;
        ConfirmPicture.IsChecked = false;
        SendButton.Content = "发送图文";
        Scope.Text = "仅发送本次图文 · 不带历史";
        Welcome.Visibility = Visibility.Collapsed;
        _queued = image;
        _expiry.Start();
    }

    private async void OnQuestionKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || Keyboard.Modifiers != ModifierKeys.Control) return;
        e.Handled = true;
        await SendAsync();
    }

    private async void Send(object sender, RoutedEventArgs e) => await SendAsync();

    internal async Task SendAsync()
    {
        if (_operation != null) return;
        string question = Question.Text.Trim();
        if (question.Length == 0)
        {
            Status.Text = "请先输入问题。";
            return;
        }
        var image = _queued;
        if (image != null && (!ConfirmPicture.IsEnabled || ConfirmPicture.IsChecked != true))
        {
            Status.Text = "请先核对并勾选本次图片授权，或移除图片后只发文字。";
            return;
        }
        if (image is null)
            ClearPicture();
        else
        {
            _expiry.Stop();
            _queued = null;
            ConfirmPicture.IsChecked = false;
            ConfirmPicture.Visibility = Visibility.Collapsed;
            PictureInfo.Text = "本次图文 · 不随追问重发";
            SendButton.Content = "发送文字";
            Scope.Text = "Ctrl+Enter 发送 · 附最近 4 轮纯文字";
        }

        using var run = Begin("正在思考…");
        Welcome.Visibility = Visibility.Collapsed;
        ActivePanel.Visibility = Visibility.Visible;
        ActiveQuestion.Text = question;
        Answer.Clear();
        Feed.ScrollToEnd();
        var progress = new Progress<string>(text =>
        {
            if (_operation != run || run.IsCancellationRequested) return;
            Answer.Text = text;
            HudMessage?.Invoke(text);
            Status.Text = "正在接收回答…";
            Feed.ScrollToEnd();
        });
        try
        {
            var reply = await _service.AskAsync(Connection, question, _history.ToArray(), image, progress, run.Token);
            if (_operation != run || run.IsCancellationRequested) return;
            Question.Clear();
            if (image is null)
            {
                Remember(question, reply.Text);
                Status.Text = "回答完成。只有最近 4 轮纯文字会随追问发送。";
                HudMessage?.Invoke(reply.Text);
            }
            else
            {
                Answer.Text = reply.Text;
                if (reply.Hints.Count > 0) MarkPicture(reply.Hints);
                Status.Text = "图文回答完成，不加入后续文字历史。";
                _expiry.Start();
            }
            Feed.ScrollToEnd();
        }
        catch (OperationCanceledException) when (run.IsCancellationRequested) { }
        catch (AssistantException error)
        {
            if (_operation != run) return;
            ClearActive();
            ClearPicture();
            Status.Text = error.Message;
            HudMessage?.Invoke(error.Message);
        }
        finally
        {
            if (_operation == run) End();
        }
    }

    private void Remember(string question, string answer)
    {
        _history.Add(new TextExchange(question, answer));
        if (_history.Count > 4) _history.RemoveAt(0);
        ClearActive();
    }

    private void MarkPicture(IReadOnlyList<PictureHint> hints)
    {
        static string Describe(PictureHint point)
        {
            string action = point.Kind switch
            {
                HintKind.Move => "移动至",
                HintKind.LeftClick => "左键",
                HintKind.RightClick => "右键",
                HintKind.MiddleClick => "中键",
                _ => throw new ArgumentOutOfRangeException(nameof(point))
            };
            string speed = point.Speed is { } value ? $" · 速度 {value}" : "";
            return $"{action} ({point.X:0.#}, {point.Y:0.#}){speed}";
        }

        var hint = hints[^1];
        Canvas.SetLeft(Marker, hint.X - Marker.Width / 2);
        Canvas.SetTop(Marker, hint.Y - Marker.Height / 2);
        Marker.Visibility = Visibility.Visible;
        HintLabel.Text = "仅图片标注，未操作桌面：" + string.Join(" → ", hints.Select(Describe));
    }

    private CancellationTokenSource Begin(string message)
    {
        _operation = new CancellationTokenSource();
        ConfirmPicture.IsEnabled = AttachmentPicker.IsEnabled = RemoveButton.IsEnabled = false;
        LoginButton.IsEnabled = Question.IsEnabled = SendButton.IsEnabled = VoiceButton.IsEnabled = false;
        StopButton.IsEnabled = true;
        Status.Text = message;
        HudMessage?.Invoke(message);
        return _operation;
    }

    private void End()
    {
        _watch.Stop();
        _capturing = null;
        _operation = null;
        VoiceActive = false;
        _hasVoiceGrant = false;
        _voiceControl = null;
        VoiceStrip.Visibility = Visibility.Collapsed;
        VoiceState.Text = "";
        VoiceState.ToolTip = null;
        Permissions.Content = "窗口权限";
        Interim.Clear();
        Interim.Visibility = Visibility.Collapsed;
        VoiceButton.Content = "语音对话";
        ConfirmPicture.IsEnabled = AttachmentPicker.IsEnabled = RemoveButton.IsEnabled = true;
        LoginButton.IsEnabled = Question.IsEnabled = SendButton.IsEnabled = VoiceButton.IsEnabled = true;
        StopButton.IsEnabled = false;
    }

    private void Stop(object sender, RoutedEventArgs e) => StopCurrent();

    internal void StopCurrent() => Cancel("已停止。本轮不加入历史，已发送的数据无法撤回。");

    private void Cancel(string message)
    {
        var run = _operation;
        _operation = null;
        run?.Cancel();
        if (_consent is { IsVisible: true }) _consent.Close();
        End();
        ClearActive();
        ClearPicture();
        Status.Text = message;
        HudMessage?.Invoke("");
    }

    private void InspectPicture(object sender, RoutedEventArgs e)
    {
        if (Picture.Source is not BitmapImage image) return;
        var area = SystemParameters.WorkArea;
        _detail = new Window
        {
            Title = "Skydive · 原始预览图",
            Owner = Window.GetWindow(this),
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Width = Math.Min(image.PixelWidth + 48, area.Width * 0.9),
            Height = Math.Min(image.PixelHeight + 72, area.Height * 0.9),
            Content = new ScrollViewer
            {
                HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                Content = new Image { Source = image, Width = image.PixelWidth, Height = image.PixelHeight }
            }
        };
        _detail.ShowDialog();
        _detail = null;
    }

    private void RemovePicture(object sender, RoutedEventArgs e)
    {
        ClearPicture();
        Status.Text = "已移除本地图片。";
    }

    private void ClearPicture()
    {
        _expiry.Stop();
        _detail?.Close();
        _queued = null;
        Picture.Source = null;
        PreviewPanel.Visibility = Marker.Visibility = Visibility.Collapsed;
        ConfirmPicture.IsChecked = false;
        HintLabel.Text = "";
        SendButton.Content = "发送文字";
        Scope.Text = "Ctrl+Enter 发送 · 附最近 4 轮纯文字";
    }

    private void ClearActive()
    {
        ActivePanel.Visibility = Visibility.Collapsed;
        ActiveQuestion.Text = "";
        Answer.Clear();
    }

    private void Reset(object sender, RoutedEventArgs e) => ResetConversation();

    internal void ResetConversation()
    {
        Cancel("已清空对话和本地图片。");
        _history.Clear();
        Question.Clear();
        Targets.ItemsSource = null;
        Welcome.Visibility = Visibility.Visible;
    }

    internal void LeavePage()
    {
        Cancel("已结束本次操作并移除窗口图片。");
        Targets.ItemsSource = null;
    }

    internal void StopVoice()
    {
        if (VoiceActive || _consent != null) Cancel("已停止语音，窗口权限已撤销。");
    }

    public void Dispose()
    {
        ResetConversation();
        _connection = null;
        _service.Dispose();
    }
}
