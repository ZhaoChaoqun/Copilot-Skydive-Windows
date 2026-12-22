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
    internal delegate Task<string> Dictation(AzureConnection connection, IProgress<DictationUpdate> progress,
        CancellationToken finish, CancellationToken cancellation);

    private readonly AzureResponses _service;
    private readonly Dictation _dictate;
    private readonly ObservableCollection<TextExchange> _history = [];
    private readonly DispatcherTimer _watch = new() { Interval = TimeSpan.FromMilliseconds(100) };
    private readonly DispatcherTimer _expiry = new() { Interval = TimeSpan.FromMinutes(2) };
    private AzureConnection? _connection;
    private CancellationTokenSource? _operation;
    private CancellationTokenSource? _finishDictation;
    private WindowImage? _queued;
    private WindowFrame? _capturing;
    private Window? _detail;

    internal event Action<string>? HudMessage;

    public AssistantPane() : this(new AzureResponses()) { }

    internal AssistantPane(AzureResponses service, AzureConnection? connection = null, Dictation? dictate = null)
    {
        _service = service;
        _connection = connection;
        _dictate = dictate ?? Microphone.DictateAsync;
        InitializeComponent();
        History.ItemsSource = _history;
        Destination.Text = $"{AzureConnection.Resource} · {AzureConnection.ChatModel} · Entra ID";
        VoiceButton.ToolTip = $"{AzureConnection.SpeechModel} · 最多 60 秒。完成后可编辑，停止则丢弃本次听写。";
        _watch.Tick += (_, _) =>
        {
            if (_capturing is { } frame && WindowAccess.Current(frame.Target) != frame)
                Cancel("窗口已变化，已取消截取。");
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
            if (_operation == run) Status.Text = "Azure CLI 已登录，可以直接提问或听写。";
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

    private async void ToggleDictation(object sender, RoutedEventArgs e) => await DictateAsync();

    internal async Task DictateAsync()
    {
        if (_finishDictation != null)
        {
            VoiceButton.IsEnabled = false;
            Status.Text = "正在结束录音并等待转写…";
            _finishDictation.Cancel();
            return;
        }
        if (_operation != null) return;
        if (Question.Text.Length >= Question.MaxLength)
        {
            Status.Text = "问题已达到字数上限，请先缩短内容。";
            return;
        }

        ConfirmPicture.IsChecked = false;
        using var run = Begin("正在检查麦克风并连接 MAI…");
        using var finish = new CancellationTokenSource();
        _finishDictation = finish;
        var progress = new Progress<DictationUpdate>(update =>
        {
            if (_operation != run || run.IsCancellationRequested) return;
            bool finishing = update.Finishing || finish.IsCancellationRequested;
            VoiceButton.Content = "完成听写";
            VoiceButton.IsEnabled = !finishing;
            Status.Text = finishing ? "正在等待最终转写…" : "正在录音 · 说完后点“完成听写”，点“停止”取消。";
            HudMessage?.Invoke(finishing ? "正在完成听写…" :
                update.Text.Length == 0 ? "正在录音 · 音频发往 MAI，点 ✓ 完成听写" : update.Text);
            if (update.Text.Length == 0) return;
            Interim.Visibility = Visibility.Visible;
            Interim.Text = update.Text;
            Interim.ScrollToEnd();
        });
        try
        {
            var text = await _dictate(Connection, progress, finish.Token, run.Token);
            if (_operation != run || run.IsCancellationRequested) return;
            string draft = Question.Text.Length == 0 ? text : Question.Text + Environment.NewLine + text;
            if (draft.Length > Question.MaxLength)
                throw new AssistantException("加上听写后超过 4000 字，已保留原问题。请分段输入。");
            Question.Text = draft;
            Question.CaretIndex = draft.Length;
            Status.Text = "听写已填入问题，可编辑后再发送。";
            HudMessage?.Invoke("");
        }
        catch (OperationCanceledException) when (run.IsCancellationRequested) { }
        catch (AssistantException error)
        {
            if (_operation != run) return;
            Status.Text = error.Message;
            HudMessage?.Invoke(error.Message);
        }
        finally
        {
            if (_operation == run)
            {
                End();
                Question.Focus();
            }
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
                _history.Add(new TextExchange(question, reply.Text));
                if (_history.Count > 4) _history.RemoveAt(0);
                ClearActive();
                Status.Text = "回答完成。只有最近 4 轮纯文字会随追问发送。";
                HudMessage?.Invoke(reply.Text);
            }
            else
            {
                Answer.Text = reply.Text;
                if (reply.Hint is { } hint) MarkPicture(hint);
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

    private void MarkPicture(PictureHint hint)
    {
        string action = hint.Kind switch
        {
            HintKind.Move => "移动至",
            HintKind.LeftClick => "单击",
            HintKind.RightClick => "右键",
            HintKind.MiddleClick => "中键",
            HintKind.DoubleClick => "双击",
            _ => throw new ArgumentOutOfRangeException(nameof(hint))
        };
        Canvas.SetLeft(Marker, hint.X - Marker.Width / 2);
        Canvas.SetTop(Marker, hint.Y - Marker.Height / 2);
        Marker.Visibility = Visibility.Visible;
        HintLabel.Text = $"建议位置：{action} ({hint.X:0.#}, {hint.Y:0.#}) · 仅图片标注，未操作桌面";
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
        _finishDictation = null;
        Interim.Clear();
        Interim.Visibility = Visibility.Collapsed;
        VoiceButton.Content = "语音输入";
        ConfirmPicture.IsEnabled = AttachmentPicker.IsEnabled = RemoveButton.IsEnabled = true;
        LoginButton.IsEnabled = Question.IsEnabled = SendButton.IsEnabled = VoiceButton.IsEnabled = true;
        StopButton.IsEnabled = false;
    }

    private void Stop(object sender, RoutedEventArgs e) => StopCurrent();

    internal void StopCurrent() => Cancel("已停止。本轮不加入历史，已发送的数据无法撤回。");

    private void Cancel(string message)
    {
        var run = _operation;
        End();
        run?.Cancel();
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

    internal void StopDictation()
    {
        if (_finishDictation != null) Cancel("已停止听写，临时转写已丢弃。");
    }

    public void Dispose()
    {
        ResetConversation();
        _connection = null;
        _service.Dispose();
    }
}
