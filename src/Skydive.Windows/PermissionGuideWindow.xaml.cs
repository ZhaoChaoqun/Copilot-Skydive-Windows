using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using Skydive.Core;

namespace Skydive.Windows;

/// <summary>
/// Single-instance modeless WPF permissions onboarding &amp; runtime recovery guide window
/// (Windows-native counterpart to macOS PR #138 <c>PermissionGuidePanel</c> / <c>SkydiveOnboardingView</c>).
/// Excluded from WGC capture so probing never sees this guide as an external target,
/// and supports non-activating background recovery presentation.
/// </summary>
public partial class PermissionGuideWindow : Window
{
    private static readonly Brush NeutralBadgeBg = new SolidColorBrush(Color.FromArgb(0x33, 0x64, 0x74, 0x8B));
    private static readonly Brush OkBadgeBg = new SolidColorBrush(Color.FromArgb(0x3A, 0x22, 0xC5, 0x5E));
    private static readonly Brush WarnBadgeBg = new SolidColorBrush(Color.FromArgb(0x3A, 0xF5, 0x9E, 0x0B));
    private static readonly Brush ErrorBadgeBg = new SolidColorBrush(Color.FromArgb(0x40, 0xEF, 0x44, 0x44));

    private readonly DesktopAgentHost _host;
    private readonly Func<string, Task> _openPrivacySettings;

    public PermissionGuideWindow(DesktopAgentHost host, Func<string, Task> openPrivacySettings)
    {
        _host = host ?? throw new ArgumentNullException(nameof(host));
        _openPrivacySettings = openPrivacySettings ?? throw new ArgumentNullException(nameof(openPrivacySettings));

        InitializeComponent();
        SourceInitialized += OnSourceInitialized;
        Closed += OnWindowClosed;
        _host.Onboarding.SnapshotChanged += OnOnboardingSnapshotChanged;
        ApplySnapshot(_host.Onboarding.Snapshot);
    }

    public void Present(bool activate)
    {
        ApplySnapshot(_host.Onboarding.Snapshot);
        ShowActivated = activate;
        if (!IsVisible)
            Show();
        if (activate)
            Activate();
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != 0)
            ScreenCaptureService.ExcludeWindowFromCapture(hwnd);
    }

    private void OnWindowClosed(object? sender, EventArgs e)
    {
        _host.Onboarding.SnapshotChanged -= OnOnboardingSnapshotChanged;
    }

    private void OnOnboardingSnapshotChanged(OnboardingSnapshot snapshot)
    {
        if (Dispatcher.HasShutdownStarted)
            return;
        _ = Dispatcher.InvokeAsync(() => ApplySnapshot(snapshot));
    }

    private void ApplySnapshot(OnboardingSnapshot snapshot)
    {
        TitleLabel.Text = snapshot.Step switch
        {
            OnboardingStep.Recovery => "需要恢复 Windows 本机权限",
            OnboardingStep.Ready => "本机权限检查已就绪",
            OnboardingStep.Running => "权限与设备状态",
            _ => "欢迎使用 Copilot Skydive"
        };

        SubtitleLabel.Text = snapshot.Step == OnboardingStep.Recovery
            ? "系统拒绝了屏幕或麦克风访问。请在 Windows 隐私设置中恢复权限后点击「检查本机权限」。"
            : "按需验证本机屏幕访问与输入设备（零后台轮询，不保存或上传测试画面）";

        // Screen badge & detail
        (string screenBadge, Brush screenBg, string screenDetail) = snapshot.ScreenState switch
        {
            LocalScreenProbeState.Verified =>
                ("已验证", OkBadgeBg, "已成功获取并丢弃单帧 WGC 画面，未保存或上传。"),
            LocalScreenProbeState.SkippedConversationOnly =>
                ("仅对话模式", NeutralBadgeBg, "当前为仅对话模式，不需要屏幕截图权限。"),
            LocalScreenProbeState.Denied =>
                ("已拒绝", ErrorBadgeBg, "Windows 拒绝截图。请打开「系统截图设置」授权后重新检查。"),
            LocalScreenProbeState.Unavailable =>
                ("暂不可用", WarnBadgeBg, "暂时无法验证截图。请解锁桌面、检查显示器或离开受保护窗口后重试。"),
            _ =>
                ("待检查", NeutralBadgeBg, "点击「检查本机权限」截取并丢弃单帧以验证本机显示权限。")
        };
        ScreenBadgeText.Text = screenBadge;
        ScreenBadge.Background = screenBg;
        ScreenDetailText.Text = screenDetail;

        // Microphone badge & detail (honest: enumeration never claims recording grant!)
        (string micBadge, Brush micBg, string micDetail) = snapshot.VoiceSkippedForTextOnly
            ? ("仅文字模式", NeutralBadgeBg, "已选择仅使用文字输入（不会启动语音客户端，随时可重新开启语音）。")
            : snapshot.MicrophoneState switch
            {
                LocalMicrophoneProbeState.CaptureVerified =>
                    ("录音已验证", OkBadgeBg, "实时 WASAPI 音频采集已正常启动并验证权限。"),
                LocalMicrophoneProbeState.DeviceFoundUnverified =>
                    ("已找到设备", OkBadgeBg, "已找到默认输入设备（未录音）；真实录音权限将在开启语音时验证。"),
                LocalMicrophoneProbeState.Denied =>
                    ("录音被拒", ErrorBadgeBg, "上次录音被 Windows 拒绝（0x80070005）。请打开「系统麦克风设置」允许桌面应用访问，或仅使用文字。"),
                LocalMicrophoneProbeState.Unavailable =>
                    ("未找到设备", WarnBadgeBg, "未检测到可用麦克风输入设备；仍可仅使用文字输入。"),
                _ =>
                    ("待检查", NeutralBadgeBg, "检查仅检测默认输入设备，不录音；录音权限在开启语音时验证。")
            };
        MicBadgeText.Text = micBadge;
        MicBadge.Background = micBg;
        MicDetailText.Text = micDetail;

        if (!string.IsNullOrWhiteSpace(snapshot.StatusMessage))
        {
            StatusBannerText.Text = snapshot.StatusMessage;
            StatusBanner.Visibility = Visibility.Visible;
        }
        else
        {
            StatusBanner.Visibility = Visibility.Collapsed;
        }

        VerifyButton.IsEnabled = !snapshot.IsVerifying;
        VerifyButton.Content = snapshot.IsVerifying ? "检查中…" : "检查本机权限";
        SkipVoiceButton.IsEnabled = !snapshot.IsVerifying;
        SkipVoiceButton.Visibility = snapshot.VoiceSkippedForTextOnly ? Visibility.Collapsed : Visibility.Visible;
        ContinueButton.IsEnabled = snapshot.CanComplete;
        ContinueButton.Content = snapshot.Step == OnboardingStep.Running ? "完成" : "开始使用";
    }

    private void OnHeaderMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Left && e.OriginalSource is not System.Windows.Controls.Button)
        {
            try { DragMove(); }
            catch (InvalidOperationException) { }
        }
    }

    private async void OnVerifyClicked(object sender, RoutedEventArgs e)
    {
        _ = await _host.VerifyOnboardingPermissionsAsync();
    }

    private async void OnOpenScreenSettingsClicked(object sender, RoutedEventArgs e) =>
        await _openPrivacySettings("ms-settings:privacy-graphicscaptureprogrammatic");

    private async void OnOpenMicSettingsClicked(object sender, RoutedEventArgs e) =>
        await _openPrivacySettings("ms-settings:privacy-microphone");

    private async void OnSkipVoiceClicked(object sender, RoutedEventArgs e)
    {
        SkipVoiceButton.IsEnabled = false;
        try
        {
            _ = await _host.SkipVoiceForTextOnlyAsync();
        }
        finally
        {
            ApplySnapshot(_host.Onboarding.Snapshot);
        }
    }

    private void OnContinueClicked(object sender, RoutedEventArgs e)
    {
        if (_host.Onboarding.TryCompleteOnboarding(out _))
            Close();
    }

    private void OnCloseClicked(object sender, RoutedEventArgs e) => Close();
}
