using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Interop;

namespace Skydive.Windows;

public partial class HudWindow : Window
{
    internal MainWindow Panel { get; }
    private AssistantPane Assistant => Panel.Assistant;
    private double _center;
    private bool _panelClosed;

    public HudWindow() : this(null) { }

    internal HudWindow(AssistantPane? assistant)
    {
        var work = SystemParameters.WorkArea;
        _center = work.Left + work.Width / 2;
        InitializeComponent();
        Top = work.Top + 6;
        Panel = assistant == null ? new MainWindow() : new MainWindow(assistant);
        // Keep the existing display/suspend hooks active even before the tools are first shown.
        new WindowInteropHelper(Panel).EnsureHandle();
        Panel.ReturnButton.Visibility = Visibility.Visible;
        Panel.ReturnButton.Click += ReturnToHud;
        Panel.Closed += PanelClosed;
        Assistant.HudMessage += ShowMessage;
        Draft.DataContext = Assistant.Question;
        Draft.SetBinding(TextBox.TextProperty, new Binding("Text")
        {
            Mode = BindingMode.TwoWay, UpdateSourceTrigger = UpdateSourceTrigger.PropertyChanged
        });
        Mic.DataContext = Assistant.VoiceButton;
        VoiceBar.DataContext = Assistant.VoiceStrip;
        VoiceBadge.DataContext = Assistant.VoiceState;
        WindowPermission.DataContext = Assistant.Permissions;
        StopButton.DataContext = Assistant.StopButton;
        Assistant.StopButton.IsEnabledChanged += (_, _) => UpdateActions();
        Draft.TextChanged += (_, _) => UpdateActions();
        StateChanged += (_, _) =>
        {
            if (WindowState == WindowState.Minimized) Assistant.StopVoice();
        };
    }

    private void PlaceHud(object sender, SizeChangedEventArgs e)
    {
        var work = SystemParameters.WorkArea;
        Left = Math.Clamp(_center - e.NewSize.Width / 2, work.Left, Math.Max(work.Left, work.Right - e.NewSize.Width));
    }

    private void DragOrb(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed) return;
        DragMove();
        _center = Left + ActualWidth / 2;
    }

    private void SetEditor(bool open)
    {
        Editor.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        ComposeButton.Visibility = open ? Visibility.Collapsed : Visibility.Visible;
        UpdateActions();
        if (!open) return;
        Draft.Focus();
        Draft.CaretIndex = Draft.Text.Length;
    }

    private void UpdateActions()
    {
        bool busy = Assistant.StopButton.IsEnabled;
        More.IsEnabled = !busy;
        SendButton.Visibility = !busy && Editor.Visibility == Visibility.Visible && !string.IsNullOrWhiteSpace(Draft.Text)
            ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ShowMessage(string text)
    {
        if (!IsVisible) return;
        Reply.Text = text;
        Card.Visibility = text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        Reply.ScrollToEnd();
    }

    private void Compose(object sender, RoutedEventArgs e) => SetEditor(true);

    private async void Speak(object sender, RoutedEventArgs e)
    {
        if (!Assistant.VoiceActive) SetEditor(false);
        await Assistant.ToggleVoiceAsync();
    }

    private async void VoiceWindow(object sender, RoutedEventArgs e) =>
        await Assistant.ChooseVoiceWindowAsync(this);

    private async void Send(object sender, RoutedEventArgs e) => await SubmitAsync();

    internal async Task SubmitAsync()
    {
        if (Assistant.StopButton.IsEnabled || string.IsNullOrWhiteSpace(Draft.Text)) return;
        await Assistant.SendAsync();
        if (IsVisible && Draft.IsEnabled && Editor.IsVisible) Draft.Focus();
    }

    private void Stop(object sender, RoutedEventArgs e) => Assistant.StopCurrent();

    private void Collapse(object sender, RoutedEventArgs e)
    {
        if (Assistant.StopButton.IsEnabled) Assistant.StopCurrent();
        ShowMessage("");
        SetEditor(false);
    }

    private async void OnKey(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            Collapse(sender, e);
        }
        else if (e.Key == Key.Enter && Draft.IsKeyboardFocused &&
                 Keyboard.Modifiers is ModifierKeys.None or ModifierKeys.Control)
        {
            e.Handled = true;
            await SubmitAsync();
        }
    }

    private void ShowMenu(object sender, RoutedEventArgs e)
    {
        More.ContextMenu.PlacementTarget = More;
        More.ContextMenu.IsOpen = true;
    }

    private void ShowPanel(object sender, RoutedEventArgs e) => OpenPanel();
    private void Attach(object sender, RoutedEventArgs e) => OpenPanel(attach: true);
    private void Locate(object sender, RoutedEventArgs e) => OpenPanel(locate: true);
    private void Reset(object sender, RoutedEventArgs e) => Assistant.ResetConversation();
    private void Exit(object sender, RoutedEventArgs e) => Close();

    internal void OpenPanel(bool locate = false, bool attach = false)
    {
        if (Assistant.StopButton.IsEnabled) return;
        ShowMessage("");
        Hide();
        Panel.Pages.SelectedIndex = locate ? 1 : 0;
        Assistant.AttachmentPicker.IsExpanded = attach;
        Panel.Show();
        Panel.Activate();
    }

    private void ReturnToHud(object sender, RoutedEventArgs e)
    {
        Panel.HideTools();
        Show();
        SetEditor(Draft.Text.Length > 0);
    }

    private void PanelClosed(object? sender, EventArgs e)
    {
        _panelClosed = true;
        Close();
    }

    protected override void OnClosed(EventArgs e)
    {
        Assistant.StopVoice();
        Panel.Closed -= PanelClosed;
        Assistant.HudMessage -= ShowMessage;
        if (!_panelClosed) Panel.Close();
        base.OnClosed(e);
    }
}
