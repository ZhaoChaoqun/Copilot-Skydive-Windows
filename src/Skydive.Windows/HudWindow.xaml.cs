using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Threading;
using Skydive.Core;

namespace Skydive.Windows;

public enum SkydiveHudMode
{
    IdleCapsule,
    Composing,
    ListeningOrb,
    WorkingOrb
}

public partial class HudWindow : Window
{
    internal MainWindow Panel { get; }
    private AssistantPane Assistant => Panel.Assistant;
    private readonly DesktopAgentHost? _agentHost;
    private GlobalHotKeyManager? _hotKeys;
    private TrayController? _tray;
    private TranscriptFeedbackWindow? _transcriptFeedbackWindow;
    private TranscriptHudSnapshot _latestTranscriptFeedback;
    private bool _isLayoutTransitioning;
    private readonly SkydiveAudioLevelEma _audioEma = new(alpha: 0.25);
    private readonly AudioMeterModel _audioMeter = new();
    private readonly DispatcherTimer _orbFrameTimer;
    private readonly Stopwatch _orbClock = Stopwatch.StartNew();
    private bool _agentBusy;
    private bool _agentVoiceActive;
    private bool _agentVoiceMuted;
    private bool _agentVoiceDormant;
    private bool _orbHovered;
    private bool _orbWorkingVisual;
    private bool _orbRotating;
    private SkydiveOrbRenderCadence _currentOrbCadence = SkydiveOrbRenderCadence.Paused;
    private DateTimeOffset _lastEscUtc = DateTimeOffset.MinValue;
    private double _center;
    private double _anchorTop;
    private ulong _layoutTransitionGeneration;
    private bool _panelClosed;
    private Point _orbDownPos;
    private bool _orbDragged;
    private nint _hwnd;

    private static readonly SolidColorBrush IdleBorderBrush = Freeze(new SolidColorBrush(Color.FromArgb(0xE8, 0xFF, 0xFF, 0xFF)));
    private static readonly SolidColorBrush FocusBorderBrush = Freeze(new SolidColorBrush(Color.FromRgb(0x3B, 0x82, 0xF6)));
    private static readonly Color ListeningHaloColor = Color.FromRgb(0x29, 0xC7, 0xFF);
    private static readonly Color WorkingHaloColor = Color.FromRgb(0x6B, 0x80, 0xFF);
    private static readonly Color MutedHaloColor = Color.FromRgb(0x8F, 0x99, 0xAD);

    public HudWindow() : this(null) { }

    internal HudWindow(AssistantPane? assistant)
    {
        var work = SystemParameters.WorkArea;
        _center = work.Left + work.Width / 2;
        InitializeComponent();
        _orbFrameTimer = new DispatcherTimer(DispatcherPriority.Render, Dispatcher)
        {
            Interval = TimeSpan.FromSeconds(1.0 / SkydiveOrbRenderCadence.ActiveFps)
        };
        _orbFrameTimer.Tick += OnOrbFrameTick;
        _anchorTop = work.Top + 8;
        Top = _anchorTop;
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
        Assistant.StopButton.IsEnabledChanged += (_, _) => SyncHudMode();
        DependencyPropertyDescriptor.FromProperty(VisibilityProperty, typeof(UIElement))
            ?.AddValueChanged(Assistant.VoiceStrip, (_, _) => SyncHudMode());
        Draft.TextChanged += (_, _) => UpdateActions();
        StateChanged += (_, _) =>
        {
            if (WindowState == WindowState.Minimized)
            {
                Assistant.StopVoice();
                if (_agentHost is { VoiceActive: true })
                    _ = _agentHost.StopVoiceAsync();
            }
        };

        // Mount full Desktop Agent Host, Global Hotkeys, and System Tray for normal production startup
        // (isolated test harnesses inject a custom AssistantPane).
        if (assistant == null)
        {
            _agentHost = new DesktopAgentHost(Dispatcher);
            _agentHost.ComposerBoundsProvider = GetPhysicalBounds;
            _agentHost.SnapshotChanged += OnAgentSnapshotChanged;
            _agentHost.TranscriptFeedbackChanged += feedback => Dispatcher.InvokeAsync(() => ApplyTranscriptFeedback(feedback));
            _agentHost.LiveMessageChanged += message => Dispatcher.InvokeAsync(() => ShowAgentMessage(message, isError: false));
            _agentHost.ErrorMessageChanged += message => Dispatcher.InvokeAsync(() => ShowAgentMessage(message, isError: true));
            _agentHost.AnswerStyleChanged += style => Dispatcher.InvokeAsync(() => ApplyAnswerStyle(style));
            _agentHost.AudioLevelChanged += (rms, peak) => Dispatcher.InvokeAsync(() => UpdateAudioReactivity(rms, peak));
            _agentHost.VoiceDormancyChanged += dormant => Dispatcher.InvokeAsync(() => SetVoiceDormant(dormant));
            SourceInitialized += OnHudSourceInitialized;
        }
        else
        {
            AgentModeMenuItem.IsChecked = false;
            AgentModeMenuItem.IsEnabled = false;
        }
    }

    private static T Freeze<T>(T freezable) where T : Freezable
    {
        freezable.Freeze();
        return freezable;
    }

    private bool UseDesktopAgent => _agentHost != null && _agentHost.DesktopAgentMode;

    private void OnHudSourceInitialized(object? sender, EventArgs e)
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        Volatile.Write(ref _hwnd, hwnd);
        bool overlayCapturable = _agentHost?.OverlayCapturable ?? ScreenCaptureService.DefaultOverlayCapturable;
        if (hwnd != 0)
            ScreenCaptureService.ApplyOverlayCaptureAffinity(hwnd, overlayCapturable);

        if (_agentHost == null) return;

        _hotKeys = new GlobalHotKeyManager();
        _hotKeys.VoiceHotKeyPressed += () => Dispatcher.InvokeAsync(async () => await HandleSpeakAsync());
        _hotKeys.ComposeHotKeyPressed += () => Dispatcher.InvokeAsync(() =>
        {
            _agentHost.RememberExternalForeground();
            if (_agentHost.DesktopAgentMode) _agentHost.PreWarmOnUserIntent(includeScreen: false);
            if (!IsVisible) Show();
            Activate();
            SetEditor(true);
        });
        _hotKeys.EmergencyStopPressed += () => Dispatcher.InvokeAsync(async () => await HandleStopAsync());
        var report = _hotKeys.Register(this);

        _tray = new TrayController(
            this,
            desktopAgentModeEnabled: _agentHost.DesktopAgentMode,
            overlayCapturable: _agentHost.OverlayCapturable,
            clickEffectStyle: _agentHost.ClickEffectStyle);
        _tray.UpdateHotKeyLabels(report.VoiceToggle.ActiveCombo, report.TextCompose.ActiveCombo);
        _tray.ToggleHudRequested += () => Dispatcher.InvokeAsync(() =>
        {
            if (IsVisible) Hide();
            else { Show(); Activate(); }
        });
        _tray.VoiceToggleRequested += () => Dispatcher.InvokeAsync(async () => await HandleSpeakAsync());
        _tray.QuickComposeRequested += () => Dispatcher.InvokeAsync(() =>
        {
            _agentHost.RememberExternalForeground();
            if (_agentHost.DesktopAgentMode) _agentHost.PreWarmOnUserIntent(includeScreen: false);
            if (!IsVisible) Show();
            Activate();
            SetEditor(true);
        });
        _tray.DesktopAgentModeToggled += enabled => Dispatcher.InvokeAsync(() => SetAgentMode(enabled));
        _tray.OverlayCapturableToggled += enabled => Dispatcher.InvokeAsync(() => ApplyCaptureAffinity(enabled));
        _tray.CursorSpeedSelected += preset => Dispatcher.InvokeAsync(() => _agentHost.CursorSpeed = preset);
        _tray.ClickEffectStyleSelected += style => Dispatcher.InvokeAsync(() => _agentHost.SetClickEffectStyle(style, persist: true));
        _tray.PreviewClickEffectRequested += () => Dispatcher.InvokeAsync(() => _agentHost.PreviewClickEffect());
        _tray.DisplaySelectionChanged += hMonitor => Dispatcher.InvokeAsync(() => _agentHost.TargetMonitorHandle = hMonitor);
        _tray.EmergencyStopRequested += () => Dispatcher.InvokeAsync(async () => await HandleStopAsync());
        _tray.ClearOverlaysRequested += () => Dispatcher.InvokeAsync(() => _ = _agentHost.ClearOverlaysAsync());
        _tray.OpenMemoryNotesRequested += () => Dispatcher.InvokeAsync(() => _agentHost.OpenMemoryNotesWindow());
        _tray.OpenLogsRequested += () => Dispatcher.InvokeAsync(() => _agentHost.OpenLogsAndReplayFolder());
        _tray.OpenFullPanelRequested += () => Dispatcher.InvokeAsync(() => OpenPanel());
        _tray.ExitRequested += () => Dispatcher.InvokeAsync(Close);
    }

    public void ApplyCaptureAffinity(bool capturable)
    {
        void ApplyOnUi()
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd != 0)
                ScreenCaptureService.ApplyOverlayCaptureAffinity(hwnd, capturable);
            if (_agentHost != null)
                _agentHost.OverlayCapturable = capturable;
            _transcriptFeedbackWindow?.ApplyCaptureAffinity(capturable);
            if (_tray != null)
                _tray.OverlayCapturable = capturable;
        }

        if (Dispatcher.CheckAccess())
            ApplyOnUi();
        else if (!Dispatcher.HasShutdownStarted && !Dispatcher.HasShutdownFinished)
            Dispatcher.Invoke(ApplyOnUi);
    }

    private void OnAgentSnapshotChanged(AgentHudSnapshot snapshot) =>
        Dispatcher.InvokeAsync(() => ApplyAgentSnapshot(snapshot));

    internal void ApplyAgentSnapshot(AgentHudSnapshot snapshot)
    {
        _agentBusy = snapshot.State is AgentSessionState.Thinking or AgentSessionState.Executing or AgentSessionState.Observing;
        _agentVoiceActive = snapshot.VoiceActive;

        string compactLabel = snapshot.State switch
        {
            AgentSessionState.Thinking => "Thinking…",
            AgentSessionState.Executing => "Working…",
            AgentSessionState.Observing => "Observing…",
            _ when snapshot.VoiceActive => "Listening",
            _ => snapshot.StatusText
        };

        AgentPillStatus.Text = compactLabel;
        AgentPillStatus.ToolTip = snapshot.StatusText;
        DraftPlaceholder.Text = snapshot.VoiceActive ? "Talk or type" : "Control computer";

        if (!_agentVoiceActive && !_agentBusy)
            UpdateAudioReactivity(0, 0);

        _tray?.UpdateTooltip($"Skydive · {snapshot.StatusText}");
        SyncHudMode();
    }

    /// <summary>
    /// Returns the live HUD window exclusion rect in physical desktop pixels (thread-safe via Win32 GetWindowRect),
    /// injected into Tier-2 TurnHeaders so drawings/labels avoid overlapping the HUD (macOS 097d991).
    /// </summary>
    public PixelRect? GetPhysicalBounds()
    {
        try
        {
            nint hwnd = Volatile.Read(ref _hwnd);
            if (hwnd != 0)
            {
                if (!IsWindowVisible(hwnd) || !GetWindowRect(hwnd, out var cachedRc))
                    return null;
                return PixelRect.TryEnclose(cachedRc.Left, cachedRc.Top, cachedRc.Right, cachedRc.Bottom, out var cachedBounds) && cachedBounds.IsValid
                    ? cachedBounds
                    : null;
            }

            hwnd = Dispatcher.CheckAccess()
                ? (IsVisible ? new WindowInteropHelper(this).Handle : 0)
                : Dispatcher.Invoke(() => IsVisible ? new WindowInteropHelper(this).Handle : 0);
            if (hwnd == 0 || !GetWindowRect(hwnd, out var rc))
                return null;
            return PixelRect.TryEnclose(rc.Left, rc.Top, rc.Right, rc.Bottom, out var bounds) && bounds.IsValid
                ? bounds
                : null;
        }
        catch
        {
            return null;
        }
    }

    internal SkydiveOrbRenderCadence CurrentOrbCadence => _currentOrbCadence;
    internal bool IsOrbAnimationTimerRunning => _orbFrameTimer.IsEnabled;
    internal double CurrentOrbSmoothedAudioForTesting => _audioEma.Smoothed;
    internal Rect CurrentHudBoundsForTesting => new(Left, Top, ActualWidth, ActualHeight);
    internal double AnchorCenterXForTesting => _center;
    internal double AnchorTopYForTesting => _anchorTop;
    internal SkydiveHudMode CurrentHudModeForTesting
    {
        get
        {
            if (Editor.Visibility == Visibility.Visible)
                return SkydiveHudMode.Composing;
            if (ActiveOrbHost.Visibility == Visibility.Visible)
                return _orbWorkingVisual ? SkydiveHudMode.WorkingOrb : SkydiveHudMode.ListeningOrb;
            return SkydiveHudMode.IdleCapsule;
        }
    }
    internal TranscriptFeedbackWindow EnsureTranscriptFeedbackWindowForTesting() =>
        EnsureTranscriptFeedbackWindowOnUi();
    internal bool IsTranscriptFeedbackVisibleForTesting =>
        _transcriptFeedbackWindow?.IsVisible ?? false;
    internal void ApplyTranscriptFeedbackForTesting(TranscriptHudSnapshot snapshot) =>
        ApplyTranscriptFeedback(snapshot);
    internal void SetEditorForTesting(bool open) => SetEditor(open);

    internal void ApplyAudioLevelForTesting(float rms, float peak) => UpdateAudioReactivity(rms, peak);
    internal void SetVoiceDormantForTesting(bool dormant) => SetVoiceDormant(dormant);
    internal void SetVoiceMutedForTesting(bool muted)
    {
        _agentVoiceMuted = muted;
        SyncHudMode();
    }
    internal void SetOrbHoveredForTesting(bool hovered)
    {
        _orbHovered = hovered;
        RefreshOrbCadenceAndFrame();
    }

    private void SetVoiceDormant(bool dormant)
    {
        bool effective = dormant && _agentVoiceActive;
        if (_agentVoiceDormant == effective)
            return;
        _agentVoiceDormant = effective;
        RefreshOrbCadenceAndFrame();
    }

    private void UpdateAudioReactivity(double rms, double peak)
    {
        if (ActiveOrbHost.Visibility != Visibility.Visible)
        {
            _audioMeter.Reset();
            _audioEma.Reset();
            _currentOrbCadence = SkydiveOrbRenderCadence.Paused;
            if (_orbFrameTimer.IsEnabled)
                _orbFrameTimer.Stop();
            return;
        }

        // Deadband & peak-only suppression via AudioMeterModel (PR #26):
        // unchanged RMS or sub-0.005 room silence emits zero redundant visual invalidations.
        if (!_audioMeter.Update((float)rms, (float)peak))
            return;

        RefreshOrbCadenceAndFrame();
    }

    private void RefreshOrbCadenceAndFrame()
    {
        if (ActiveOrbHost.Visibility != Visibility.Visible)
        {
            _currentOrbCadence = SkydiveOrbRenderCadence.Paused;
            if (_orbFrameTimer.IsEnabled)
                _orbFrameTimer.Stop();
            _audioEma.Reset(0.0);
            return;
        }

        SkydiveOrbState orbState = _orbWorkingVisual ? SkydiveOrbState.Working : SkydiveOrbState.Listening;
        bool isMuted = !_orbWorkingVisual && _agentVoiceMuted;
        var cadence = SkydiveOrbRenderCadence.Resolve(
            orbState: orbState,
            isMuted: isMuted,
            isHovered: _orbHovered,
            audioLevel: _audioMeter.AudioRms,
            isDormant: _agentVoiceDormant);
        _currentOrbCadence = cadence;

        if (cadence.IsPaused)
        {
            if (_orbFrameTimer.IsEnabled)
                _orbFrameTimer.Stop();

            // PR #26: unconditionally reset EMA smoother to 0.0 when paused so muted/silent/dormant
            // states never leave a frozen partial halo or acoustic ripple ring.
            _ = SkydiveOrbRenderCadence.ResolveSmoothedAudioLevel(
                _audioEma,
                _audioMeter.AudioRms,
                reactsToAudioLevel: !_orbWorkingVisual && !isMuted,
                cadence: cadence);

            ListeningOrbScale.ScaleX = ListeningOrbScale.ScaleY = 1.0;
            OrbImageScale.ScaleX = OrbImageScale.ScaleY = 1.0;
            OrbHaloScale.ScaleX = OrbHaloScale.ScaleY = 1.0;
            OrbRippleScale.ScaleX = OrbRippleScale.ScaleY = 1.0;
            OrbHalo.Opacity = _orbWorkingVisual ? 0.30 : (isMuted ? 0.12 : 0.24);
            OrbRippleRing.Opacity = (_orbWorkingVisual || isMuted) ? 0.0 : 0.25;
            Dot1Scale.ScaleY = Dot2Scale.ScaleY = Dot3Scale.ScaleY = 1.0;
            return;
        }

        var interval = cadence.MinimumInterval ?? TimeSpan.FromSeconds(1.0 / SkydiveOrbRenderCadence.QuietBreathingFps);
        if (_orbFrameTimer.Interval != interval)
            _orbFrameTimer.Interval = interval;
        if (!_orbFrameTimer.IsEnabled)
            _orbFrameTimer.Start();

        RenderOrbFrameStep(cadence);
    }

    private void OnOrbFrameTick(object? sender, EventArgs e)
    {
        if (ActiveOrbHost.Visibility != Visibility.Visible || _currentOrbCadence.IsPaused)
        {
            _orbFrameTimer.Stop();
            return;
        }

        RenderOrbFrameStep(_currentOrbCadence);
    }

    private void RenderOrbFrameStep(SkydiveOrbRenderCadence cadence)
    {
        bool reactsToAudio = !_orbWorkingVisual && !_agentVoiceMuted;
        double level = SkydiveOrbRenderCadence.ResolveSmoothedAudioLevel(
            _audioEma,
            _audioMeter.AudioRms,
            reactsToAudioLevel: reactsToAudio,
            cadence: cadence);

        double t = _orbClock.Elapsed.TotalSeconds;
        if (_orbWorkingVisual)
        {
            double breath = 1.0 + 0.015 * Math.Sin(t * 3.1);
            OrbImageScale.ScaleX = OrbImageScale.ScaleY = breath;
            OrbHaloScale.ScaleX = OrbHaloScale.ScaleY = breath;
            OrbHalo.Opacity = 0.30;
            OrbRippleRing.Opacity = 0.0;
            Dot1Scale.ScaleY = Dot2Scale.ScaleY = Dot3Scale.ScaleY = 1.0;
            return;
        }

        double motionScale = 1.0 + 0.010 * Math.Sin(t * 2.2) + Math.Min(0.075, level * 0.085);
        ListeningOrbScale.ScaleX = ListeningOrbScale.ScaleY = 1.0 + level * 0.05;
        OrbImageScale.ScaleX = OrbImageScale.ScaleY = motionScale;
        OrbHaloScale.ScaleX = OrbHaloScale.ScaleY = motionScale;
        OrbHalo.Opacity = 0.22 + level * 0.20;
        OrbRippleScale.ScaleX = OrbRippleScale.ScaleY = 1.0 + level * 0.16;
        OrbRippleRing.Opacity = 0.25 + level * 0.55;
        Dot1Scale.ScaleY = 1.0 + level * 0.9;
        Dot2Scale.ScaleY = 1.0 + level * 1.5;
        Dot3Scale.ScaleY = 1.0 + level * 1.0;
    }

    /// <summary>
    /// Synchronizes the Hybrid Liquid Glass Capsule + 2-State Scheme B1 Crystal Orb HUD (macOS 1fa7bdf):
    /// - Idle / Composing: Liquid Glass capsule at 0fps (no animation timers).
    /// - Listening / Muted: `skydive_listening.png` crystal orb + EMA RMS ripple (or muted dimmed + corner badge).
    /// - Working: `skydive_responding.png` ribbon orb crossfaded in-place (`0.30s`) with smooth `9.5s/rev` rotation.
    /// </summary>
    private void SyncHudMode()
    {
        bool legacyVoice = Assistant.VoiceActive || Assistant.VoiceStrip.Visibility == Visibility.Visible;
        bool legacyBusy = Assistant.StopButton.IsEnabled;
        bool editing = Editor.Visibility == Visibility.Visible;
        bool activeOrb = !editing && (_agentVoiceActive || _agentBusy || legacyVoice || legacyBusy);
        bool isWorking = _agentBusy || legacyBusy;
        if (_agentHost is { VoiceActive: true })
            _agentVoiceMuted = _agentHost.VoiceMuted;
        else if (!_agentVoiceActive)
            _agentVoiceMuted = false;
        if (!_agentVoiceActive)
            _agentVoiceDormant = false;

        ActiveOrbHost.Visibility = activeOrb ? Visibility.Visible : Visibility.Collapsed;
        Bar.Visibility = activeOrb ? Visibility.Collapsed : Visibility.Visible;

        if (activeOrb)
        {
            bool pureDesktopAgentOrb = UseDesktopAgent && !legacyVoice && !legacyBusy;
            MicroPill.Visibility = pureDesktopAgentOrb ? Visibility.Collapsed : Visibility.Visible;
            bool useAgentPill = !pureDesktopAgentOrb && (_agentVoiceActive || _agentBusy) && !legacyVoice;
            AgentPillStatus.Visibility = useAgentPill ? Visibility.Visible : Visibility.Collapsed;
            WindowPermission.Visibility = legacyVoice ? Visibility.Visible : Visibility.Collapsed;
            StopButton.Visibility = Visibility.Visible;
            SyncSchemeB1OrbVisual(isWorking, isMuted: !isWorking && _agentVoiceMuted);
            RefreshOrbCadenceAndFrame();
        }
        else
        {
            StopWorkingOrbRotation();
            _orbFrameTimer.Stop();
            _currentOrbCadence = SkydiveOrbRenderCadence.Paused;
            _audioMeter.Reset();
            _audioEma.Reset();
            _orbHovered = false;
            OrbHoverOverlay.BeginAnimation(OpacityProperty, null);
            OrbHoverOverlay.Opacity = 0.0;
            OrbStageScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            OrbStageScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
            OrbStageScale.ScaleX = OrbStageScale.ScaleY = 1.0;
            MicroPill.Visibility = Visibility.Collapsed;
            AgentPillStatus.Visibility = Visibility.Collapsed;
            Bar.BorderBrush = editing ? FocusBorderBrush : IdleBorderBrush;
            Bar.BorderThickness = editing ? new Thickness(2.0) : new Thickness(1.2);
            Bar.Effect = (Effect)FindResource(editing ? "FocusGlow" : "GlassShadow");
        }

        UpdateActions();
        ReconcileHudLayoutSynchronously();
    }

    /// <summary>
    /// Synchronously resolves WPF layout &amp; top-center bounds whenever HUD mode changes
    /// (aligned with macOS PR #44 ComposerPanelController synchronous expansion on `.workingOrb -> .idleCapsule`),
    /// eliminating transient narrow orb clipping while keeping top-center anchor invariant.
    /// </summary>
    private void ReconcileHudLayoutSynchronously()
    {
        unchecked { _layoutTransitionGeneration++; }
        ulong generation = _layoutTransitionGeneration;
        _isLayoutTransitioning = true;

        if (IsVisible)
        {
            InvalidateMeasure();
            UpdateLayout();
            AlignHudAroundAnchor();
        }

        _isLayoutTransitioning = false;
        SyncTranscriptFeedbackWindow();

        _ = Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            if (_layoutTransitionGeneration != generation || !IsVisible)
                return;
            AlignHudAroundAnchor();
            SyncTranscriptFeedbackWindow();
        });
    }

    private TranscriptFeedbackWindow EnsureTranscriptFeedbackWindowOnUi()
    {
        if (_transcriptFeedbackWindow is null)
        {
            _transcriptFeedbackWindow = new TranscriptFeedbackWindow
            {
                Capturable = _agentHost?.OverlayCapturable ?? ScreenCaptureService.DefaultOverlayCapturable
            };
        }
        return _transcriptFeedbackWindow;
    }

    private void ApplyTranscriptFeedback(TranscriptHudSnapshot snapshot)
    {
        _latestTranscriptFeedback = snapshot;
        if (!_isLayoutTransitioning)
            SyncTranscriptFeedbackWindow();
    }

    private void SyncTranscriptFeedbackWindow()
    {
        if (_isLayoutTransitioning)
            return;

        SkydiveHudMode mode = CurrentHudModeForTesting;
        bool hasErrorCard = Card.Visibility == Visibility.Visible && !string.IsNullOrWhiteSpace(Reply.Text);
        if (!TranscriptFeedbackWindow.ShouldShow(IsVisible, mode, _latestTranscriptFeedback, hasErrorCard))
        {
            _transcriptFeedbackWindow?.SyncState(
                IsVisible,
                mode,
                _latestTranscriptFeedback,
                hasErrorCard,
                new Rect(Left, Top, Math.Max(0, ActualWidth), Math.Max(0, ActualHeight)),
                SystemParameters.WorkArea);
            return;
        }

        double width = ActualWidth > 0 ? ActualWidth : DesiredSize.Width;
        double height = ActualHeight > 0 ? ActualHeight : DesiredSize.Height;
        EnsureTranscriptFeedbackWindowOnUi().SyncState(
            IsVisible,
            mode,
            _latestTranscriptFeedback,
            hasErrorCard,
            new Rect(Left, Top, Math.Max(0, width), Math.Max(0, height)),
            SystemParameters.WorkArea);
    }

    private void AlignHudAroundAnchor()
    {
        double width = ActualWidth;
        if (!double.IsFinite(width) || width <= 0)
            return;

        var work = SystemParameters.WorkArea;
        double clampedLeft = Math.Clamp(_center - width / 2.0, work.Left, Math.Max(work.Left, work.Right - width));
        if (Math.Abs(Left - clampedLeft) > 0.25)
            Left = clampedLeft;
        if (double.IsFinite(_anchorTop) && Math.Abs(Top - _anchorTop) > 0.25)
            Top = _anchorTop;
    }

    private void SyncSchemeB1OrbVisual(bool isWorking, bool isMuted)
    {
        bool stateChanged = _orbWorkingVisual != isWorking;
        _orbWorkingVisual = isWorking;

        double targetListeningOpacity = isWorking ? 0.0 : (isMuted ? 0.66 : 1.0);
        double targetWorkingOpacity = isWorking ? 1.0 : 0.0;
        var fadeDuration = new Duration(TimeSpan.FromSeconds(stateChanged ? 0.30 : 0.20));

        ListeningOrbImage.BeginAnimation(OpacityProperty, new DoubleAnimation(targetListeningOpacity, fadeDuration));
        WorkingOrbImage.BeginAnimation(OpacityProperty, new DoubleAnimation(targetWorkingOpacity, fadeDuration));

        OrbHaloInner.Color = isWorking
            ? WorkingHaloColor
            : (isMuted ? MutedHaloColor : ListeningHaloColor);
        OrbHalo.Opacity = isWorking ? 0.30 : (isMuted ? 0.12 : 0.24);
        OrbRippleRing.Opacity = (!isWorking && !isMuted) ? 0.32 : 0.0;
        MutedBadge.Visibility = (!isWorking && isMuted) ? Visibility.Visible : Visibility.Collapsed;

        OrbStage.ToolTip = isWorking
            ? "点击中断当前任务 (双击 Esc) · 拖拽移动"
            : (isMuted ? "语音已静音 · 点击停止语音 · 拖拽移动" : "点击停止语音 · 拖拽移动 · 右键菜单");

        if (isWorking)
            StartWorkingOrbRotation();
        else
            StopWorkingOrbRotation();
    }

    private void StartWorkingOrbRotation()
    {
        if (_orbRotating) return;
        _orbRotating = true;
        double startAngle = WorkingOrbRotate.Angle % 360.0;
        var spin = new DoubleAnimation(startAngle, startAngle + 360.0, new Duration(TimeSpan.FromSeconds(9.5)))
        {
            RepeatBehavior = RepeatBehavior.Forever
        };
        Timeline.SetDesiredFrameRate(spin, (int)SkydiveOrbRenderCadence.ActiveFps);
        WorkingOrbRotate.BeginAnimation(RotateTransform.AngleProperty, spin);
    }

    private void StopWorkingOrbRotation()
    {
        if (!_orbRotating) return;
        _orbRotating = false;
        double currentAngle = WorkingOrbRotate.Angle % 360.0;
        WorkingOrbRotate.BeginAnimation(RotateTransform.AngleProperty, null);
        WorkingOrbRotate.Angle = currentAngle;
    }

    private void OrbMouseEnter(object sender, MouseEventArgs e)
    {
        _orbHovered = true;
        var dur = new Duration(TimeSpan.FromMilliseconds(180));
        OrbStageScale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(1.05, dur));
        OrbStageScale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(1.05, dur));
        OrbHoverOverlay.BeginAnimation(OpacityProperty, new DoubleAnimation(1.0, dur));
        RefreshOrbCadenceAndFrame();
    }

    private void OrbMouseLeave(object sender, MouseEventArgs e)
    {
        _orbHovered = false;
        var dur = new Duration(TimeSpan.FromMilliseconds(180));
        OrbStageScale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(1.0, dur));
        OrbStageScale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(1.0, dur));
        OrbHoverOverlay.BeginAnimation(OpacityProperty, new DoubleAnimation(0.0, dur));
        RefreshOrbCadenceAndFrame();
    }

    private void ApplyAnswerStyle(StyleAnswerAction style)
    {
        if (style.Reset)
        {
            Reply.Foreground = new SolidColorBrush(Color.FromRgb(0x0F, 0x17, 0x2A));
            Reply.FontSize = 13.5;
            Reply.FontWeight = FontWeights.Normal;
            return;
        }
        if (style.Size is > 8 and <= 48)
            Reply.FontSize = style.Size.Value;
        else if (style.Scale is > 0.5 and <= 3.0)
            Reply.FontSize = Math.Clamp(13.5 * style.Scale.Value, 10, 40);
        if (style.Bold is { } bold)
            Reply.FontWeight = bold ? FontWeights.SemiBold : FontWeights.Normal;
        if (!string.IsNullOrWhiteSpace(style.Color))
        {
            try
            {
                if (ColorConverter.ConvertFromString(style.Color) is Color parsed)
                    Reply.Foreground = new SolidColorBrush(parsed);
            }
            catch { }
        }
    }

    private void PlaceHud(object sender, SizeChangedEventArgs e)
    {
        var work = SystemParameters.WorkArea;
        Left = Math.Clamp(_center - e.NewSize.Width / 2, work.Left, Math.Max(work.Left, work.Right - e.NewSize.Width));
        if (double.IsFinite(_anchorTop) && Math.Abs(Top - _anchorTop) > 0.25)
            Top = _anchorTop;
    }

    private void DragOrb(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed) return;
        DragMove();
        _center = Left + ActualWidth / 2;
        _anchorTop = Top;
        SyncTranscriptFeedbackWindow();
    }

    private async void OrbMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed) return;
        double startLeft = Left;
        double startTop = Top;
        _orbDownPos = PointToScreen(e.GetPosition(this));
        _orbDragged = false;
        DragMove();
        var after = PointToScreen(Mouse.GetPosition(this));
        if (Math.Abs(Left - startLeft) > 2 || Math.Abs(Top - startTop) > 2 ||
            Math.Abs(after.X - _orbDownPos.X) > 4 || Math.Abs(after.Y - _orbDownPos.Y) > 4)
        {
            _orbDragged = true;
        }
        _center = Left + ActualWidth / 2;
        _anchorTop = Top;
        SyncTranscriptFeedbackWindow();
        if (!_orbDragged)
            await HandleStopAsync();
    }

    private void OrbMouseUp(object sender, MouseButtonEventArgs e) => _orbDragged = false;

    private void SetEditor(bool open)
    {
        if (open) _agentHost?.RememberExternalForeground();
        Editor.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        ComposeButton.Visibility = open ? Visibility.Collapsed : Visibility.Visible;
        SyncHudMode();
        if (!open) return;
        Draft.Focus();
        Draft.CaretIndex = Draft.Text.Length;
    }

    private void UpdateActions()
    {
        bool busy = Assistant.StopButton.IsEnabled || _agentBusy;
        bool hasDraft = !string.IsNullOrWhiteSpace(Draft.Text);
        More.IsEnabled = !busy;
        SendButton.Visibility = !busy && Editor.Visibility == Visibility.Visible && hasDraft
            ? Visibility.Visible : Visibility.Collapsed;
        Mic.Visibility = Editor.Visibility == Visibility.Visible && hasDraft
            ? Visibility.Collapsed : Visibility.Visible;
    }

    private void ShowMessage(string text)
    {
        if (!IsVisible) return;
        Reply.Text = text;
        Card.Visibility = text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        Reply.ScrollToEnd();
    }

    internal void ShowAgentMessage(string text, bool isError = false)
    {
        if (!IsVisible) return;
        bool legacyVoice = Assistant.VoiceActive || Assistant.VoiceStrip.Visibility == Visibility.Visible;
        bool legacyBusy = Assistant.StopButton.IsEnabled;
        bool showCard = text.Length > 0 &&
            (!UseDesktopAgent || legacyVoice || legacyBusy || isError || IsAgentErrorMessage(text));
        // Strictly enforce zero voice transcripts or non-error text leaking into top HUD Card/Reply in Desktop Agent mode.
        Reply.Text = showCard ? text : string.Empty;
        Card.Visibility = showCard ? Visibility.Visible : Visibility.Collapsed;
        if (showCard)
            Reply.ScrollToEnd();
        SyncTranscriptFeedbackWindow();
    }

    internal static bool IsAgentErrorMessage(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return false;
        return text.StartsWith("执行失败", StringComparison.Ordinal) ||
               text.StartsWith("无法启动语音", StringComparison.Ordinal) ||
               text.StartsWith("语音连接异常", StringComparison.Ordinal) ||
               text.StartsWith("检测到", StringComparison.Ordinal) ||
               text.StartsWith("麦克风设备", StringComparison.Ordinal) ||
               text.StartsWith("Error:", StringComparison.OrdinalIgnoreCase);
    }

    private void Compose(object sender, RoutedEventArgs e) => SetEditor(true);

    private async void Speak(object sender, RoutedEventArgs e) => await HandleSpeakAsync();

    private async Task HandleSpeakAsync()
    {
        if (UseDesktopAgent)
        {
            if (!_agentHost!.VoiceActive) SetEditor(false);
            try
            {
                await _agentHost.ToggleVoiceAsync();
            }
            catch (Exception error)
            {
                ShowAgentMessage(error is AssistantException ? error.Message : $"无法启动语音：{error.Message}", isError: true);
            }
            return;
        }

        if (!Assistant.VoiceActive) SetEditor(false);
        await Assistant.ToggleVoiceAsync();
    }

    private async void VoiceWindow(object sender, RoutedEventArgs e) =>
        await Assistant.ChooseVoiceWindowAsync(this);

    private async void Send(object sender, RoutedEventArgs e) => await SubmitAsync();

    internal async Task SubmitAsync()
    {
        if (Assistant.StopButton.IsEnabled || _agentBusy || string.IsNullOrWhiteSpace(Draft.Text)) return;

        if (UseDesktopAgent)
        {
            string prompt = Draft.Text.Trim();
            Draft.Clear();
            SetEditor(false);
            ShowAgentMessage("", isError: false);
            try
            {
                var report = await _agentHost!.SubmitTextAsync(prompt);
                if (report.StopReason is { } reason && reason.StartsWith("error:", StringComparison.Ordinal))
                    ShowAgentMessage($"执行失败：{reason[6..]}", isError: true);
                else if (!string.IsNullOrWhiteSpace(report.FinalSay))
                    ShowAgentMessage(report.FinalSay, isError: false);
                else if (report.Interrupted)
                    ShowAgentMessage("已停止当前任务。", isError: false);
            }
            catch (OperationCanceledException)
            {
                ShowAgentMessage("已停止当前任务。", isError: false);
            }
            catch (Exception error)
            {
                ShowAgentMessage(error is AssistantException ? error.Message : $"执行失败：{error.Message}", isError: true);
            }
            return;
        }

        await Assistant.SendAsync();
        if (IsVisible && Draft.IsEnabled && Editor.IsVisible) Draft.Focus();
    }

    private async void Stop(object sender, RoutedEventArgs e) => await HandleStopAsync();

    private async Task HandleStopAsync()
    {
        if (_agentHost != null && (_agentBusy || _agentHost.VoiceActive))
            await _agentHost.EmergencyStopAsync();
        if (Assistant.StopButton.IsEnabled || Assistant.VoiceActive)
            Assistant.StopCurrent();
        SyncHudMode();
    }

    private async void Collapse(object sender, RoutedEventArgs e)
    {
        if (Assistant.StopButton.IsEnabled || _agentBusy || _agentHost is { VoiceActive: true })
            await HandleStopAsync();
        ShowMessage("");
        SetEditor(false);
    }

    private async void OnKey(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            // Guard composing Esc so single Esc cleanly exits editor; require double-Esc (<=600ms) while Working (macOS 1fa7bdf).
            if (Editor.Visibility == Visibility.Visible)
            {
                SetEditor(false);
                return;
            }
            if (_agentBusy || Assistant.StopButton.IsEnabled)
            {
                var now = DateTimeOffset.UtcNow;
                if ((now - _lastEscUtc).TotalMilliseconds <= 600)
                {
                    _lastEscUtc = DateTimeOffset.MinValue;
                    await HandleStopAsync();
                }
                else
                {
                    _lastEscUtc = now;
                    AgentPillStatus.Text = "再按一次 Esc 中断";
                }
                return;
            }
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

    private void ToggleAgentMode(object sender, RoutedEventArgs e) =>
        SetAgentMode(AgentModeMenuItem.IsChecked);

    private void ToggleAgentModeFromContext(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem item)
            SetAgentMode(item.IsChecked);
    }

    private void SetAgentMode(bool enabled)
    {
        if (_agentHost == null) return;
        _agentHost.DesktopAgentMode = enabled;
        AgentModeMenuItem.IsChecked = enabled;
        if (Resources["HudContextMenu"] is ContextMenu ctx)
        {
            foreach (var ctxItem in ctx.Items.OfType<MenuItem>())
            {
                if (ctxItem.Name == "CtxAgentMode")
                {
                    ctxItem.IsChecked = enabled;
                    break;
                }
            }
        }
        if (_tray != null) _tray.DesktopAgentModeEnabled = enabled;
        SyncHudMode();
    }

    private void ClearOverlays(object sender, RoutedEventArgs e) => _ = _agentHost?.ClearOverlaysAsync();

    private void OpenMemoryNotes(object sender, RoutedEventArgs e) => _agentHost?.OpenMemoryNotesWindow();

    private void OpenLogs(object sender, RoutedEventArgs e) => _agentHost?.OpenLogsAndReplayFolder();

    private void ShowPanel(object sender, RoutedEventArgs e) => OpenPanel();
    private void Attach(object sender, RoutedEventArgs e) => OpenPanel(attach: true);
    private void Locate(object sender, RoutedEventArgs e) => OpenPanel(locate: true);

    private void Reset(object sender, RoutedEventArgs e)
    {
        _agentHost?.ResetConversation();
        Assistant.ResetConversation();
    }

    private void Exit(object sender, RoutedEventArgs e) => Close();

    internal void OpenPanel(bool locate = false, bool attach = false)
    {
        if (Assistant.StopButton.IsEnabled || _agentBusy) return;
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
        _orbFrameTimer.Stop();
        Volatile.Write(ref _hwnd, nint.Zero);
        SourceInitialized -= OnHudSourceInitialized;
        _transcriptFeedbackWindow?.Dispose();
        _transcriptFeedbackWindow = null;
        _tray?.Dispose();
        _tray = null;
        _hotKeys?.Dispose();
        _hotKeys = null;
        _agentHost?.Dispose();
        Assistant.StopVoice();
        Panel.Closed -= PanelClosed;
        Assistant.HudMessage -= ShowMessage;
        if (!_panelClosed) Panel.Close();
        base.OnClosed(e);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern bool IsWindowVisible(nint hwnd);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool GetWindowRect(nint hwnd, out NativeRect lpRect);
}
