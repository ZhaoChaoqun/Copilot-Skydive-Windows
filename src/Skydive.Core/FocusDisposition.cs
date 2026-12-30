namespace Skydive.Core;

/// <summary>
/// 3-state focus classifier for transient Windows system overlays and focus transitions
/// (aligned with macOS PR #142 <c>FocusDisposition</c>, strictly decoupled from pure self-app filtering).
/// </summary>
public enum FocusDisposition
{
    /// <summary>
    /// Non-interactive transient OS HUD/notification banner (strictly <c>ShellExperienceHost</c> with a
    /// verified OSD/toast class) positively confirmed non-interactive via Win32 evidence while the original
    /// expected application window remains unchanged.
    /// </summary>
    PassiveOverlay = 0,

    /// <summary>
    /// Interactive or sensitive system/application surface that MUST NEVER be ignored (UAC, Credential UI,
    /// Lock/Logon screen, Start Menu, Search, Picker, OOBE, Screen Clipping, IME <c>TextInputHost</c>,
    /// password managers, interactive dialogs, or another external application).
    /// </summary>
    InteractiveOrSensitive = 1,

    /// <summary>
    /// Focus evidence is unavailable (non-interactive desktop, <c>Pid &lt;= 0</c>, missing Win32 style)
    /// or contradictory — fail-safe pause/re-verify and abort if original focus cannot be positively confirmed.
    /// </summary>
    Unknown = 2
}

public static class FocusDispositionExtensions
{
    public static string ToWireValue(this FocusDisposition disposition) => disposition switch
    {
        FocusDisposition.PassiveOverlay => "passive_overlay",
        FocusDisposition.InteractiveOrSensitive => "interactive_or_sensitive",
        _ => "unknown"
    };
}

/// <summary>
/// Lightweight Win32 foreground window identity used by <see cref="FocusDispositionClassifier"/>.
/// </summary>
public readonly record struct FocusAppIdentity(
    int Pid,
    string ProcessName,
    string WindowClassName = "",
    nint WindowHandle = 0);

/// <summary>
/// Structured Win32 focus/style evidence used to classify a foreground focus transition without UIA.
/// </summary>
public readonly record struct FocusOverlayEvidence(
    bool EvidenceAvailable,
    bool? CandidateIsInteractive = null,
    bool? OriginalWindowUnchanged = null,
    bool ContradictoryEvidence = false);

/// <summary>
/// Atomic snapshot of live foreground focus including raw frontmost app, 3-state disposition,
/// Win32 evidence, and the confirmed expected application window handle.
/// </summary>
public readonly record struct ForegroundFocusObservation(
    FocusAppIdentity RawFrontmost,
    FocusDisposition Disposition,
    FocusOverlayEvidence Evidence,
    nint ExpectedAppWindowHandle = 0);

/// <summary>
/// Pure, zero-UIA 3-state Windows focus &amp; overlay classifier (macOS PR #142 parity).
/// Single source of truth shared between <c>Skydive.Core</c> and Windows <c>ActionGate</c> / <c>ExternalAppTracker</c>.
/// </summary>
public static class FocusDispositionClassifier
{
    /// <summary>
    /// Canonical sensitive authentication, OS security/lock screens, and password managers blocked from
    /// capture and synthetic input (shared 1:1 with <c>ActionGate.IsProcessForbidden</c>).
    /// </summary>
    public static readonly HashSet<string> ForbiddenSecurityProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "LogonUI",
        "LockApp",
        "CredentialUIBroker",
        "consent",
        "SecurityHealthSystray",
        "1Password",
        "Bitwarden",
        "KeePass",
        "KeePassXC",
        "LastPass",
        "Dashlane",
        "ProtonPass",
        "NordPass",
        "RoboForm",
        "Enpass"
    };

    /// <summary>
    /// Interactive or sensitive Windows system overlays and IME surfaces that MUST ALWAYS classify as
    /// <see cref="FocusDisposition.InteractiveOrSensitive"/> regardless of window styles.
    /// Includes <c>TextInputHost</c> / <c>InputApp</c> (IME candidate popups submit keystrokes to targets)
    /// and <c>SystemSettingsBroker</c>.
    /// </summary>
    public static readonly HashSet<string> InteractiveOrSensitiveSystemProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        // All forbidden security & password-manager processes
        "LogonUI",
        "LockApp",
        "CredentialUIBroker",
        "consent",
        "SecurityHealthSystray",
        "1Password",
        "Bitwarden",
        "KeePass",
        "KeePassXC",
        "LastPass",
        "Dashlane",
        "ProtonPass",
        "NordPass",
        "RoboForm",
        "Enpass",
        // Interactive Windows shell overlays, search, pickers, OOBE, clipping, security UI, and IME
        "StartMenuExperienceHost",
        "SearchHost",
        "SearchApp",
        "SearchUI",
        "PickerHost",
        "UserOOBEBroker",
        "ScreenClippingHost",
        "TextInputHost",
        "InputApp",
        "SystemSettingsBroker",
        "WindowsSecurity",
        "SecHealthUI"
    };

    // Strict passive overlay candidate: ONLY ShellExperienceHost paired with a confirmed OSD/toast window class.
    // ShellExperienceHost can also host interactive Quick Settings / Action Center, so it is classified
    // PassiveOverlay ONLY when Win32 evidence positively confirms CandidateIsInteractive == false AND
    // OriginalWindowUnchanged == true!
    private static readonly HashSet<string> PassiveOverlayCandidateProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "ShellExperienceHost"
    };

    private static readonly HashSet<string> PassiveOverlayCandidateWindowClasses = new(StringComparer.OrdinalIgnoreCase)
    {
        "NativeHWNDHost",
        "Windows.UI.Core.CoreWindow"
    };

    public static string NormalizeProcessName(string? processName)
    {
        if (string.IsNullOrWhiteSpace(processName))
            return string.Empty;

        string normalized = processName.Trim();
        int slash = normalized.LastIndexOfAny(['\\', '/']);
        if (slash >= 0 && slash + 1 < normalized.Length)
            normalized = normalized[(slash + 1)..];
        if (normalized.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            normalized = normalized[..^4];
        return normalized;
    }

    public static bool IsForbiddenSecurityProcess(string? processName)
    {
        string normalized = NormalizeProcessName(processName);
        return normalized.Length > 0 && ForbiddenSecurityProcesses.Contains(normalized);
    }

    public static bool IsInteractiveOrSensitiveSystemProcess(string? processName)
    {
        string normalized = NormalizeProcessName(processName);
        return normalized.Length > 0 && InteractiveOrSensitiveSystemProcesses.Contains(normalized);
    }

    public static bool IsSearchOverlayProcess(string? processName)
    {
        string normalized = NormalizeProcessName(processName);
        return normalized.Equals("SearchHost", StringComparison.OrdinalIgnoreCase) ||
               normalized.Equals("SearchApp", StringComparison.OrdinalIgnoreCase) ||
               normalized.Equals("SearchUI", StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsPassiveOverlayCandidateProcess(string? processName)
    {
        string normalized = NormalizeProcessName(processName);
        return normalized.Length > 0 && PassiveOverlayCandidateProcesses.Contains(normalized);
    }

    public static bool IsPassiveOverlayCandidate(string? processName, string? windowClassName)
    {
        if (!IsPassiveOverlayCandidateProcess(processName))
            return false;
        if (string.IsNullOrWhiteSpace(windowClassName))
            return false;
        return PassiveOverlayCandidateWindowClasses.Contains(windowClassName.Trim());
    }

    /// <summary>
    /// Returns <see langword="true"/> for OS overlay/security daemons that MUST NEVER overwrite
    /// <c>ExternalAppTracker._lastExternal</c> or be targeted by <c>RestoreExternalFocusAsync()</c>
    /// (decoupled from pure self-app filtering; live <c>GetCurrentForegroundInfo()</c> still reports
    /// real-time foreground including SearchHost!).
    /// </summary>
    public static bool IsNonRecordableSystemOverlay(string? processName) =>
        IsInteractiveOrSensitiveSystemProcess(processName) ||
        IsPassiveOverlayCandidateProcess(processName);

    /// <summary>
    /// Classifies <paramref name="candidate"/> into <see cref="FocusDisposition.PassiveOverlay"/>,
    /// <see cref="FocusDisposition.InteractiveOrSensitive"/>, or <see cref="FocusDisposition.Unknown"/>.
    /// </summary>
    public static FocusDisposition Classify(FocusAppIdentity candidate, FocusOverlayEvidence evidence)
    {
        if (candidate.Pid <= 0 || candidate.WindowHandle == 0)
            return FocusDisposition.Unknown;

        // Known sensitive/interactive OS prompts & IME ALWAYS fail closed as InteractiveOrSensitive.
        if (IsInteractiveOrSensitiveSystemProcess(candidate.ProcessName))
            return FocusDisposition.InteractiveOrSensitive;

        // For all non-sensitive windows, missing or contradictory Win32 evidence (e.g. mid-probe foreground
        // flip) MUST yield Unknown — never overridden by CandidateIsInteractive == true!
        if (evidence.ContradictoryEvidence || !evidence.EvidenceAvailable)
            return FocusDisposition.Unknown;

        if (evidence.CandidateIsInteractive == true)
            return FocusDisposition.InteractiveOrSensitive;

        if (IsPassiveOverlayCandidate(candidate.ProcessName, candidate.WindowClassName))
        {
            if (evidence.CandidateIsInteractive == false && evidence.OriginalWindowUnchanged == true)
                return FocusDisposition.PassiveOverlay;
            if (evidence.OriginalWindowUnchanged == false)
                return FocusDisposition.InteractiveOrSensitive;
            return FocusDisposition.Unknown;
        }

        return FocusDisposition.InteractiveOrSensitive;
    }
}
