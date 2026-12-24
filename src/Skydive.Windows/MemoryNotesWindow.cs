using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Skydive.Core;

namespace Skydive.Windows;

public enum NotesWindowTab
{
    Memory,
    History
}

public sealed record ConversationHistoryEntry(
    DateTimeOffset Timestamp,
    string UserPrompt,
    string AssistantReply);

/// <summary>
/// Controller for the two-tab "历史记录与记忆" WPF window (aligned 1:1 with macOS PR #45 `NotesWindowController`):
/// - Tab 1 ("长期记忆"): view, add, exact-entry delete, generation-guarded raw Markdown edit,
///   Explorer reveal, and Clear All (cancelling in-flight consolidation &amp; pending VFS patches).
/// - Tab 2 ("会话历史"): live session conversation history list + Clear button.
/// - Breaks window/controller retain cycles via WeakReference and syncs live Tier-2 notices into AgentSession.
/// </summary>
public sealed class MemoryNotesWindowController : IDisposable
{
    private readonly Dispatcher _dispatcher;
    private readonly List<ConversationHistoryEntry> _history = [];
    private readonly object _historyGate = new();
    private MemoryNotesWindow? _window;
    private bool _disposed;

    public VFSMemoryStore VfsMemory { get; }
    public string StorageDirectoryPath => VfsMemory.RootDirectory;

    public IReadOnlyList<string> MemoryEntries { get; private set; } = [];
    public IReadOnlyList<string> PreferenceEntries { get; private set; } = [];
    public IReadOnlyList<ConversationHistoryEntry> HistoryEntries
    {
        get { lock (_historyGate) return _history.ToArray(); }
    }

    public event Action<IReadOnlyList<string>>? MemoryStoreMutated;
    public event Action? MemoryCleared;
    public event Action? StateRefreshed;

    public MemoryNotesWindowController(VFSMemoryStore? vfsMemory = null, Dispatcher? dispatcher = null)
    {
        VfsMemory = vfsMemory ?? new VFSMemoryStore();
        _dispatcher = dispatcher ?? Application.Current?.Dispatcher ?? Dispatcher.CurrentDispatcher;
        RefreshMemoryFromDisk();
    }

    public string WindowTitle => _window?.Title ?? "历史记录与记忆";

    public void AppendHistory(string userPrompt, string assistantReply)
    {
        string u = (userPrompt ?? string.Empty).Trim();
        string a = (assistantReply ?? string.Empty).Trim();
        if (u.Length == 0 && a.Length == 0)
            return;

        lock (_historyGate)
        {
            _history.Add(new ConversationHistoryEntry(DateTimeOffset.Now, u, a));
            if (_history.Count > 200)
                _history.RemoveRange(0, _history.Count - 200);
        }
        NotifyStateRefreshedOnUi();
    }

    public void ClearHistory()
    {
        lock (_historyGate)
            _history.Clear();
        NotifyStateRefreshedOnUi();
    }

    public void RefreshMemoryFromDisk()
    {
        MemoryEntries = VfsMemory.ReadEntries(VfsVirtualFile.Memory);
        PreferenceEntries = VfsMemory.ReadEntries(VfsVirtualFile.Preferences);
        NotifyStateRefreshedOnUi();
    }

    public string ReadRawContent(VfsVirtualFile file) => VfsMemory.Read(file);

    public (string Content, ulong Generation) ReadRawContentWithGeneration(VfsVirtualFile file) =>
        VfsMemory.ReadWithFileGeneration(file);

    public IReadOnlyList<string> AddMemoryEntry(string rawText, VfsVirtualFile file)
    {
        string cleaned = VFSMemoryStore.NormalizeBulletEntry(rawText);
        if (cleaned.Length == 0)
            return [];

        var added = VfsMemory.UpsertEntries([cleaned], file);
        RefreshMemoryFromDisk();
        if (added.Count > 0)
        {
            var notices = added.Select(item => $"+ Added to {file.ToFileName()}: {item}").ToArray();
            MemoryStoreMutated?.Invoke(notices);
        }
        return added;
    }

    public string? DeleteMemoryEntryAt(int index, VfsVirtualFile file)
    {
        string? removed = VfsMemory.DeleteEntryAt(index, file);
        RefreshMemoryFromDisk();
        if (removed is not null)
            MemoryStoreMutated?.Invoke([$"- Removed from {file.ToFileName()}: {removed}"]);
        return removed;
    }

    public string? DeleteMemoryEntryMatching(string entry, VfsVirtualFile file)
    {
        string? removed = VfsMemory.DeleteEntryMatching(entry, file);
        RefreshMemoryFromDisk();
        if (removed is not null)
            MemoryStoreMutated?.Invoke([$"- Removed from {file.ToFileName()}: {removed}"]);
        return removed;
    }

    /// <summary>
    /// Saves raw Markdown content to <paramref name="file"/>. When <paramref name="expectedGeneration"/> is supplied
    /// and that file's generation changed concurrently, aborts without overwriting and returns <c>false</c>.
    /// </summary>
    public bool SaveRawContent(string content, VfsVirtualFile file, ulong? expectedGeneration = null)
    {
        var outcome = expectedGeneration.HasValue
            ? VfsMemory.TransformFileIfGenerationMatches(file, expectedGeneration.Value, _ => content ?? string.Empty)
            : VfsMemory.Transform(file, _ => content ?? string.Empty);
        RefreshMemoryFromDisk();
        if (!outcome.Applied)
            return false;

        var notices = ApplyPatchProcessor.DiffMemoryNotices(file.ToFileName(), outcome.Before, outcome.After);
        if (notices.Count > 0)
            MemoryStoreMutated?.Invoke(notices);
        return true;
    }

    public void ClearAllMemory()
    {
        // Atomically clear both files FIRST (bumping _longTermGeneration under VFSMemoryStore._gate so any
        // racing background consolidator/patch is deterministically rejected), then fire MemoryCleared ONCE
        // to cancel in-flight tasks, clear pending notices, and drop the frozen memory snapshot.
        var (hadMemory, hadPrefs) = VfsMemory.ClearLongTermMemory();
        RefreshMemoryFromDisk();
        MemoryCleared?.Invoke();

        var notices = new List<string>(2);
        if (hadMemory) notices.Add("Cleared memory.md");
        if (hadPrefs) notices.Add("Cleared preferences.md");
        if (notices.Count > 0)
            MemoryStoreMutated?.Invoke(notices);
    }

    public void RevealStorageInExplorer()
    {
        string dir = VfsMemory.RootDirectory;
        Directory.CreateDirectory(dir);
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = "explorer.exe",
                Arguments = $"\"{dir}\"",
                UseShellExecute = true
            });
        }
        catch
        {
            try
            {
                Process.Start(new ProcessStartInfo { FileName = dir, UseShellExecute = true });
            }
            catch { }
        }
    }

    public MemoryNotesWindow EnsureWindow()
    {
        if (_window is not null && !_window.IsClosed)
            return _window;

        _window = new MemoryNotesWindow(new WeakReference<MemoryNotesWindowController>(this), StorageDirectoryPath);
        _window.Closed += (_, _) =>
        {
            if (_window is { IsClosed: true })
                _window = null;
        };
        return _window;
    }

    public void Show(NotesWindowTab initialTab = NotesWindowTab.Memory)
    {
        if (_disposed)
            return;

        RunOnUi(() =>
        {
            RefreshMemoryFromDisk();
            var win = EnsureWindow();
            win.SelectTab(initialTab);
            win.RefreshUi();
            if (!win.IsVisible)
                win.Show();
            if (win.WindowState == WindowState.Minimized)
                win.WindowState = WindowState.Normal;
            win.Activate();
        });
    }

    public void Close()
    {
        RunOnUi(() =>
        {
            if (_window is not null && !_window.IsClosed)
            {
                _window.AllowClose = true;
                _window.Close();
            }
            _window = null;
        });
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        Close();
    }

    private void NotifyStateRefreshedOnUi()
    {
        StateRefreshed?.Invoke();
        if (_disposed || _dispatcher.HasShutdownStarted || _dispatcher.HasShutdownFinished)
            return;

        void Update() => _window?.RefreshUi();
        if (_dispatcher.CheckAccess())
            Update();
        else
            _ = _dispatcher.InvokeAsync(Update);
    }

    private void RunOnUi(Action action)
    {
        if (_dispatcher.HasShutdownStarted || _dispatcher.HasShutdownFinished)
            return;
        if (_dispatcher.CheckAccess())
            action();
        else
            _dispatcher.Invoke(action);
    }
}

/// <summary>
/// Native WPF two-tab "历史记录与记忆" window (Tab 1: 长期记忆, Tab 2: 会话历史).
/// </summary>
public sealed class MemoryNotesWindow : Window
{
    private static readonly FontFamily UiFont = new("Segoe UI, Microsoft YaHei UI, Segoe UI Emoji");
    private static readonly FontFamily MonoFont = new("Cascadia Mono, Consolas, Courier New");

    private readonly WeakReference<MemoryNotesWindowController> _controllerRef;
    private readonly string _storageDirectoryPath;

    private readonly Button _memoryTabButton;
    private readonly Button _historyTabButton;
    private readonly TextBlock _countLabel;
    private readonly Button _clearHistoryButton;
    private readonly UIElement _memoryTabPanel;
    private readonly UIElement _historyTabPanel;
    private readonly StackPanel _historyItemsPanel;
    private readonly TextBlock _historyEmptyText;
    private readonly Button _clearAllMemoryButton;

    private readonly MemorySectionControls _memorySection;
    private readonly MemorySectionControls _preferencesSection;

    private NotesWindowTab _selectedTab = NotesWindowTab.Memory;

    public bool IsClosed { get; private set; }
    internal bool AllowClose { get; set; }
    public NotesWindowTab SelectedTab => _selectedTab;

    public MemoryNotesWindow(WeakReference<MemoryNotesWindowController> controllerRef, string storageDirectoryPath)
    {
        _controllerRef = controllerRef;
        _storageDirectoryPath = storageDirectoryPath;

        Title = "历史记录与记忆";
        Width = 580;
        Height = 540;
        MinWidth = 460;
        MinHeight = 380;
        FontFamily = UiFont;
        FontSize = 13;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Background = new SolidColorBrush(Color.FromRgb(0xF8, 0xFA, 0xFC));

        var root = new DockPanel { LastChildFill = true };

        // Top segmented header bar
        var headerBar = new Border
        {
            Padding = new Thickness(14, 10, 14, 10),
            Background = Brushes.White,
            BorderBrush = new SolidColorBrush(Color.FromRgb(0xE2, 0xE8, 0xF0)),
            BorderThickness = new Thickness(0, 0, 0, 1)
        };
        var headerDock = new DockPanel { LastChildFill = false };

        var tabStrip = new Border
        {
            CornerRadius = new CornerRadius(8),
            Background = new SolidColorBrush(Color.FromRgb(0xF1, 0xF5, 0xF9)),
            Padding = new Thickness(3)
        };
        var tabStack = new StackPanel { Orientation = Orientation.Horizontal };
        _memoryTabButton = CreateTabButton("长期记忆", () => SelectTab(NotesWindowTab.Memory));
        _historyTabButton = CreateTabButton("会话历史", () => SelectTab(NotesWindowTab.History));
        tabStack.Children.Add(_memoryTabButton);
        tabStack.Children.Add(_historyTabButton);
        tabStrip.Child = tabStack;
        DockPanel.SetDock(tabStrip, Dock.Left);
        headerDock.Children.Add(tabStrip);

        var rightHeader = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        _countLabel = new TextBlock
        {
            Foreground = new SolidColorBrush(Color.FromRgb(0x64, 0x74, 0x8B)),
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 10, 0)
        };
        _clearHistoryButton = CreateActionButton("清空", () => Controller?.ClearHistory());
        _clearHistoryButton.Visibility = Visibility.Collapsed;
        rightHeader.Children.Add(_countLabel);
        rightHeader.Children.Add(_clearHistoryButton);
        DockPanel.SetDock(rightHeader, Dock.Right);
        headerDock.Children.Add(rightHeader);

        headerBar.Child = headerDock;
        DockPanel.SetDock(headerBar, Dock.Top);
        root.Children.Add(headerBar);

        // Tab 1: Long-Term Memory
        var memoryDock = new DockPanel { LastChildFill = true };

        var footerBar = new Border
        {
            Padding = new Thickness(12, 8, 12, 8),
            Background = Brushes.White,
            BorderBrush = new SolidColorBrush(Color.FromRgb(0xE2, 0xE8, 0xF0)),
            BorderThickness = new Thickness(0, 1, 0, 0)
        };
        var footerDock = new DockPanel { LastChildFill = true };

        var footerButtons = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var refreshBtn = CreateActionButton("刷新", OnRefreshClicked);
        refreshBtn.Margin = new Thickness(0, 0, 6, 0);
        var explorerBtn = CreateActionButton("在资源管理器中打开", () => Controller?.RevealStorageInExplorer());
        explorerBtn.Margin = new Thickness(0, 0, 6, 0);
        _clearAllMemoryButton = CreateDangerButton("清空全部记忆", OnClearAllMemoryClicked);
        footerButtons.Children.Add(refreshBtn);
        footerButtons.Children.Add(explorerBtn);
        footerButtons.Children.Add(_clearAllMemoryButton);
        DockPanel.SetDock(footerButtons, Dock.Right);
        footerDock.Children.Add(footerButtons);

        var pathText = new TextBlock
        {
            Text = _storageDirectoryPath,
            ToolTip = _storageDirectoryPath,
            FontFamily = MonoFont,
            FontSize = 11,
            Foreground = new SolidColorBrush(Color.FromRgb(0x64, 0x74, 0x8B)),
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 10, 0)
        };
        footerDock.Children.Add(pathText);
        footerBar.Child = footerDock;
        DockPanel.SetDock(footerBar, Dock.Bottom);
        memoryDock.Children.Add(footerBar);

        _memorySection = new MemorySectionControls(
            this,
            VfsVirtualFile.Memory,
            title: "通用记忆 (memory.md)",
            placeholder: "添加记忆，例如联系人英文检索名或常用项目路径…",
            emptyHint: "暂无通用记忆，可手动添加或由会话自动提炼。");
        _preferencesSection = new MemorySectionControls(
            this,
            VfsVirtualFile.Preferences,
            title: "偏好设置 (preferences.md)",
            placeholder: "添加偏好，例如默认回复语言或工作流习惯…",
            emptyHint: "暂无偏好设置，可手动添加或在对话中要求记住。");

        var memoryCardsStack = new StackPanel { Margin = new Thickness(14) };
        memoryCardsStack.Children.Add(_memorySection.Root);
        _preferencesSection.Root.Margin = new Thickness(0, 14, 0, 0);
        memoryCardsStack.Children.Add(_preferencesSection.Root);

        var memoryScroll = new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Content = memoryCardsStack
        };
        memoryDock.Children.Add(memoryScroll);
        _memoryTabPanel = memoryDock;

        // Tab 2: Session History
        var historyGrid = new Grid();
        _historyEmptyText = new TextBlock
        {
            Text = "暂无记录",
            Foreground = new SolidColorBrush(Color.FromRgb(0x64, 0x74, 0x8B)),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            FontSize = 13.5
        };
        _historyItemsPanel = new StackPanel { Margin = new Thickness(14) };
        var historyScroll = new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Content = _historyItemsPanel
        };
        historyGrid.Children.Add(historyScroll);
        historyGrid.Children.Add(_historyEmptyText);
        _historyTabPanel = historyGrid;

        var contentHost = new Grid();
        contentHost.Children.Add(_memoryTabPanel);
        contentHost.Children.Add(_historyTabPanel);
        root.Children.Add(contentHost);

        Content = root;
        SelectTab(NotesWindowTab.Memory);
        RefreshUi();
    }

    internal MemoryNotesWindowController? Controller =>
        _controllerRef.TryGetTarget(out var target) ? target : null;

    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        if (!AllowClose)
        {
            e.Cancel = true;
            Hide();
            return;
        }
        base.OnClosing(e);
    }

    protected override void OnClosed(EventArgs e)
    {
        IsClosed = true;
        base.OnClosed(e);
    }

    public void SelectTab(NotesWindowTab tab)
    {
        _selectedTab = tab;
        _memoryTabPanel.Visibility = tab == NotesWindowTab.Memory ? Visibility.Visible : Visibility.Collapsed;
        _historyTabPanel.Visibility = tab == NotesWindowTab.History ? Visibility.Visible : Visibility.Collapsed;
        _clearHistoryButton.Visibility = tab == NotesWindowTab.History ? Visibility.Visible : Visibility.Collapsed;

        StyleTabButton(_memoryTabButton, selected: tab == NotesWindowTab.Memory);
        StyleTabButton(_historyTabButton, selected: tab == NotesWindowTab.History);
        UpdateHeaderCount();
    }

    public void RefreshUi()
    {
        var controller = Controller;
        if (controller is null)
            return;

        _memorySection.RenderEntries(controller.MemoryEntries);
        _preferencesSection.RenderEntries(controller.PreferenceEntries);
        _clearAllMemoryButton.IsEnabled = controller.MemoryEntries.Count > 0 || controller.PreferenceEntries.Count > 0;

        var history = controller.HistoryEntries;
        _historyItemsPanel.Children.Clear();
        _historyEmptyText.Visibility = history.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        _clearHistoryButton.IsEnabled = history.Count > 0;

        foreach (var entry in history.Reverse())
        {
            var card = new Border
            {
                Background = Brushes.White,
                BorderBrush = new SolidColorBrush(Color.FromRgb(0xE2, 0xE8, 0xF0)),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(12, 9, 12, 9),
                Margin = new Thickness(0, 0, 0, 8)
            };
            var stack = new StackPanel();
            stack.Children.Add(new TextBlock
            {
                Text = entry.Timestamp.ToString("HH:mm:ss"),
                FontSize = 11,
                Foreground = new SolidColorBrush(Color.FromRgb(0x94, 0xA3, 0xB8))
            });
            if (!string.IsNullOrWhiteSpace(entry.UserPrompt))
            {
                stack.Children.Add(new TextBlock
                {
                    Text = "我：" + entry.UserPrompt,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = new SolidColorBrush(Color.FromRgb(0x0F, 0x17, 0x2A)),
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(0, 3, 0, 0)
                });
            }
            if (!string.IsNullOrWhiteSpace(entry.AssistantReply))
            {
                stack.Children.Add(new TextBlock
                {
                    Text = "Skydive：" + entry.AssistantReply,
                    Foreground = new SolidColorBrush(Color.FromRgb(0x33, 0x41, 0x55)),
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(0, 3, 0, 0)
                });
            }
            card.Child = stack;
            _historyItemsPanel.Children.Add(card);
        }

        UpdateHeaderCount();
    }

    private void UpdateHeaderCount()
    {
        var controller = Controller;
        if (controller is null)
            return;

        _countLabel.Text = _selectedTab == NotesWindowTab.History
            ? $"{controller.HistoryEntries.Count} 条"
            : $"{controller.MemoryEntries.Count + controller.PreferenceEntries.Count} 条记忆";
    }

    private void OnRefreshClicked()
    {
        var controller = Controller;
        if (controller is null)
            return;
        controller.RefreshMemoryFromDisk();
        _memorySection.RefreshRawIfEditing();
        _preferencesSection.RefreshRawIfEditing();
    }

    private void OnClearAllMemoryClicked()
    {
        var confirm = MessageBox.Show(
            this,
            "确定要清空全部长期记忆和偏好设置吗？",
            "清空全部记忆",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning,
            MessageBoxResult.No);
        if (confirm != MessageBoxResult.Yes)
            return;

        Controller?.ClearAllMemory();
        _memorySection.ResetRawAfterClear();
        _preferencesSection.ResetRawAfterClear();
    }

    private static Button CreateTabButton(string label, Action onClick)
    {
        var btn = new Button
        {
            Content = label,
            Padding = new Thickness(14, 5, 14, 5),
            BorderThickness = new Thickness(0),
            Cursor = Cursors.Hand,
            FontSize = 12.5
        };
        btn.Click += (_, _) => onClick();
        return btn;
    }

    private static void StyleTabButton(Button btn, bool selected)
    {
        btn.Background = selected ? Brushes.White : Brushes.Transparent;
        btn.Foreground = new SolidColorBrush(selected ? Color.FromRgb(0x0F, 0x17, 0x2A) : Color.FromRgb(0x64, 0x74, 0x8B));
        btn.FontWeight = selected ? FontWeights.SemiBold : FontWeights.Normal;
    }

    private static Button CreateActionButton(string label, Action onClick)
    {
        var btn = new Button
        {
            Content = label,
            Padding = new Thickness(10, 4, 10, 4),
            Background = Brushes.White,
            Foreground = new SolidColorBrush(Color.FromRgb(0x1E, 0x29, 0x3B)),
            BorderBrush = new SolidColorBrush(Color.FromRgb(0xCB, 0xD5, 0xE1)),
            BorderThickness = new Thickness(1),
            Cursor = Cursors.Hand,
            FontSize = 12
        };
        btn.Click += (_, _) => onClick();
        return btn;
    }

    private static Button CreateDangerButton(string label, Action onClick)
    {
        var btn = new Button
        {
            Content = label,
            Padding = new Thickness(10, 4, 10, 4),
            Background = new SolidColorBrush(Color.FromRgb(0xFE, 0xF2, 0xF2)),
            Foreground = new SolidColorBrush(Color.FromRgb(0xDC, 0x26, 0x26)),
            BorderBrush = new SolidColorBrush(Color.FromRgb(0xFE, 0xCA, 0xCA)),
            BorderThickness = new Thickness(1),
            Cursor = Cursors.Hand,
            FontSize = 12
        };
        btn.Click += (_, _) => onClick();
        return btn;
    }

    private sealed class MemorySectionControls
    {
        private readonly MemoryNotesWindow _owner;
        private readonly VfsVirtualFile _file;
        private readonly string _emptyHint;
        private readonly TextBlock _countBadge;
        private readonly Button _toggleRawBtn;
        private readonly StackPanel _listPanel;
        private readonly StackPanel _entriesPanel;
        private readonly TextBlock _emptyText;
        private readonly TextBox _addInput;
        private readonly Button _addBtn;
        private readonly StackPanel _rawPanel;
        private readonly TextBlock _conflictText;
        private readonly TextBox _rawEditor;

        private bool _isEditingRaw;
        private ulong? _rawBaseGeneration;

        public Border Root { get; }

        public MemorySectionControls(
            MemoryNotesWindow owner,
            VfsVirtualFile file,
            string title,
            string placeholder,
            string emptyHint)
        {
            _owner = owner;
            _file = file;
            _emptyHint = emptyHint;

            Root = new Border
            {
                Background = Brushes.White,
                BorderBrush = new SolidColorBrush(Color.FromRgb(0xE2, 0xE8, 0xF0)),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(10),
                Padding = new Thickness(12)
            };

            var stack = new StackPanel();

            var topRow = new DockPanel { LastChildFill = false, Margin = new Thickness(0, 0, 0, 8) };
            var titleStack = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            titleStack.Children.Add(new TextBlock
            {
                Text = title,
                FontWeight = FontWeights.SemiBold,
                FontSize = 14,
                Foreground = new SolidColorBrush(Color.FromRgb(0x0F, 0x17, 0x2A))
            });
            _countBadge = new TextBlock
            {
                Text = "(0)",
                FontSize = 12,
                Foreground = new SolidColorBrush(Color.FromRgb(0x64, 0x74, 0x8B)),
                Margin = new Thickness(6, 1, 0, 0),
                VerticalAlignment = VerticalAlignment.Center
            };
            titleStack.Children.Add(_countBadge);
            DockPanel.SetDock(titleStack, Dock.Left);
            topRow.Children.Add(titleStack);

            _toggleRawBtn = CreateActionButton("编辑原文", ToggleRawMode);
            DockPanel.SetDock(_toggleRawBtn, Dock.Right);
            topRow.Children.Add(_toggleRawBtn);
            stack.Children.Add(topRow);

            // List view panel
            _listPanel = new StackPanel();
            _emptyText = new TextBlock
            {
                Text = _emptyHint,
                Foreground = new SolidColorBrush(Color.FromRgb(0x64, 0x74, 0x8B)),
                FontSize = 12.5,
                Margin = new Thickness(0, 4, 0, 8)
            };
            _entriesPanel = new StackPanel { Margin = new Thickness(0, 0, 0, 8) };

            var addDock = new DockPanel { LastChildFill = true };
            _addBtn = CreateActionButton("添加", CommitAdd);
            _addBtn.IsEnabled = false;
            _addBtn.Margin = new Thickness(8, 0, 0, 0);
            DockPanel.SetDock(_addBtn, Dock.Right);
            addDock.Children.Add(_addBtn);

            _addInput = new TextBox
            {
                Padding = new Thickness(8, 5, 8, 5),
                BorderBrush = new SolidColorBrush(Color.FromRgb(0xCB, 0xD5, 0xE1)),
                BorderThickness = new Thickness(1),
                ToolTip = placeholder
            };
            _addInput.TextChanged += (_, _) => _addBtn.IsEnabled = !string.IsNullOrWhiteSpace(_addInput.Text);
            _addInput.KeyDown += (_, e) =>
            {
                if (e.Key == Key.Enter)
                {
                    e.Handled = true;
                    CommitAdd();
                }
            };
            addDock.Children.Add(_addInput);

            _listPanel.Children.Add(_emptyText);
            _listPanel.Children.Add(_entriesPanel);
            _listPanel.Children.Add(addDock);
            stack.Children.Add(_listPanel);

            // Raw Markdown editor panel
            _rawPanel = new StackPanel { Visibility = Visibility.Collapsed };
            _conflictText = new TextBlock
            {
                Foreground = new SolidColorBrush(Color.FromRgb(0xEA, 0x58, 0x0C)),
                FontSize = 12,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 0, 0, 6),
                Visibility = Visibility.Collapsed
            };
            _rawEditor = new TextBox
            {
                FontFamily = MonoFont,
                FontSize = 12.5,
                AcceptsReturn = true,
                TextWrapping = TextWrapping.Wrap,
                MinHeight = 110,
                MaxHeight = 180,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                Padding = new Thickness(8, 6, 8, 6),
                BorderBrush = new SolidColorBrush(Color.FromRgb(0xCB, 0xD5, 0xE1)),
                BorderThickness = new Thickness(1)
            };
            var rawButtons = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                HorizontalAlignment = HorizontalAlignment.Right,
                Margin = new Thickness(0, 8, 0, 0)
            };
            var cancelRawBtn = CreateActionButton("取消", () => SetRawMode(false));
            cancelRawBtn.Margin = new Thickness(0, 0, 6, 0);
            var saveRawBtn = CreateActionButton("保存", SaveRaw);
            saveRawBtn.Background = new SolidColorBrush(Color.FromRgb(0x25, 0x63, 0xEB));
            saveRawBtn.Foreground = Brushes.White;
            saveRawBtn.BorderBrush = new SolidColorBrush(Color.FromRgb(0x25, 0x63, 0xEB));
            rawButtons.Children.Add(cancelRawBtn);
            rawButtons.Children.Add(saveRawBtn);

            _rawPanel.Children.Add(_conflictText);
            _rawPanel.Children.Add(_rawEditor);
            _rawPanel.Children.Add(rawButtons);
            stack.Children.Add(_rawPanel);

            Root.Child = stack;
        }

        public void RenderEntries(IReadOnlyList<string> entries)
        {
            _countBadge.Text = $"({entries.Count})";
            _entriesPanel.Children.Clear();
            _emptyText.Visibility = entries.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

            for (int i = 0; i < entries.Count; i++)
            {
                string entryText = entries[i];
                var row = new DockPanel { LastChildFill = true, Margin = new Thickness(0, 3, 0, 3) };

                var delBtn = new Button
                {
                    Content = "×",
                    Width = 22,
                    Height = 22,
                    Background = Brushes.Transparent,
                    BorderThickness = new Thickness(0),
                    Foreground = new SolidColorBrush(Color.FromRgb(0x64, 0x74, 0x8B)),
                    FontSize = 14,
                    Cursor = Cursors.Hand,
                    ToolTip = "删除此条记忆",
                    VerticalAlignment = VerticalAlignment.Top
                };
                delBtn.Click += (_, _) => _owner.Controller?.DeleteMemoryEntryMatching(entryText, _file);
                DockPanel.SetDock(delBtn, Dock.Right);
                row.Children.Add(delBtn);

                var bullet = new TextBlock
                {
                    Text = "•",
                    Foreground = new SolidColorBrush(Color.FromRgb(0x94, 0xA3, 0xB8)),
                    Margin = new Thickness(0, 0, 8, 0),
                    VerticalAlignment = VerticalAlignment.Top
                };
                DockPanel.SetDock(bullet, Dock.Left);
                row.Children.Add(bullet);

                var txt = new TextBox
                {
                    Text = entryText,
                    IsReadOnly = true,
                    Background = Brushes.Transparent,
                    BorderThickness = new Thickness(0),
                    TextWrapping = TextWrapping.Wrap,
                    Foreground = new SolidColorBrush(Color.FromRgb(0x1E, 0x29, 0x3B)),
                    FontSize = 13
                };
                row.Children.Add(txt);
                _entriesPanel.Children.Add(row);

                if (i < entries.Count - 1)
                {
                    _entriesPanel.Children.Add(new Border
                    {
                        Height = 1,
                        Background = new SolidColorBrush(Color.FromRgb(0xF1, 0xF5, 0xF9)),
                        Margin = new Thickness(0, 2, 0, 2)
                    });
                }
            }
        }

        public void RefreshRawIfEditing()
        {
            if (!_isEditingRaw || _owner.Controller is not { } c)
                return;
            var loaded = c.ReadRawContentWithGeneration(_file);
            _rawEditor.Text = loaded.Content;
            _rawBaseGeneration = loaded.Generation;
            _conflictText.Visibility = Visibility.Collapsed;
        }

        public void ResetRawAfterClear()
        {
            if (!_isEditingRaw || _owner.Controller is not { } c)
                return;
            _rawEditor.Text = string.Empty;
            _rawBaseGeneration = c.ReadRawContentWithGeneration(_file).Generation;
            _conflictText.Visibility = Visibility.Collapsed;
        }

        private void ToggleRawMode() => SetRawMode(!_isEditingRaw);

        private void SetRawMode(bool editing)
        {
            _isEditingRaw = editing;
            if (editing && _owner.Controller is { } c)
            {
                var loaded = c.ReadRawContentWithGeneration(_file);
                _rawEditor.Text = loaded.Content;
                _rawBaseGeneration = loaded.Generation;
            }
            _conflictText.Visibility = Visibility.Collapsed;
            _listPanel.Visibility = editing ? Visibility.Collapsed : Visibility.Visible;
            _rawPanel.Visibility = editing ? Visibility.Visible : Visibility.Collapsed;
            _toggleRawBtn.Content = editing ? "返回列表" : "编辑原文";
        }

        private void CommitAdd()
        {
            string candidate = _addInput.Text;
            if (string.IsNullOrWhiteSpace(candidate))
                return;
            var controller = _owner.Controller;
            if (controller is null)
                return;
            try
            {
                controller.AddMemoryEntry(candidate, _file);
                _addInput.Text = string.Empty;
            }
            catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException)
            {
                _conflictText.Text = $"添加失败：{ex.Message}";
                _conflictText.Visibility = Visibility.Visible;
            }
        }

        private void SaveRaw()
        {
            var controller = _owner.Controller;
            if (controller is null)
                return;

            string draft = _rawEditor.Text ?? string.Empty;
            int byteCount = System.Text.Encoding.UTF8.GetByteCount(draft);
            int maxBytes = controller.VfsMemory.MaxFileBytes;
            if (byteCount > maxBytes)
            {
                _conflictText.Text = $"内容超出大小上限（{byteCount:N0} / {maxBytes:N0} 字节），已保留草稿，请精简后再保存。";
                _conflictText.Visibility = Visibility.Visible;
                return;
            }

            try
            {
                bool saved = controller.SaveRawContent(draft, _file, _rawBaseGeneration);
                if (saved)
                {
                    SetRawMode(false);
                }
                else
                {
                    var latest = controller.ReadRawContentWithGeneration(_file);
                    _rawBaseGeneration = latest.Generation;
                    // Preserve the user's draft rather than overwriting it on conflict; next click saves over latest generation.
                    _conflictText.Text = "该文件已在后台更新，已保留你的当前草稿；再次点击「保存」将覆盖最新磁盘版本，或点击「取消」放弃修改。";
                    _conflictText.Visibility = Visibility.Visible;
                }
            }
            catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException)
            {
                _conflictText.Text = $"保存失败（已保留草稿）：{ex.Message}";
                _conflictText.Visibility = Visibility.Visible;
            }
        }
    }
}
