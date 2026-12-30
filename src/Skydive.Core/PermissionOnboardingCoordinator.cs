using System.Text;
using System.Text.Json;

namespace Skydive.Core;

public enum OnboardingStep
{
    Welcome,
    Permissions,
    Ready,
    Running,
    Recovery
}

[Flags]
public enum OnboardingPermissionKind
{
    None = 0,
    Screen = 1 << 0,
    Microphone = 1 << 1
}

public enum LocalScreenProbeState
{
    Unknown,
    Verified,
    Denied,
    Unavailable,
    SkippedConversationOnly
}

public enum LocalMicrophoneProbeState
{
    Unknown,
    DeviceFoundUnverified,
    CaptureVerified,
    Denied,
    Unavailable
}

public sealed record LocalAccessProbeResult(
    LocalScreenProbeState Screen,
    LocalMicrophoneProbeState Microphone,
    string SummaryMessage,
    bool Superseded = false,
    bool TimedOut = false,
    bool SkippedBusy = false);

/// <summary>
/// Strictly minimal persisted onboarding preferences — NEVER stores permission grant status,
/// secrets, paths, or raw error messages.
/// </summary>
public sealed record OnboardingPersistedState(
    int Version,
    bool Completed,
    bool VoiceSkippedForTextOnly)
{
    public const int CurrentVersion = 1;
}

public interface IOnboardingStateStore
{
    OnboardingPersistedState? TryLoad();
    void Save(OnboardingPersistedState state);
    void Delete();
}

/// <summary>
/// Atomic same-directory temp-file store for <c>%LocalAppData%\CopilotSkydive\onboarding.json</c>.
/// </summary>
public sealed class FileOnboardingStateStore : IOnboardingStateStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true
    };

    private readonly string _filePath;

    public FileOnboardingStateStore(string? filePath = null)
    {
        _filePath = string.IsNullOrWhiteSpace(filePath)
            ? GetDefaultPath()
            : filePath;
    }

    public string FilePath => _filePath;

    public static string GetDefaultPath() =>
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "CopilotSkydive",
            "onboarding.json");

    public static bool HasExistingUserArtifacts(string? baseDirectory = null)
    {
        if (string.IsNullOrWhiteSpace(baseDirectory))
        {
            // P1 #7: Reuse canonical storage paths (ClickEffectPreferencesStore.DefaultSettingsFilePath,
            // VFSMemoryStore.DefaultRootDirectory / LegacyRootDirectory / LegacyDotCopilotRootDirectory)
            // so upgrading users with real settings.json or vfs/ are NEVER misclassified as brand-new installs!
            string defaultDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "CopilotSkydive");
            return File.Exists(ClickEffectPreferencesStore.DefaultSettingsFilePath) ||
                   Directory.Exists(VFSMemoryStore.DefaultRootDirectory) ||
                   Directory.Exists(VFSMemoryStore.LegacyRootDirectory) ||
                   Directory.Exists(VFSMemoryStore.LegacyDotCopilotRootDirectory) ||
                   File.Exists(Path.Combine(defaultDir, ".env")) ||
                   File.Exists(Path.Combine(defaultDir, "speaker-profiles.json")) ||
                   Directory.Exists(Path.Combine(defaultDir, "history"));
        }

        if (!Directory.Exists(baseDirectory))
            return false;

        return File.Exists(Path.Combine(baseDirectory, ".env")) ||
               File.Exists(Path.Combine(baseDirectory, "settings.json")) ||
               File.Exists(Path.Combine(baseDirectory, "speaker-profiles.json")) ||
               Directory.Exists(Path.Combine(baseDirectory, "vfs")) ||
               Directory.Exists(Path.Combine(baseDirectory, "memory")) ||
               Directory.Exists(Path.Combine(baseDirectory, "history"));
    }

    public OnboardingPersistedState? TryLoad()
    {
        try
        {
            if (!File.Exists(_filePath))
                return null;
            string json = File.ReadAllText(_filePath, Encoding.UTF8);
            var parsed = JsonSerializer.Deserialize<OnboardingPersistedState>(json, JsonOptions);
            if (parsed is null || parsed.Version != OnboardingPersistedState.CurrentVersion)
                return null;
            return parsed;
        }
        catch
        {
            return null;
        }
    }

    public void Save(OnboardingPersistedState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        string? dir = Path.GetDirectoryName(_filePath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        string tempPath = $"{_filePath}.{Guid.NewGuid():N}.tmp";
        try
        {
            string json = JsonSerializer.Serialize(
                state with { Version = OnboardingPersistedState.CurrentVersion },
                JsonOptions);
            File.WriteAllText(tempPath, json, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            File.Move(tempPath, _filePath, overwrite: true);
        }
        catch
        {
            TryDeleteQuietly(tempPath);
            throw;
        }
    }

    public void Delete() => TryDeleteQuietly(_filePath);

    private static void TryDeleteQuietly(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch
        {
            // Best-effort cleanup of temp/state file.
        }
    }
}

public sealed record OnboardingSnapshot(
    OnboardingStep Step,
    OnboardingPermissionKind MissingPermissions,
    LocalScreenProbeState ScreenState,
    LocalMicrophoneProbeState MicrophoneState,
    bool IsVerifying,
    bool VoiceSkippedForTextOnly,
    bool IsBypassed,
    bool CanComplete,
    bool ShouldPresentOnStartup,
    string StatusMessage,
    ulong OnboardingGeneration,
    ulong VerificationGeneration);

/// <summary>
/// Pure-Core Windows-native first-launch permissions onboarding &amp; runtime revocation recovery
/// state machine (aligned with macOS PR #138 <c>PermissionOnboardingCoordinator</c>).
/// Strictly zero background polling: probes execute ONLY on explicit user action.
/// </summary>
public sealed class PermissionOnboardingCoordinator : IDisposable
{
    private readonly object _gate = new();
    private readonly IOnboardingStateStore _store;
    private readonly Func<bool, CancellationToken, Task<LocalAccessProbeResult>> _probe;
    private readonly Action? _cancelActiveProbe;

    private OnboardingStep _step;
    private OnboardingPermissionKind _missingPermissions;
    private LocalScreenProbeState _screenState = LocalScreenProbeState.Unknown;
    private LocalMicrophoneProbeState _microphoneState = LocalMicrophoneProbeState.Unknown;
    private bool _isVerifying;
    private bool _voiceSkippedForTextOnly;
    private bool _completedPersisted;
    private bool _isBypassed;
    private bool _shouldPresentOnStartup;
    private string _statusMessage = string.Empty;
    private ulong _onboardingGeneration = 1;
    private ulong _verificationGeneration;
    private CancellationTokenSource? _activeVerifyCts;
    private bool _disposed;

    public event Action<OnboardingSnapshot>? SnapshotChanged;

    /// <summary>
    /// Raised strictly when runtime revocation enters <see cref="OnboardingStep.Recovery"/>;
    /// host decides whether to present non-activating immediately or defer until idle.
    /// </summary>
    public event Action<OnboardingSnapshot>? RecoveryRequested;

    public PermissionOnboardingCoordinator(
        IOnboardingStateStore store,
        Func<bool, CancellationToken, Task<LocalAccessProbeResult>> probe,
        Action? cancelActiveProbe = null,
        bool bypassRequested = false,
        Func<bool>? hasExistingUserArtifacts = null)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _probe = probe ?? throw new ArgumentNullException(nameof(probe));
        _cancelActiveProbe = cancelActiveProbe;

        // Bypass strictly BEFORE any disk read/write or device probe (QA, test harness, SKYDIVE_SKIP_ONBOARDING=1).
        if (bypassRequested)
        {
            _isBypassed = true;
            _completedPersisted = true;
            _step = OnboardingStep.Running;
            _shouldPresentOnStartup = false;
            return;
        }

        OnboardingPersistedState? persisted = _store.TryLoad();
        if (persisted is { Completed: true })
        {
            _completedPersisted = true;
            _voiceSkippedForTextOnly = persisted.VoiceSkippedForTextOnly;
            _step = OnboardingStep.Running;
            _shouldPresentOnStartup = false;
        }
        else if (persisted is null && hasExistingUserArtifacts?.Invoke() == true)
        {
            // Quiet upgrade migration for existing users who already have .env / memory / settings:
            // never interrupt upgrade with a surprise first-launch popup; menu still opens guide on demand.
            _completedPersisted = true;
            _step = OnboardingStep.Running;
            _shouldPresentOnStartup = false;
        }
        else
        {
            _voiceSkippedForTextOnly = persisted?.VoiceSkippedForTextOnly ?? false;
            _step = OnboardingStep.Welcome;
            _shouldPresentOnStartup = true;
            _statusMessage = "点击「检查本机权限」验证当前显示器和默认输入设备（截取单帧即弃，不录音、不上传）。";
        }
    }

    public OnboardingSnapshot Snapshot
    {
        get
        {
            lock (_gate)
                return BuildSnapshotLocked();
        }
    }

    public void AdvanceToPermissions()
    {
        OnboardingSnapshot? snap = null;
        lock (_gate)
        {
            if (_disposed)
                return;
            if (_step == OnboardingStep.Welcome)
            {
                _step = OnboardingStep.Permissions;
                snap = BuildSnapshotLocked();
            }
        }
        if (snap is not null)
            SnapshotChanged?.Invoke(snap);
    }

    public async Task<OnboardingSnapshot> VerifyPermissionsAsync(bool includeScreen, CancellationToken ct = default) =>
        (await VerifyPermissionsDetailedAsync(includeScreen, ct).ConfigureAwait(false)).Snapshot;

    /// <summary>
    /// Runs one single-flight, generation-fenced local probe via the host's canonical <c>LocalAccessCheck</c>.
    /// Returns <c>Applied = false</c> when the probe was superseded/cancelled so callers never display stale text.
    /// </summary>
    public async Task<(OnboardingSnapshot Snapshot, bool Applied)> VerifyPermissionsDetailedAsync(bool includeScreen, CancellationToken ct = default)
    {
        CancellationTokenSource? previousCts;
        CancellationTokenSource currentCts;
        ulong capturedOnboardGen;
        ulong capturedVerifyGen;
        OnboardingSnapshot startSnap;

        lock (_gate)
        {
            if (_disposed)
                return (BuildSnapshotLocked(), false);

            previousCts = _activeVerifyCts;
            currentCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            _activeVerifyCts = currentCts;
            capturedOnboardGen = _onboardingGeneration;
            capturedVerifyGen = ++_verificationGeneration;
            _isVerifying = true;
            if (_step == OnboardingStep.Welcome)
                _step = OnboardingStep.Permissions;
            _statusMessage = "正在检查本机屏幕访问与输入设备…";
            startSnap = BuildSnapshotLocked();
        }

        CancelQuietly(previousCts);
        SnapshotChanged?.Invoke(startSnap);

        LocalAccessProbeResult result;
        try
        {
            result = await _probe(includeScreen, currentCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            result = new LocalAccessProbeResult(
                LocalScreenProbeState.Unknown,
                LocalMicrophoneProbeState.Unknown,
                string.Empty,
                Superseded: true);
        }
        catch
        {
            result = new LocalAccessProbeResult(
                LocalScreenProbeState.Unavailable,
                LocalMicrophoneProbeState.Unavailable,
                "本机检查未完成，请检查显示器和输入设备后重试。");
        }
        finally
        {
            lock (_gate)
            {
                if (ReferenceEquals(_activeVerifyCts, currentCts))
                    _activeVerifyCts = null;
            }
            currentCts.Dispose();
        }

        OnboardingSnapshot? endSnap = null;
        bool applied = false;
        lock (_gate)
        {
            if (_disposed ||
                _onboardingGeneration != capturedOnboardGen ||
                _verificationGeneration != capturedVerifyGen)
            {
                return (BuildSnapshotLocked(), false);
            }

            _isVerifying = false;
            if (result.Superseded)
            {
                endSnap = BuildSnapshotLocked();
            }
            else if (result.SkippedBusy)
            {
                // P1 #5: Busy rejection did NOT run a probe — preserve existing ScreenState, MicrophoneState,
                // MissingPermissions, and Step intact (never overwrite confirmed Denied with Unavailable)!
                if (!string.IsNullOrWhiteSpace(result.SummaryMessage))
                    _statusMessage = result.SummaryMessage;
                applied = true;
                endSnap = BuildSnapshotLocked();
            }
            else
            {
                _screenState = result.Screen;
                // Codex P1 #3: Enumerating a default mic NEVER clears a confirmed WASAPI 0x80070005 denial;
                // only live CaptureStarted clears Denied -> CaptureVerified!
                if (_microphoneState == LocalMicrophoneProbeState.Denied &&
                    result.Microphone == LocalMicrophoneProbeState.DeviceFoundUnverified)
                {
                    // Preserve Denied until real capture succeeds or user chooses text-only skip.
                }
                else
                {
                    _microphoneState = result.Microphone;
                }

                _statusMessage = result.SummaryMessage;
                RecomputeStepLocked();
                applied = true;
                endSnap = BuildSnapshotLocked();
            }
        }

        if (endSnap is not null)
            SnapshotChanged?.Invoke(endSnap);
        return (endSnap ?? Snapshot, applied);
    }

    public void InvalidatePendingVerification() =>
        InvalidateVerificationCore(clearVerifiedScreenEvidence: false);

    /// <summary>
    /// P1 #4: Invalidates pending verification AND revokes prior positive WGC <see cref="LocalScreenProbeState.Verified"/>
    /// evidence when switching target displays or desktop sessions so an unverified display cannot inherit another display's Ready state!
    /// </summary>
    public void InvalidateScreenVerification() =>
        InvalidateVerificationCore(clearVerifiedScreenEvidence: true);

    private void InvalidateVerificationCore(bool clearVerifiedScreenEvidence)
    {
        CancellationTokenSource? previousCts;
        OnboardingSnapshot? snap = null;
        lock (_gate)
        {
            if (_disposed)
                return;
            previousCts = _activeVerifyCts;
            _activeVerifyCts = null;
            _verificationGeneration++;
            bool changed = _isVerifying;
            _isVerifying = false;
            if (clearVerifiedScreenEvidence && _screenState == LocalScreenProbeState.Verified)
            {
                _screenState = LocalScreenProbeState.Unknown;
                RecomputeStepLocked();
                changed = true;
            }
            if (changed)
                snap = BuildSnapshotLocked();
        }
        CancelQuietly(previousCts);
        _cancelActiveProbe?.Invoke();
        if (snap is not null)
            SnapshotChanged?.Invoke(snap);
    }

    /// <summary>
    /// Skips microphone setup for text-only interaction without altering screen/desktop control permissions.
    /// </summary>
    public OnboardingSnapshot SkipVoiceForTextOnly()
    {
        OnboardingSnapshot snap;
        bool shouldPersist;
        bool completedValue;
        lock (_gate)
        {
            if (_disposed)
                return BuildSnapshotLocked();
            _voiceSkippedForTextOnly = true;
            _missingPermissions &= ~OnboardingPermissionKind.Microphone;
            _statusMessage = "已跳过语音设置，仅使用文字输入（随时可在菜单中开启语音）。";
            RecomputeStepLocked();
            shouldPersist = !_isBypassed;
            completedValue = _completedPersisted;
            snap = BuildSnapshotLocked();
        }
        if (shouldPersist)
            SaveQuietly(new OnboardingPersistedState(OnboardingPersistedState.CurrentVersion, completedValue, VoiceSkippedForTextOnly: true));
        SnapshotChanged?.Invoke(snap);
        return snap;
    }

    /// <summary>
    /// Marks onboarding complete ONLY when positive verification criteria are satisfied (or text-only + verified/conversation-only screen).
    /// </summary>
    public bool TryCompleteOnboarding(out OnboardingSnapshot snapshot)
    {
        bool completedNow = false;
        bool shouldPersist = false;
        bool voiceSkipped = false;
        lock (_gate)
        {
            if (_disposed)
            {
                snapshot = BuildSnapshotLocked();
                return false;
            }
            if (!CanCompleteLocked())
            {
                snapshot = BuildSnapshotLocked();
                return false;
            }
            _completedPersisted = true;
            _shouldPresentOnStartup = false;
            _missingPermissions = OnboardingPermissionKind.None;
            _step = OnboardingStep.Running;
            completedNow = true;
            shouldPersist = !_isBypassed;
            voiceSkipped = _voiceSkippedForTextOnly;
            snapshot = BuildSnapshotLocked();
        }
        if (shouldPersist)
            SaveQuietly(new OnboardingPersistedState(OnboardingPersistedState.CurrentVersion, Completed: true, VoiceSkippedForTextOnly: voiceSkipped));
        if (completedNow)
            SnapshotChanged?.Invoke(snapshot);
        return completedNow;
    }

    /// <summary>
    /// Records runtime WGC or WASAPI 0x80070005 denial strictly AFTER host synchronous revocation/stop completes.
    /// </summary>
    public OnboardingSnapshot ReportRuntimeRevocation(OnboardingPermissionKind revokedKind, string? message = null)
    {
        if (revokedKind == OnboardingPermissionKind.None)
            return Snapshot;

        OnboardingSnapshot snap;
        bool raiseRecovery;
        lock (_gate)
        {
            if (_disposed)
                return BuildSnapshotLocked();

            if (revokedKind.HasFlag(OnboardingPermissionKind.Screen))
                _screenState = LocalScreenProbeState.Denied;
            if (revokedKind.HasFlag(OnboardingPermissionKind.Microphone))
            {
                _microphoneState = LocalMicrophoneProbeState.Denied;
                _voiceSkippedForTextOnly = false;
            }

            _missingPermissions |= revokedKind;
            if (!string.IsNullOrWhiteSpace(message))
                _statusMessage = message;
            _step = OnboardingStep.Recovery;
            raiseRecovery = !_isBypassed;
            snap = BuildSnapshotLocked();
        }

        SnapshotChanged?.Invoke(snap);
        if (raiseRecovery)
            RecoveryRequested?.Invoke(snap);
        return snap;
    }

    /// <summary>
    /// Only authoritative clearance for a previously denied microphone (invoked on live WASAPI <c>CaptureStarted</c>).
    /// </summary>
    public OnboardingSnapshot ReportLiveMicrophoneCaptureStarted()
    {
        OnboardingSnapshot? snap = null;
        lock (_gate)
        {
            if (_disposed)
                return BuildSnapshotLocked();

            bool changed = _microphoneState != LocalMicrophoneProbeState.CaptureVerified ||
                           _missingPermissions.HasFlag(OnboardingPermissionKind.Microphone) ||
                           _voiceSkippedForTextOnly;
            _microphoneState = LocalMicrophoneProbeState.CaptureVerified;
            _missingPermissions &= ~OnboardingPermissionKind.Microphone;
            _voiceSkippedForTextOnly = false;
            if (changed)
            {
                RecomputeStepLocked();
                snap = BuildSnapshotLocked();
            }
        }
        if (snap is not null)
            SnapshotChanged?.Invoke(snap);
        return snap ?? Snapshot;
    }

    /// <summary>
    /// Syncs screen-access mode change (e.g. user toggles Conversation-Only mode without screen capture).
    /// </summary>
    public void ReportScreenAccessModeChanged(bool screenAccessEnabled)
    {
        OnboardingSnapshot? snap = null;
        lock (_gate)
        {
            if (_disposed)
                return;
            if (!screenAccessEnabled)
            {
                _screenState = LocalScreenProbeState.SkippedConversationOnly;
                _missingPermissions &= ~OnboardingPermissionKind.Screen;
                RecomputeStepLocked();
                snap = BuildSnapshotLocked();
            }
            else if (_screenState == LocalScreenProbeState.SkippedConversationOnly)
            {
                _screenState = LocalScreenProbeState.Unknown;
                RecomputeStepLocked();
                snap = BuildSnapshotLocked();
            }
        }
        if (snap is not null)
            SnapshotChanged?.Invoke(snap);
    }

    /// <summary>
    /// Resets ONLY onboarding persisted state (NEVER wipes .env, memory, history, or speaker profiles).
    /// </summary>
    public OnboardingSnapshot ResetOnboarding()
    {
        CancellationTokenSource? previousCts;
        OnboardingSnapshot snap;
        bool shouldDeleteFile;
        lock (_gate)
        {
            if (_disposed)
                return BuildSnapshotLocked();
            previousCts = _activeVerifyCts;
            _activeVerifyCts = null;
            _onboardingGeneration++;
            _verificationGeneration++;
            _isVerifying = false;
            _completedPersisted = false;
            _voiceSkippedForTextOnly = false;
            _missingPermissions = OnboardingPermissionKind.None;
            _screenState = LocalScreenProbeState.Unknown;
            _microphoneState = LocalMicrophoneProbeState.Unknown;
            _step = OnboardingStep.Welcome;
            _shouldPresentOnStartup = !_isBypassed;
            _statusMessage = "已重置权限引导。点击「检查本机权限」重新验证当前显示器和输入设备。";
            shouldDeleteFile = !_isBypassed;
            snap = BuildSnapshotLocked();
        }
        CancelQuietly(previousCts);
        _cancelActiveProbe?.Invoke();
        if (shouldDeleteFile)
            _store.Delete();
        SnapshotChanged?.Invoke(snap);
        return snap;
    }

    public void Dispose()
    {
        CancellationTokenSource? previousCts;
        lock (_gate)
        {
            if (_disposed)
                return;
            _disposed = true;
            previousCts = _activeVerifyCts;
            _activeVerifyCts = null;
            _verificationGeneration++;
            _isVerifying = false;
        }
        CancelQuietly(previousCts);
    }

    private void RecomputeStepLocked()
    {
        OnboardingPermissionKind missing = OnboardingPermissionKind.None;
        if (_screenState == LocalScreenProbeState.Denied)
            missing |= OnboardingPermissionKind.Screen;
        if (!_voiceSkippedForTextOnly && _microphoneState == LocalMicrophoneProbeState.Denied)
            missing |= OnboardingPermissionKind.Microphone;
        _missingPermissions = missing;

        if (missing != OnboardingPermissionKind.None)
        {
            if (_completedPersisted || _step is OnboardingStep.Running or OnboardingStep.Recovery)
                _step = OnboardingStep.Recovery;
            else
                _step = OnboardingStep.Permissions;
            return;
        }

        if (_step == OnboardingStep.Recovery)
        {
            if (IsScreenSatisfiedLocked() && IsMicrophoneSatisfiedLocked())
                _step = OnboardingStep.Running;
            return;
        }

        if (_completedPersisted && _step == OnboardingStep.Running)
            return;

        if (CanCompleteLocked())
            _step = OnboardingStep.Ready;
        else if (_step == OnboardingStep.Ready)
            _step = OnboardingStep.Permissions;
    }

    private bool IsScreenSatisfiedLocked() =>
        _screenState is LocalScreenProbeState.Verified or LocalScreenProbeState.SkippedConversationOnly;

    private bool IsMicrophoneSatisfiedLocked() =>
        _voiceSkippedForTextOnly ||
        _microphoneState is LocalMicrophoneProbeState.DeviceFoundUnverified or LocalMicrophoneProbeState.CaptureVerified;

    private bool CanCompleteLocked() =>
        !_isVerifying &&
        _missingPermissions == OnboardingPermissionKind.None &&
        IsScreenSatisfiedLocked() &&
        IsMicrophoneSatisfiedLocked();

    private OnboardingSnapshot BuildSnapshotLocked() => new(
        Step: _step,
        MissingPermissions: _missingPermissions,
        ScreenState: _screenState,
        MicrophoneState: _microphoneState,
        IsVerifying: _isVerifying,
        VoiceSkippedForTextOnly: _voiceSkippedForTextOnly,
        IsBypassed: _isBypassed,
        CanComplete: CanCompleteLocked(),
        ShouldPresentOnStartup: _shouldPresentOnStartup,
        StatusMessage: _statusMessage,
        OnboardingGeneration: _onboardingGeneration,
        VerificationGeneration: _verificationGeneration);

    private void SaveQuietly(OnboardingPersistedState state)
    {
        try { _store.Save(state); }
        catch { /* Disk persistence failure must never crash interactive UI. */ }
    }

    private static void CancelQuietly(CancellationTokenSource? cts)
    {
        try { cts?.Cancel(); }
        catch (ObjectDisposedException) { }
    }
}
