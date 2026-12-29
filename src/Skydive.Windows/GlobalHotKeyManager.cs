using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace Skydive.Windows;

// WM_HOTKEY arms the reserved chord, but does not report key-up. Sample only at
// the trigger and acoustic onset; never poll for release or sample again at Final.
internal sealed class PushToTalkShortcut(Func<bool> chordDown)
{
    private int _armed;

    public bool Press(bool registered, bool injected, bool voiceActive)
    {
        bool accepted = registered && !injected && chordDown();
        Volatile.Write(ref _armed, accepted ? 1 : 0);
        return accepted && !voiceActive;
    }

    public bool HeldAtOnset(bool injected)
    {
        if (Volatile.Read(ref _armed) != 0 && !injected && chordDown())
            return true;
        Reset();
        return false;
    }

    public void Reset() => Volatile.Write(ref _armed, 0);
}

public enum HotKeyActionKind
{
    VoiceToggle,
    TextCompose,
    EmergencyStop
}

public readonly record struct HotKeyBinding(uint Modifiers, uint VirtualKey, string DisplayLabel);

public sealed record HotKeyConfig(
    HotKeyBinding VoiceToggle,
    HotKeyBinding TextCompose,
    HotKeyBinding EmergencyStop,
    HotKeyBinding? EmergencyStopFallback = null)
{
    public static HotKeyConfig Default { get; } = new(
        VoiceToggle: new HotKeyBinding(
            GlobalHotKeyManager.ModControl | GlobalHotKeyManager.ModAlt | GlobalHotKeyManager.ModNoRepeat,
            GlobalHotKeyManager.VkSpace,
            "Ctrl+Alt+Space"),
        TextCompose: new HotKeyBinding(
            GlobalHotKeyManager.ModControl | GlobalHotKeyManager.ModAlt | GlobalHotKeyManager.ModNoRepeat,
            GlobalHotKeyManager.VkK,
            "Ctrl+Alt+K"),
        EmergencyStop: new HotKeyBinding(
            GlobalHotKeyManager.ModControl | GlobalHotKeyManager.ModAlt | GlobalHotKeyManager.ModNoRepeat,
            GlobalHotKeyManager.VkEscape,
            "Ctrl+Alt+Escape"),
        EmergencyStopFallback: new HotKeyBinding(
            GlobalHotKeyManager.ModControl | GlobalHotKeyManager.ModAlt | GlobalHotKeyManager.ModNoRepeat,
            GlobalHotKeyManager.VkBack,
            "Ctrl+Alt+Backspace"));
}

public sealed record HotKeyEntryStatus(
    HotKeyActionKind Kind,
    bool Registered,
    string ActiveCombo,
    string RequestedCombo,
    bool UsedFallback,
    int Win32ErrorCode,
    string? DiagnosticMessage);

public sealed record HotKeyRegistrationReport(
    HotKeyEntryStatus VoiceToggle,
    HotKeyEntryStatus TextCompose,
    HotKeyEntryStatus EmergencyStop)
{
    public bool AllRegistered => VoiceToggle.Registered && TextCompose.Registered && EmergencyStop.Registered;

    public bool HasConflicts => !AllRegistered || EmergencyStop.UsedFallback;

    public IReadOnlyList<HotKeyEntryStatus> Entries => [VoiceToggle, TextCompose, EmergencyStop];

    public string FormatSummary()
    {
        var lines = new List<string>(3);
        foreach (var entry in Entries)
        {
            if (entry.Registered && !entry.UsedFallback)
                lines.Add($"{entry.Kind}: {entry.ActiveCombo} (OK)");
            else if (entry.Registered && entry.UsedFallback)
                lines.Add($"{entry.Kind}: {entry.ActiveCombo} (Fallback from {entry.RequestedCombo})");
            else
                lines.Add($"{entry.Kind}: FAILED ({entry.RequestedCombo}, err={entry.Win32ErrorCode})");
        }
        return string.Join("; ", lines);
    }
}

/// <summary>
/// Manages Win32 global hotkeys (RegisterHotKey/UnregisterHotKey) via an HwndSource WM_HOTKEY hook.
/// Never throws on hotkey conflicts; returns a structured HotKeyRegistrationReport instead.
/// </summary>
public sealed class GlobalHotKeyManager : IDisposable
{
    public const uint ModAlt = 0x0001;
    public const uint ModControl = 0x0002;
    public const uint ModShift = 0x0004;
    public const uint ModWin = 0x0008;
    public const uint ModNoRepeat = 0x4000;

    public const uint VkBack = 0x08;
    public const uint VkEscape = 0x1B;
    public const uint VkSpace = 0x20;
    public const uint VkK = 0x4B;

    private const int WmHotKey = 0x0312;
    private const int ErrorHotKeyAlreadyRegistered = 1409;

    private const int VoiceHotKeyId = 0x534B;
    private const int ComposeHotKeyId = 0x534C;
    private const int EmergencyStopHotKeyId = 0x534D;

    private readonly HashSet<int> _registeredIds = [];
    private HwndSource? _source;
    private nint _hwnd;
    private bool _ownsSource;
    private bool _hookAttached;
    private bool _disposed;

    public event Action? VoiceHotKeyPressed;
    public event Action? ComposeHotKeyPressed;
    public event Action? EmergencyStopPressed;

    public HotKeyRegistrationReport? LastReport { get; private set; }

    /// <summary>
    /// Registers global hotkeys against an internal message-only HwndSource on the calling UI thread.
    /// </summary>
    public HotKeyRegistrationReport Register(HotKeyConfig? config = null)
    {
        if (_disposed)
            return BuildDisposedReport(config ?? HotKeyConfig.Default);

        UnregisterAll();
        ReleaseSource();

        try
        {
            var parameters = new HwndSourceParameters("SkydiveGlobalHotKeySink")
            {
                Width = 0,
                Height = 0,
                PositionX = 0,
                PositionY = 0,
                WindowStyle = 0,
                ParentWindow = new nint(-3) // HWND_MESSAGE
            };
            var source = new HwndSource(parameters);
            _ownsSource = true;
            return RegisterCore(source, config ?? HotKeyConfig.Default);
        }
        catch (Exception ex)
        {
            var cfg = config ?? HotKeyConfig.Default;
            var report = BuildFailureReport(cfg, -1, $"Failed to create message-only hotkey window: {ex.Message}");
            LastReport = report;
            return report;
        }
    }

    /// <summary>
    /// Registers global hotkeys by attaching a WM_HOTKEY hook to an existing WPF Window's HwndSource.
    /// </summary>
    public HotKeyRegistrationReport Register(Window ownerWindow, HotKeyConfig? config = null)
    {
        ArgumentNullException.ThrowIfNull(ownerWindow);
        if (_disposed)
            return BuildDisposedReport(config ?? HotKeyConfig.Default);

        UnregisterAll();
        ReleaseSource();

        try
        {
            var hwnd = new WindowInteropHelper(ownerWindow).EnsureHandle();
            var source = HwndSource.FromHwnd(hwnd);
            if (source == null)
            {
                var cfg = config ?? HotKeyConfig.Default;
                var report = BuildFailureReport(cfg, -1, "Unable to obtain HwndSource for owner window.");
                LastReport = report;
                return report;
            }

            _ownsSource = false;
            return RegisterCore(source, config ?? HotKeyConfig.Default);
        }
        catch (Exception ex)
        {
            var cfg = config ?? HotKeyConfig.Default;
            var report = BuildFailureReport(cfg, -1, $"Failed to attach hotkey hook to window: {ex.Message}");
            LastReport = report;
            return report;
        }
    }

    /// <summary>
    /// Registers global hotkeys by attaching a WM_HOTKEY hook to an existing HwndSource.
    /// </summary>
    public HotKeyRegistrationReport Register(HwndSource source, HotKeyConfig? config = null)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (_disposed)
            return BuildDisposedReport(config ?? HotKeyConfig.Default);

        UnregisterAll();
        ReleaseSource();
        _ownsSource = false;
        return RegisterCore(source, config ?? HotKeyConfig.Default);
    }

    private HotKeyRegistrationReport RegisterCore(HwndSource source, HotKeyConfig cfg)
    {
        _source = source;
        _hwnd = source.Handle;

        if (_hwnd == nint.Zero || source.IsDisposed)
        {
            var failed = BuildFailureReport(cfg, -1, "Target HwndSource handle is invalid or already disposed.");
            LastReport = failed;
            return failed;
        }

        if (!_hookAttached)
        {
            _source.AddHook(WndProc);
            _hookAttached = true;
        }

        var voiceStatus = TryRegisterEntry(
            HotKeyActionKind.VoiceToggle,
            VoiceHotKeyId,
            cfg.VoiceToggle,
            fallback: null);

        var composeStatus = TryRegisterEntry(
            HotKeyActionKind.TextCompose,
            ComposeHotKeyId,
            cfg.TextCompose,
            fallback: null);

        var stopStatus = TryRegisterEntry(
            HotKeyActionKind.EmergencyStop,
            EmergencyStopHotKeyId,
            cfg.EmergencyStop,
            fallback: cfg.EmergencyStopFallback);

        var report = new HotKeyRegistrationReport(voiceStatus, composeStatus, stopStatus);
        LastReport = report;
        return report;
    }

    private HotKeyEntryStatus TryRegisterEntry(
        HotKeyActionKind kind,
        int id,
        HotKeyBinding primary,
        HotKeyBinding? fallback)
    {
        if (RegisterHotKey(_hwnd, id, primary.Modifiers, primary.VirtualKey))
        {
            _registeredIds.Add(id);
            return new HotKeyEntryStatus(
                kind,
                Registered: true,
                ActiveCombo: primary.DisplayLabel,
                RequestedCombo: primary.DisplayLabel,
                UsedFallback: false,
                Win32ErrorCode: 0,
                DiagnosticMessage: null);
        }

        int primaryErr = Marshal.GetLastPInvokeError();

        if (fallback is { } fb)
        {
            if (RegisterHotKey(_hwnd, id, fb.Modifiers, fb.VirtualKey))
            {
                _registeredIds.Add(id);
                return new HotKeyEntryStatus(
                    kind,
                    Registered: true,
                    ActiveCombo: fb.DisplayLabel,
                    RequestedCombo: primary.DisplayLabel,
                    UsedFallback: true,
                    Win32ErrorCode: primaryErr,
                    DiagnosticMessage: FormatFallbackMessage(primary.DisplayLabel, fb.DisplayLabel, primaryErr));
            }

            int fbErr = Marshal.GetLastPInvokeError();
            return new HotKeyEntryStatus(
                kind,
                Registered: false,
                ActiveCombo: string.Empty,
                RequestedCombo: primary.DisplayLabel,
                UsedFallback: false,
                Win32ErrorCode: fbErr,
                DiagnosticMessage: $"{FormatConflictMessage(primary.DisplayLabel, primaryErr)} Fallback {fb.DisplayLabel} also failed (Win32 error {fbErr}).");
        }

        return new HotKeyEntryStatus(
            kind,
            Registered: false,
            ActiveCombo: string.Empty,
            RequestedCombo: primary.DisplayLabel,
            UsedFallback: false,
            Win32ErrorCode: primaryErr,
            DiagnosticMessage: FormatConflictMessage(primary.DisplayLabel, primaryErr));
    }

    private static string FormatConflictMessage(string combo, int errorCode) =>
        errorCode == ErrorHotKeyAlreadyRegistered
            ? $"Hotkey {combo} is already registered by another application (Win32 error {errorCode})."
            : $"Failed to register hotkey {combo} (Win32 error {errorCode}).";

    private static string FormatFallbackMessage(string primaryCombo, string fallbackCombo, int primaryErr) =>
        primaryErr == ErrorHotKeyAlreadyRegistered
            ? $"Hotkey {primaryCombo} is already in use; fell back to {fallbackCombo}."
            : $"Hotkey {primaryCombo} failed (Win32 error {primaryErr}); fell back to {fallbackCombo}.";

    private static HotKeyRegistrationReport BuildFailureReport(HotKeyConfig cfg, int err, string reason) => new(
        new HotKeyEntryStatus(HotKeyActionKind.VoiceToggle, false, string.Empty, cfg.VoiceToggle.DisplayLabel, false, err, reason),
        new HotKeyEntryStatus(HotKeyActionKind.TextCompose, false, string.Empty, cfg.TextCompose.DisplayLabel, false, err, reason),
        new HotKeyEntryStatus(HotKeyActionKind.EmergencyStop, false, string.Empty, cfg.EmergencyStop.DisplayLabel, false, err, reason));

    private static HotKeyRegistrationReport BuildDisposedReport(HotKeyConfig cfg) =>
        BuildFailureReport(cfg, -1, "GlobalHotKeyManager has already been disposed.");

    private nint WndProc(nint hwnd, int msg, nint wParam, nint lParam, ref bool handled)
    {
        if (msg == WmHotKey)
        {
            int id = wParam.ToInt32();
            switch (id)
            {
                case VoiceHotKeyId:
                    handled = true;
                    VoiceHotKeyPressed?.Invoke();
                    break;
                case ComposeHotKeyId:
                    handled = true;
                    ComposeHotKeyPressed?.Invoke();
                    break;
                case EmergencyStopHotKeyId:
                    handled = true;
                    EmergencyStopPressed?.Invoke();
                    break;
            }
        }

        return nint.Zero;
    }

    public void UnregisterAll()
    {
        if (_hwnd != nint.Zero && _registeredIds.Count > 0)
        {
            foreach (int id in _registeredIds)
                UnregisterHotKey(_hwnd, id);
        }
        _registeredIds.Clear();
    }

    private void ReleaseSource()
    {
        if (_source != null)
        {
            if (_hookAttached && !_source.IsDisposed)
                _source.RemoveHook(WndProc);
            if (_ownsSource && !_source.IsDisposed)
                _source.Dispose();
        }

        _hookAttached = false;
        _ownsSource = false;
        _source = null;
        _hwnd = nint.Zero;
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;

        var dispatcher = _source?.Dispatcher;
        if (dispatcher != null && !dispatcher.CheckAccess() && !dispatcher.HasShutdownStarted && !dispatcher.HasShutdownFinished)
        {
            try
            {
                dispatcher.Invoke(() =>
                {
                    UnregisterAll();
                    ReleaseSource();
                });
                return;
            }
            catch
            {
                // Fall back to direct cleanup if dispatcher cannot service invoke.
            }
        }

        UnregisterAll();
        ReleaseSource();
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterHotKey(nint hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnregisterHotKey(nint hWnd, int id);
}
