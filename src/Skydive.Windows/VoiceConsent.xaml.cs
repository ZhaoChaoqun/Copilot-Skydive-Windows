using System.Windows;

namespace Skydive.Windows;

public partial class VoiceConsent : Window
{
    internal VoiceGrant? Grant { get; private set; }

    internal VoiceConsent(IReadOnlyList<WindowTarget> targets)
    {
        InitializeComponent();
        Choices.ItemsSource = targets;
        Notice.Text = targets.Count == 0 ? "没有可授权的窗口。"
            : "授权后将切换窗口。控制仅支持“向上滚动”和“向下滚动”，不逐次确认，键鼠接管即停止。";
        Share.IsEnabled = ControlList.IsEnabled = false;
    }

    private void Changed(object sender, RoutedEventArgs e)
    {
        if (sender == Choices)
        {
            Share.IsChecked = ControlList.IsChecked = false;
            Share.IsEnabled = ControlList.IsEnabled = Choices.SelectedItem is WindowTarget;
        }
        Approve.IsEnabled = Choices.SelectedItem is WindowTarget && (Share.IsChecked == true || ControlList.IsChecked == true);
    }

    private void Accept(object sender, RoutedEventArgs e)
    {
        if (Choices.SelectedItem is not WindowTarget target) return;
        bool control = ControlList.IsChecked == true;
        if (Share.IsChecked != true && !control) return;
        Grant = new VoiceGrant(target, Share.IsChecked == true, control);
        DialogResult = true;
    }
}
