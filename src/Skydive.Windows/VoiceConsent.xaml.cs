using System.Windows;

namespace Skydive.Windows;

public partial class VoiceConsent : Window
{
    internal VoiceGrant? Grant { get; private set; }

    internal VoiceConsent(IReadOnlyList<WindowTarget> targets)
    {
        InitializeComponent();
        Choices.ItemsSource = targets;
        ControlList.IsEnabled = VoiceAccess.Connect != null;
        Notice.Text = targets.Count == 0 ? "没有可授权的窗口。"
            : ControlList.IsEnabled ? "仅支持“向上滚动”和“向下滚动”。授权后将切换到该窗口。"
            : "未连接列表滚动执行器，无法操作应用。授权后将切换到该窗口。";
    }

    private void Changed(object sender, RoutedEventArgs e)
    {
        if (sender == Choices)
            Share.IsChecked = ControlList.IsChecked = false;
        Approve.IsEnabled = Choices.SelectedItem is WindowTarget &&
            (Share.IsChecked == true || (ControlList.IsEnabled && ControlList.IsChecked == true));
    }

    private void Accept(object sender, RoutedEventArgs e)
    {
        if (Choices.SelectedItem is not WindowTarget target) return;
        bool control = ControlList.IsEnabled && ControlList.IsChecked == true;
        if (Share.IsChecked != true && !control) return;
        Grant = new VoiceGrant(target, Share.IsChecked == true, control);
        DialogResult = true;
    }
}
