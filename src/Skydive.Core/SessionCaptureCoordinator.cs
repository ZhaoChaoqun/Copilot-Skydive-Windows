using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;

namespace Skydive.Core;

/// <summary>
/// Short-lived static desktop screenshot captured on idle <c>voice.speech_started</c> and warmed
/// through out-of-band visual KV Prompt Cache warmup (<c>store: false</c>, macOS PR #168 + #173).
/// Holds both in-flight (<see cref="IsWarmed"/> == <c>false</c>) and completed (<see cref="IsWarmed"/> == <c>true</c>)
/// states in a single record; reused verbatim on turn start / speculative inference ONLY when exact screen
/// stasis is proven via zero-damage stream sequence or exact full-resolution pixel/JPEG SHA-256 equality.
/// </summary>
public sealed record WarmedSpeechStartFrame(
    CapturedFrame Frame,
    string FrameHash,
    string? PixelHash,
    DateTimeOffset CapturedAtUtc,
    int OnsetPid,
    nint OnsetWindowHandle,
    nint OnsetDisplayHandle,
    long? StreamSequence,
    long DesktopRevision,
    long ScreenAccessRevision,
    string InstructionsHash,
    bool IsWarmed)
{
    public const double DefaultTtlSeconds = 8.0;
    public const double StaticFrameMaxBlockMadThreshold = 2.0;
    /// <summary>
    /// Tolerates 1px taskbar clock / recording indicator / cursor micro-flicker advancing WGC sequence
    /// during capture while still rejecting scrolling, typing, spinners, or window transitions (macOS PR #173).
    /// </summary>
    public const double MicroFlickerMaxGlobalMad = 1.5;
    public const double MicroFlickerMaxBlockMad = 4.0;

    public static WarmedSpeechStartFrame Create(
        CapturedFrame frame,
        DateTimeOffset capturedAtUtc,
        int onsetPid,
        nint onsetWindowHandle,
        nint onsetDisplayHandle,
        long? streamSequence,
        long desktopRevision,
        long screenAccessRevision,
        string instructions,
        bool isWarmed = false)
    {
        ArgumentNullException.ThrowIfNull(frame);
        return new WarmedSpeechStartFrame(
            Frame: frame,
            FrameHash: Sha256Hex(frame.Jpeg),
            PixelHash: frame.PixelHash,
            CapturedAtUtc: capturedAtUtc,
            OnsetPid: onsetPid,
            OnsetWindowHandle: onsetWindowHandle,
            OnsetDisplayHandle: onsetDisplayHandle,
            StreamSequence: streamSequence,
            DesktopRevision: desktopRevision,
            ScreenAccessRevision: screenAccessRevision,
            InstructionsHash: Sha256Hex(instructions ?? string.Empty),
            IsWarmed: isWarmed);
    }

    public static string Sha256Hex(byte[] data) =>
        Convert.ToHexStringLower(SHA256.HashData(data ?? Array.Empty<byte>()));

    public static string Sha256Hex(string text) =>
        Sha256Hex(Encoding.UTF8.GetBytes(text ?? string.Empty));

    public static bool IsMicroFlickerStatic(
        byte[]? lhs,
        byte[]? rhs,
        double maxGlobalMad = MicroFlickerMaxGlobalMad,
        double maxBlockMad = MicroFlickerMaxBlockMad)
    {
        if (lhs is not { Length: > 0 } || rhs is null || lhs.Length != rhs.Length)
            return false;
        return LumaThumbnailMetrics.ComputeMeanAbsDiff(lhs, rhs) <= maxGlobalMad &&
               LumaThumbnailMetrics.ComputeMaxBlockMad(lhs, rhs) <= maxBlockMad;
    }

    public static bool IsDesktopStaticFromRecentThumbnails(
        IReadOnlyList<StreamThumbnailSample>? samples,
        double nowSeconds,
        double motionWindowSeconds = 0.45,
        double maxBlockMadThreshold = StaticFrameMaxBlockMadThreshold)
    {
        if (samples is null || samples.Count < 2)
            return true;

        List<StreamThumbnailSample>? recent = null;
        foreach (var sample in samples)
        {
            if ((nowSeconds - sample.TimestampSeconds) <= motionWindowSeconds)
                (recent ??= new List<StreamThumbnailSample>(samples.Count)).Add(sample);
        }
        if (recent is null || recent.Count < 2)
            return true;

        for (int i = 1; i < recent.Count; i++)
        {
            var prev = recent[i - 1];
            var curr = recent[i];
            if (prev.Thumbnail is not { Length: > 0 } || curr.Thumbnail is null ||
                prev.Thumbnail.Length != curr.Thumbnail.Length)
            {
                continue;
            }
            double blockMad = LumaThumbnailMetrics.ComputeMaxBlockMad(prev.Thumbnail, curr.Thumbnail);
            if (blockMad >= maxBlockMadThreshold)
            {
                if (maxBlockMadThreshold == StaticFrameMaxBlockMadThreshold &&
                    IsMicroFlickerStatic(prev.Thumbnail, curr.Thumbnail))
                {
                    continue;
                }
                return false;
            }
        }
        return true;
    }

    public bool IsWithinTtl(DateTimeOffset nowUtc, double ttlSeconds = DefaultTtlSeconds)
    {
        double ageSec = (nowUtc - CapturedAtUtc).TotalSeconds;
        return ageSec >= 0.0 && ageSec <= ttlSeconds;
    }

    /// <summary>
    /// Verifies that a freshly captured frame is pixel-identical to this warmed frame via exact JPEG SHA-256
    /// or exact full-resolution BGRA pixel SHA-256 (never falling back to coarse 32x20 thumbnail MAD).
    /// </summary>
    public bool MatchesUnchangedFrame(CapturedFrame candidate)
    {
        if (candidate is null || Frame.Jpeg is not { Length: > 0 } || candidate.Jpeg is not { Length: > 0 })
            return false;
        if (Frame.MonitorHandle != candidate.MonitorHandle ||
            Frame.DesktopBounds != candidate.DesktopBounds ||
            Frame.ImageWidth != candidate.ImageWidth ||
            Frame.ImageHeight != candidate.ImageHeight ||
            Frame.EffectiveFullWidth != candidate.EffectiveFullWidth ||
            Frame.EffectiveFullHeight != candidate.EffectiveFullHeight ||
            Frame.WindowHandle != candidate.WindowHandle ||
            Frame.WindowBounds != candidate.WindowBounds ||
            !string.Equals(Frame.ActiveApp, candidate.ActiveApp, StringComparison.Ordinal) ||
            !string.Equals(Frame.ActiveWindowTitle, candidate.ActiveWindowTitle, StringComparison.Ordinal))
        {
            return false;
        }
        if (string.Equals(Sha256Hex(candidate.Jpeg), FrameHash, StringComparison.Ordinal))
            return true;
        if (!string.IsNullOrEmpty(PixelHash) && !string.IsNullOrEmpty(candidate.PixelHash))
            return string.Equals(PixelHash, candidate.PixelHash, StringComparison.Ordinal);
        return false;
    }

    /// <summary>
    /// Keeps <paramref name="candidate"/>'s fresh timestamps, geometry, and metadata while substituting
    /// this warmed frame's exact <c>Jpeg</c> bytes so zero re-encode drift occurs on Azure KV cache.
    /// </summary>
    public CapturedFrame SubstitutingExactWarmedJpeg(CapturedFrame candidate) =>
        candidate with
        {
            Jpeg = Frame.Jpeg,
            BackdropJpeg = candidate.BackdropJpeg is { Length: > 0 } ? candidate.BackdropJpeg : Frame.BackdropJpeg
        };
}

public enum SearchLauncherWindowSource
{
    ClassicSearch,
    ModernOverlay
}

public sealed record SearchLauncherWindowMatch(nint Handle, SearchLauncherWindowSource Source);

/// <summary>
/// Active keyboard focus ownership inside a verified Windows Search / Start launcher window (macOS PR #80).
/// Only populated when the launcher window actually owns foreground keyboard focus, distinguishing a live
/// Search box from a pre-warmed background <c>SearchHost</c> window.
/// </summary>
/// <summary>
/// 4-state Windows Search / Start overlay classification (aligned with macOS PR #173 <c>SpotlightOverlayState</c>).
/// </summary>
public enum SearchOverlayState
{
    QueryReady,
    ResultReady,
    ActionOnly,
    Closed
}

/// <summary>
/// Action-specific Search readiness contract (aligned with macOS PR #173 <c>SpotlightReadinessRequirement</c>).
/// </summary>
public enum SearchReadinessRequirement
{
    /// <summary>Typing and query-editing commands (<c>text</c>, <c>backspace</c>, <c>delete</c>, <c>ctrl+a/v/x/z</c>, etc.) strictly require <see cref="SearchOverlayState.QueryReady"/>.</summary>
    QueryReady,
    /// <summary>Unmodified single-repeat submit/selection keys (<c>enter</c>/<c>return</c>, <c>up</c>, <c>down</c>, <c>tab</c>) accept <see cref="SearchOverlayState.QueryReady"/> or <see cref="SearchOverlayState.ResultReady"/>.</summary>
    QueryOrResultReady
}

/// <summary>
/// Typed delivery state of a revoked keyboard transaction (aligned with macOS PR #173 <c>KeyboardDeliveryState</c>).
/// Only <see cref="NotStarted"/> and <see cref="FullyDelivered"/> may ever retain a cross-round Search recovery candidate.
/// </summary>
public enum KeyboardDeliveryState
{
    NotStarted,
    PartiallyDelivered,
    FullyDelivered,
    SubmissionUncertain,
    Submitted
}

public static class SearchGuardExtensions
{
    public static string ToWireTag(this SearchOverlayState state) => state switch
    {
        SearchOverlayState.QueryReady => "query_ready",
        SearchOverlayState.ResultReady => "result_ready",
        SearchOverlayState.ActionOnly => "action_only",
        _ => "closed"
    };

    public static bool IsSatisfiedBy(this SearchReadinessRequirement req, SearchOverlayState state) => req switch
    {
        SearchReadinessRequirement.QueryReady => state == SearchOverlayState.QueryReady,
        SearchReadinessRequirement.QueryOrResultReady => state is SearchOverlayState.QueryReady or SearchOverlayState.ResultReady,
        _ => false
    };

    public static string ToWireTag(this KeyboardDeliveryState state) => state switch
    {
        KeyboardDeliveryState.NotStarted => "not_started",
        KeyboardDeliveryState.PartiallyDelivered => "partially_delivered",
        KeyboardDeliveryState.FullyDelivered => "fully_delivered",
        KeyboardDeliveryState.SubmissionUncertain => "submission_uncertain",
        KeyboardDeliveryState.Submitted => "submitted",
        _ => "not_started"
    };

    public static bool AllowsSearchRecovery(this KeyboardDeliveryState state) =>
        state is KeyboardDeliveryState.NotStarted or KeyboardDeliveryState.FullyDelivered;
}

public sealed record SearchLauncherQueryFocus(nint WindowHandle, bool IsInjected = false);

public sealed record SearchLauncherWindowSnapshot(
    IReadOnlySet<nint> ClassicWindowHandles,
    IReadOnlySet<nint> OverlayWindowHandles,
    SearchLauncherQueryFocus? QueryFocus = null,
    nint? ResultReadyWindowHandle = null,
    IReadOnlySet<nint>? FullSizeSearchPanelWindowHandles = null,
    bool ExternalEditableFocusDetected = false,
    bool NonResultControlFocusDetected = false,
    KeyboardControlIdentity? VerifiedControl = null)
{
    public const int MinFullSizePanelWidth = 360;
    public const int MinFullSizePanelHeight = 260;

    public static SearchLauncherWindowSnapshot Empty { get; } = new(
        new HashSet<nint>(),
        new HashSet<nint>());

    public bool IsVisible => ClassicWindowHandles.Count > 0 || OverlayWindowHandles.Count > 0 || QueryFocus is not null;

    public bool ContainsVisibleWindow(nint handle) =>
        handle != 0 && (ClassicWindowHandles.Contains(handle) || OverlayWindowHandles.Contains(handle));

    public bool IsFullSizeSearchPanel(nint handle) =>
        ContainsVisibleWindow(handle) &&
        (FullSizeSearchPanelWindowHandles is null || FullSizeSearchPanelWindowHandles.Contains(handle));
}

public sealed record SearchLauncherVerificationResult(
    bool? Visible,
    SearchOverlayState State,
    SearchLauncherQueryFocus? QueryFocus,
    nint TargetWindowHandle,
    SearchLauncherWindowSnapshot? LatestSnapshot,
    KeyboardControlIdentity? VerifiedControl = null);

/// <summary>
/// Focused coordinator for frame capture, atomic Issue #35 display-switch synchronization,
/// uncomposed backdrop preservation (#27), prewarmed voice frame staleness/race protection (#29),
/// Windows Search launcher (`Win+S` / `search`) pre-hotkey snapshot focus verification (#29 + PR #47),
/// multi-display continuation strip cadence (#31), and batch screenshot selection
/// (aligned with macOS PR #41 + PR #47 `SessionCaptureCoordinator`).
/// </summary>
public sealed class SessionCaptureCoordinator
{
    public const int ContinuationMultiDisplayStripRefreshInterval = 6;
    public const string SearchLauncherVerificationFailureDiagnostic =
        "Windows Search overlay did not appear; aborted trailing text/key commands to avoid typing into the foreground app.";

    private static readonly HashSet<string> SearchLauncherChords = new(StringComparer.OrdinalIgnoreCase)
    {
        "search", "win+s", "windows+s", "super+s", "meta+s", "lwin+s", "rwin+s", "cmd+s", "command+s", "spotlight"
    };

    internal sealed record PrefetchedFrame(
        CapturedFrame Frame,
        DateTimeOffset CapturedAtUtc,
        int OnsetPid,
        nint OnsetWindowHandle,
        nint OnsetDisplayHandle,
        long? StreamSequence,
        long DesktopRevision,
        long ScreenAccessRevision);

    private readonly IDesktopEnvironment _desktop;
    private readonly IOverlayPresenter _overlay;
    private readonly ITelemetrySink _telemetry;
    private readonly AgentSessionOptions _options;
    private readonly Func<DateTimeOffset> _clock;
    private readonly object _prefetchGate = new();
    private readonly object _stateGate = new();

    private PrefetchedFrame? _prefetchedFrame;
    private CancellationTokenSource? _speechOnsetPrefetchCts;
    private long _onsetRevision;
    private WarmedSpeechStartFrame? _warmedSpeechStartFrame;
    private CancellationTokenSource? _visualWarmupCts;
    private long _visualWarmupGeneration;
    private CapturedFrame? _latestCapturedFrame;
    private byte[]? _latestBackdropJpeg;
    private nint _activeCapturedDisplayHandle;
    private DateTimeOffset _lastExternalActionAtUtc = DateTimeOffset.MinValue;
    private int _lastFullFrameWidth;
    private int _lastFullFrameHeight;

    internal Action? OnVisualWarmupInvalidated { get; set; }
    internal WarmedSpeechStartFrame? WarmedSpeechStartFrameSnapshot { get { lock (_prefetchGate) return _warmedSpeechStartFrame; } }
    internal long OnsetRevision { get { lock (_prefetchGate) return _onsetRevision; } }
    internal long VisualWarmupGeneration { get { lock (_prefetchGate) return _visualWarmupGeneration; } }

    public SessionCaptureCoordinator(
        IDesktopEnvironment desktop,
        IOverlayPresenter overlay,
        ITelemetrySink telemetry,
        AgentSessionOptions options,
        Func<DateTimeOffset> clock)
    {
        _desktop = desktop ?? throw new ArgumentNullException(nameof(desktop));
        _overlay = overlay ?? throw new ArgumentNullException(nameof(overlay));
        _telemetry = telemetry ?? throw new ArgumentNullException(nameof(telemetry));
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
    }

    public CapturedFrame? LatestCapturedFrame => Volatile.Read(ref _latestCapturedFrame);
    public byte[]? LatestBackdropJpeg => Volatile.Read(ref _latestBackdropJpeg);
    public nint ActiveCapturedDisplayHandle { get { lock (_stateGate) return _activeCapturedDisplayHandle; } }
    public DateTimeOffset LastExternalActionAtUtc { get { lock (_prefetchGate) return _lastExternalActionAtUtc; } }
    public int LastFullFrameWidth { get { lock (_stateGate) return _lastFullFrameWidth; } }
    public int LastFullFrameHeight { get { lock (_stateGate) return _lastFullFrameHeight; } }

    /// <summary>
    /// Raised strictly LAST in <see cref="FinalizeCapturedFrame"/> — after LatestCapturedFrame,
    /// LatestBackdropJpeg, UpdateCoordinateSpace, and SetActiveDisplay/SyncOverlayState have all completed
    /// (Issue #35 + PR #42 P2 contract).
    /// </summary>
    public event Action<nint>? ActiveDisplayChanged;

    public static bool IsSearchLauncherHotkey(WireAction? action) => action switch
    {
        HotkeyAction hotkey => SearchLauncherChords.Contains(hotkey.Chord.Trim()),
        PressKeysAction press => string.Equals(press.Key.Trim(), "search", StringComparison.OrdinalIgnoreCase),
        _ => false
    };

    public static bool IsLauncherGuardedFollowUp(WireAction action, bool continuingQuery = false) => action switch
    {
        // After a fresh observation, arrow navigation may be for the newly opened app.
        // Do not release the pending query guard for subsequent text or submission.
        PressKeysAction { Key: "up" or "down" or "left" or "right" or "arrowup" or "arrowdown" or "arrowleft" or "arrowright" }
            when continuingQuery => false,
        TextAction or PressKeysAction or HotkeyAction => !IsSearchLauncherHotkey(action),
        HoldAction hold => !VirtualCursorSessionController.IsMouseHoldTarget(hold.Target),
        _ => false
    };

    /// <summary>
    /// Escape can dismiss a failed or stale Search overlay; it must pass through pending launcher verification
    /// without authorizing subsequent text or submit keys (aligned with macOS PR #80).
    /// </summary>
    public static bool IsEscapeKeyPress(WireAction action) =>
        action is PressKeysAction press &&
        !string.IsNullOrWhiteSpace(press.Key) &&
        (press.Key.Trim().Equals("esc", StringComparison.OrdinalIgnoreCase) ||
         press.Key.Trim().Equals("escape", StringComparison.OrdinalIgnoreCase));

    public static bool IsSubmitKeyPress(WireAction action) =>
        action is PressKeysAction press &&
        !string.IsNullOrWhiteSpace(press.Key) &&
        press.Key.Trim().ToLowerInvariant() is "return" or "enter" or "kp_enter" or "keypad_enter" or "numpadenter";

    /// <summary>
    /// Classifies a <see cref="SearchLauncherWindowSnapshot"/> into 4 states
    /// (<c>QueryReady</c> / <c>ResultReady</c> / <c>ActionOnly</c> / <c>Closed</c>, aligned with macOS PR #173).
    /// Red line FIRST: if <see cref="SearchLauncherWindowSnapshot.ExternalEditableFocusDetected"/> is <c>true</c>,
    /// NEVER returns <c>QueryReady</c> or <c>ResultReady</c> (0% cross-app key leakage).
    /// </summary>
    public static SearchOverlayState ClassifySearchOverlay(
        SearchLauncherWindowSnapshot? snapshot,
        nint? sameTurnQueryDeliveredWindowHandle = null)
    {
        if (snapshot is null)
            return SearchOverlayState.Closed;
        if (snapshot.ExternalEditableFocusDetected)
            return snapshot.IsVisible ? SearchOverlayState.ActionOnly : SearchOverlayState.Closed;

        if (snapshot.QueryFocus is { } qf)
        {
            if (qf.IsInjected)
                return SearchOverlayState.QueryReady;
            bool hasEnumeratedWindows = snapshot.ClassicWindowHandles.Count > 0 || snapshot.OverlayWindowHandles.Count > 0;
            if (qf.WindowHandle != 0 && (!hasEnumeratedWindows || snapshot.ContainsVisibleWindow(qf.WindowHandle)))
                return SearchOverlayState.QueryReady;
            return snapshot.IsVisible ? SearchOverlayState.ActionOnly : SearchOverlayState.Closed;
        }

        if (snapshot.ResultReadyWindowHandle is { } resultHwnd &&
            resultHwnd != 0 &&
            snapshot.IsFullSizeSearchPanel(resultHwnd))
        {
            return SearchOverlayState.ResultReady;
        }

        // Same-turn continuity signal (b): requires explicit full-size panel confirmation, exact visible HWND match,
        // AND no positive non-result control focus (e.g. Button / ToolbarWindow32 inside the Search panel ALWAYS
        // beats continuity inference and downgrades to ActionOnly, PR #173 R3 P1 #1!).
        if (!snapshot.NonResultControlFocusDetected &&
            sameTurnQueryDeliveredWindowHandle is { } contHwnd &&
            contHwnd != 0 &&
            snapshot.FullSizeSearchPanelWindowHandles is { } fullPanels &&
            fullPanels.Contains(contHwnd) &&
            snapshot.ContainsVisibleWindow(contHwnd))
        {
            return SearchOverlayState.ResultReady;
        }

        return snapshot.IsVisible ? SearchOverlayState.ActionOnly : SearchOverlayState.Closed;
    }

    /// <summary>
    /// Resolves the concrete non-zero Win32 target HWND for a verified <c>QueryReady</c> or <c>ResultReady</c>
    /// Search overlay so <c>ExecuteFocusedTargetKeyAsync</c> ALWAYS enforces foreground root matching.
    /// </summary>
    public static nint ResolveSearchTargetWindowHandle(
        SearchLauncherWindowSnapshot? snapshot,
        SearchOverlayState state,
        nint? sameTurnQueryDeliveredWindowHandle = null)
    {
        if (snapshot is null || snapshot.ExternalEditableFocusDetected)
            return 0;
        if (state == SearchOverlayState.QueryReady)
            return snapshot.QueryFocus?.WindowHandle ?? 0;
        if (state == SearchOverlayState.ResultReady)
        {
            if (snapshot.ResultReadyWindowHandle is { } rr && rr != 0 && snapshot.IsFullSizeSearchPanel(rr))
                return rr;
            if (!snapshot.NonResultControlFocusDetected &&
                sameTurnQueryDeliveredWindowHandle is { } cont &&
                cont != 0 &&
                snapshot.FullSizeSearchPanelWindowHandles is { } fullPanels &&
                fullPanels.Contains(cont) &&
                snapshot.ContainsVisibleWindow(cont))
            {
                return cont;
            }
        }
        return 0;
    }

    private static bool HasAnyHeldModifier(IReadOnlyList<string> heldInputs)
    {
        foreach (string held in heldInputs)
        {
            if (VoiceCommitRisk.TryParseModifierToken(held, out _))
                return true;
        }
        return false;
    }

    /// <summary>
    /// Strictly unmodified single-repeat submit/selection keys (<c>enter</c>/<c>return</c>, <c>up</c>, <c>down</c>, <c>tab</c>)
    /// eligible for <see cref="SearchReadinessRequirement.QueryOrResultReady"/> (macOS PR #173).
    /// Rejects modified chords (<c>ctrl+enter</c>, <c>shift+tab</c>), <c>hold</c>, and repeated presses (<c>repeat &gt; 1</c>).
    /// </summary>
    private static bool IsNavigationOrSelectionKeyToken(string rawToken)
    {
        string key = (rawToken ?? string.Empty).Trim().ToLowerInvariant();
        return key is "return" or "enter" or "tab" or "space" or "spacebar"
            or "up" or "up_arrow" or "arrow_up" or "arrowup"
            or "down" or "down_arrow" or "arrow_down" or "arrowdown"
            or "left" or "left_arrow" or "arrow_left" or "arrowleft"
            or "right" or "right_arrow" or "arrow_right" or "arrowright"
            or "home" or "end"
            or "pageup" or "pgup" or "page_up" or "prior"
            or "pagedown" or "pgdn" or "page_down" or "next";
    }

    /// <summary>
    /// Any keyboard navigation/selection/submit key (including repeated or modified presses, <c>HotkeyAction</c>
    /// chords containing a navigation/selection token such as <c>shift+down</c>/<c>ctrl+home</c>, aliases
    /// like <c>pgdn</c>/<c>spacebar</c>, and non-mouse holds) that must remain withheld while
    /// <c>keyboardFocusLoss</c> is active — strictly broader than <see cref="IsSearchSubmitOrSelectionKey"/>
    /// which gates ResultReady/self-heal eligibility (PR #173 R1/R2 P1 #2).
    /// </summary>
    public static bool IsKeyboardSelectionOrNavigationKey(WireAction action)
    {
        if (action is PressKeysAction press)
            return IsNavigationOrSelectionKeyToken(press.Key);
        if (action is HoldAction hold)
            return !VirtualCursorSessionController.IsMouseHoldTarget(hold.Target);
        if (action is HotkeyAction hk && !IsSearchLauncherHotkey(hk))
        {
            string[] tokens = (hk.Chord ?? string.Empty).Split('+', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
            foreach (string token in tokens)
            {
                if (!VoiceCommitRisk.TryParseModifierToken(token, out _) && IsNavigationOrSelectionKeyToken(token))
                    return true;
            }
        }
        return false;
    }

    public static bool IsArrowKeyPress(WireAction action) =>
        action is PressKeysAction press &&
        (press.Key ?? string.Empty).Trim().ToLowerInvariant() is
            "up" or "up_arrow" or "arrow_up" or "arrowup"
            or "down" or "down_arrow" or "arrow_down" or "arrowdown"
            or "left" or "left_arrow" or "arrow_left" or "arrowleft"
            or "right" or "right_arrow" or "arrow_right" or "arrowright";

    public static bool IsSearchSubmitOrSelectionKey(WireAction action, IReadOnlyList<string> heldInputs)
    {
        if (action is not PressKeysAction press || press.Repeat != 1 || HasAnyHeldModifier(heldInputs))
            return false;
        string key = (press.Key ?? string.Empty).Trim().ToLowerInvariant();
        return key is "return" or "enter" or "kp_enter" or "keypad_enter" or "numpadenter"
            or "up" or "up_arrow" or "arrow_up" or "arrowup"
            or "down" or "down_arrow" or "arrow_down" or "arrowdown" or "tab";
    }

    /// <summary>
    /// Strictly unmodified single-repeat selection-only navigation keys (<c>up</c>, <c>down</c>, <c>tab</c>) —
    /// distinct from submit (<c>enter</c>/<c>return</c>) (macOS PR #173).
    /// </summary>
    public static bool IsSearchSelectionOnlyKey(WireAction action, IReadOnlyList<string> heldInputs) =>
        IsSearchSubmitOrSelectionKey(action, heldInputs) && !IsSubmitKeyPress(action);

    /// <summary>
    /// Query-editing commands (<c>text</c>, <c>backspace</c>, <c>delete</c>, <c>ctrl+a/v/x/z</c>, <c>shift+insert</c>)
    /// that strictly require <see cref="SearchOverlayState.QueryReady"/> and are NEVER eligible for ResultReady self-heal.
    /// </summary>
    public static bool IsSearchQueryEditingCommand(WireAction action, IReadOnlyList<string> heldInputs)
    {
        if (action is TextAction)
            return true;

        VoiceCommitRisk.ModifierFlags runningMods = VoiceCommitRisk.ModifierFlags.None;
        foreach (string held in heldInputs)
        {
            if (VoiceCommitRisk.TryParseModifierToken(held, out var m))
                runningMods |= m;
        }

        string[] tokens;
        if (action is PressKeysAction press)
        {
            string key = (press.Key ?? string.Empty).Trim().ToLowerInvariant();
            if (key.Length == 0)
                return false;
            tokens = [key];
        }
        else if (action is HoldAction hold && !VirtualCursorSessionController.IsMouseHoldTarget(hold.Target))
        {
            string key = (hold.Target ?? string.Empty).Trim().ToLowerInvariant();
            if (key.Length == 0)
                return false;
            tokens = [key];
        }
        else if (action is HotkeyAction hk)
        {
            tokens = (hk.Chord ?? string.Empty).Split('+', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
            if (tokens.Length == 0)
                return false;
        }
        else
        {
            return false;
        }

        foreach (string rawToken in tokens)
        {
            string token = rawToken.Trim().ToLowerInvariant();
            if (VoiceCommitRisk.TryParseModifierToken(token, out var mod))
            {
                runningMods |= mod;
                continue;
            }
            if (token is "backspace" or "back" or "delete" or "del" or "forward_delete" or "forwarddelete")
                return true;
            if (runningMods == VoiceCommitRisk.ModifierFlags.Control && token is "a" or "v" or "x" or "z")
                return true;
            if (runningMods == VoiceCommitRisk.ModifierFlags.Shift && token is "insert" or "ins")
                return true;
        }
        return false;
    }

    public static SearchReadinessRequirement RequiredSearchReadiness(WireAction action, IReadOnlyList<string> heldInputs) =>
        IsSearchSubmitOrSelectionKey(action, heldInputs)
            ? SearchReadinessRequirement.QueryOrResultReady
            : SearchReadinessRequirement.QueryReady;

    /// <summary>
    /// Walks the action's chord tokens in true sequential DOWN order starting from <paramref name="heldInputs"/>
    /// so prefix keys (e.g. <c>ctrl+v+alt</c>, <c>alt+f4+shift</c>, <c>ctrl+a+v</c>) are evaluated with the exact
    /// modifiers held at the moment each non-modifier key goes down (macOS PR #165).
    /// </summary>
    private static (bool RequiresFocus, bool IsSubmit, bool IsQuit, bool QuitMultiOrRepeated, bool IsAddressBar) ClassifyKeyboardChord(
        WireAction action, IReadOnlyList<string> heldInputs)
    {
        if (action is TextAction)
            return (true, false, false, false, false);

        VoiceCommitRisk.ModifierFlags runningMods = VoiceCommitRisk.ModifierFlags.None;
        foreach (string held in heldInputs)
        {
            if (VoiceCommitRisk.TryParseModifierToken(held, out var m))
                runningMods |= m;
        }

        string[] tokens;
        int repeat = 1;
        if (action is PressKeysAction press)
        {
            string key = (press.Key ?? string.Empty).Trim().ToLowerInvariant();
            if (key.Length == 0)
                return (false, false, false, false, false);
            tokens = [key];
            repeat = Math.Max(1, press.Repeat);
        }
        else if (action is HoldAction hold && !VirtualCursorSessionController.IsMouseHoldTarget(hold.Target))
        {
            string key = (hold.Target ?? string.Empty).Trim().ToLowerInvariant();
            if (key.Length == 0)
                return (false, false, false, false, false);
            tokens = [key];
        }
        else if (action is HotkeyAction hotkey && !string.IsNullOrWhiteSpace(hotkey.Chord))
        {
            tokens = hotkey.Chord.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            for (int i = 0; i < tokens.Length; i++)
                tokens[i] = tokens[i].ToLowerInvariant();
        }
        else
        {
            return (false, false, false, false, false);
        }

        bool requiresFocus = false;
        bool isSubmit = false;
        bool isQuit = false;
        bool isAddressBar = false;
        int nonModCount = 0;

        foreach (string tok in tokens)
        {
            if (VoiceCommitRisk.TryParseModifierToken(tok, out var mod))
            {
                runningMods |= mod;
                continue;
            }

            nonModCount++;
            if (tok is "return" or "enter" or "kp_enter" or "keypad_enter" or "numpadenter")
            {
                requiresFocus = true;
                isSubmit = true;
            }
            if (tok == "v" && (runningMods & VoiceCommitRisk.ModifierFlags.Control) != 0 &&
                (runningMods & (VoiceCommitRisk.ModifierFlags.Alt | VoiceCommitRisk.ModifierFlags.Win)) == 0)
            {
                requiresFocus = true;
            }
            if (tok is "insert" or "ins" && (runningMods & VoiceCommitRisk.ModifierFlags.Shift) != 0 &&
                (runningMods & (VoiceCommitRisk.ModifierFlags.Control | VoiceCommitRisk.ModifierFlags.Alt | VoiceCommitRisk.ModifierFlags.Win)) == 0)
            {
                requiresFocus = true;
            }
            if ((tok == "f4" && runningMods == VoiceCommitRisk.ModifierFlags.Alt) ||
                (tok == "q" && runningMods == VoiceCommitRisk.ModifierFlags.Control))
            {
                isQuit = true;
            }
            if ((tok == "l" && runningMods == VoiceCommitRisk.ModifierFlags.Control) ||
                (tok == "d" && runningMods == VoiceCommitRisk.ModifierFlags.Alt))
            {
                isAddressBar = true;
            }
        }

        bool quitMultiOrRepeated = isQuit && (repeat > 1 || nonModCount > 1);
        return (requiresFocus, isSubmit, isQuit, quitMultiOrRepeated, isAddressBar && nonModCount == 1);
    }

    internal static bool IsSubmitAction(WireAction action, IReadOnlyList<string> heldInputs) =>
        ClassifyKeyboardChord(action, heldInputs).IsSubmit;

    /// <summary>
    /// Returns <see langword="true"/> when <paramref name="action"/> requires an unbroken keyboard focus lease:
    /// plain/structured <c>text</c>, standalone or chorded <c>Return</c>/<c>Enter</c>, or clipboard paste
    /// (<c>Ctrl+V</c> / <c>Shift+Insert</c>, including split held modifiers and multi-key prefixes) (macOS PR #165).
    /// </summary>
    internal static bool RequiresKeyboardFocus(WireAction action, IReadOnlyList<string> heldInputs) =>
        ClassifyKeyboardChord(action, heldInputs).RequiresFocus;

    /// <summary>
    /// Detects Windows application/window quit shortcuts (<c>Alt+F4</c> or <c>Ctrl+Q</c>, including split held
    /// modifiers and multi-key prefixes) so the batch seals, trailing commands/stop are discarded, and a fresh
    /// screenshot is forced (#165).
    /// </summary>
    internal static bool IsQuitShortcut(WireAction action, IReadOnlyList<string> heldInputs, out bool isMultiActionOrRepeated)
    {
        var c = ClassifyKeyboardChord(action, heldInputs);
        isMultiActionOrRepeated = c.QuitMultiOrRepeated;
        return c.IsQuit;
    }

    internal static bool IsAddressBarShortcut(WireAction action, IReadOnlyList<string> heldInputs) =>
        ClassifyKeyboardChord(action, heldInputs).IsAddressBar;

    public static bool IsFieldNavigationKey(string key, IReadOnlyList<string> heldInputs) =>
        heldInputs.Count switch
        {
            0 => key.Trim().ToLowerInvariant() is "tab" or "f6",
            1 => IsFieldNavigationChord(heldInputs[0], key),
            _ => false
        };

    internal static bool IsFieldNavigation(WireAction action, IReadOnlyList<string> heldInputs)
    {
        if (action is PressKeysAction press)
            return IsFieldNavigationKey(press.Key, heldInputs);
        if (action is HoldAction hold)
            return IsFieldNavigationKey(hold.Target, heldInputs);
        if (action is not HotkeyAction hotkey)
            return false;
        var parts = hotkey.Chord.Split('+', StringSplitOptions.TrimEntries);
        if (parts.Length == 1)
            return IsFieldNavigationKey(parts[0], heldInputs);
        return parts.Length == 2 && heldInputs.Count == 0 && IsFieldNavigationChord(parts[0], parts[1]);
    }

    private static bool IsFieldNavigationChord(string modifierKey, string key) =>
        VoiceCommitRisk.TryParseModifierToken(modifierKey, out var modifier) &&
        (modifier, key.Trim().ToLowerInvariant()) is (VoiceCommitRisk.ModifierFlags.Shift, "tab")
            or (VoiceCommitRisk.ModifierFlags.Control, "l" or "f" or "k")
            or (VoiceCommitRisk.ModifierFlags.Alt, "d");

    public static bool IsExternalOsAction(WireAction action) =>
        action is MoveAction or ClickAction or ScrollAction or PressKeysAction or HoldAction or ReleaseAction or TextAction or HotkeyAction;

    public static string FormatCompactExternalActionDescription(WireAction action) => action switch
    {
        HotkeyAction h when !string.IsNullOrWhiteSpace(h.Chord) => $"hotkey {h.Chord}",
        HotkeyAction => "hotkey",
        PressKeysAction p when !string.IsNullOrWhiteSpace(p.Key) => p.Repeat > 1 ? $"press {p.Key} {p.Repeat}" : $"press {p.Key}",
        PressKeysAction => "press",
        ClickAction c => $"click {c.Button}",
        TextAction { IsStructured: true } => "text (document)",
        TextAction t when !string.IsNullOrEmpty(t.Literal) => t.Literal.Length > 24 ? $"text {t.Literal[..24]}…" : $"text {t.Literal}",
        TextAction => "text",
        MoveAction m => $"move {(int)Math.Round(m.X)},{(int)Math.Round(m.Y)}",
        ScrollAction s => $"scroll {s.Dy},{s.Dx}",
        HoldAction hold when !string.IsNullOrWhiteSpace(hold.Target) => $"hold {hold.Target}",
        HoldAction => "hold",
        ReleaseAction => "release",
        _ => action.GetType().Name
    };

    /// <summary>
    /// Determines whether a continuation turn should attach the bottom multi-display thumbnail strip (PR #33).
    /// Returns <c>true</c> on display switches/peeks/notices or periodic every-6th turns; <c>false</c> on rapid
    /// single-display continuations to save vision tokens.
    /// </summary>
    public static bool ShouldIncludeMultiDisplayStripOnContinuation(
        int completedModelTurns,
        bool isPeekingDisplay,
        bool holdingDisplaySwitchFrames,
        bool hasPendingDisplayNotice,
        int refreshInterval = ContinuationMultiDisplayStripRefreshInterval)
    {
        if (isPeekingDisplay || holdingDisplaySwitchFrames || hasPendingDisplayNotice)
            return true;
        if (refreshInterval <= 0)
            return false;
        return completedModelTurns > 0 && completedModelTurns % refreshInterval == 0;
    }

    public static bool ShouldSkipIntermediateCapture(WireAction current, WireAction? next, IWireProtocol wire)
    {
        if (next is null)
            return false;
        if (current is MoveAction && next is ClickAction or HoldAction)
            return true;
        if (next is SleepAction && current is not (SleepAction or InspectAction))
        {
            string? toolName = current switch
            {
                MoveAction => "move",
                ClickAction => "click",
                HoldAction => "hold",
                ReleaseAction => "release",
                TextAction => "text",
                PressKeysAction => "press",
                HotkeyAction => "hotkey",
                ScrollAction => "scroll",
                _ => null
            };
            if (toolName is not null && wire.RequiresPostActionObservation(toolName))
                return true;
        }
        return false;
    }

    /// <summary>
    /// Enforces the atomic Issue #35 + PR #42 state transition order for every finalized frame:
    /// 1. Set latest frame &amp; uncomposed primary backdrop (#27)
    /// 2. Update full-frame dimensions and overlay coordinate space (`UpdateCoordinateSpace`)
    /// 3. Switch overlay active display (`SetActiveDisplay`) and re-project (`SyncOverlayState`) when display changed
    /// 4. Publish <see cref="ActiveCapturedDisplayHandle"/> LAST so synchronous observers never read stale overlays.
    /// </summary>
    public CapturedFrame FinalizeCapturedFrame(CapturedFrame finalFrame, byte[]? backdropJpeg = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(finalFrame);

        byte[] uncomposedBackdrop = backdropJpeg is { Length: > 0 }
            ? backdropJpeg
            : finalFrame.EffectiveBackdropJpeg;
        CapturedFrame frameWithBackdrop = finalFrame.BackdropJpeg is { Length: > 0 }
            ? finalFrame
            : finalFrame with { BackdropJpeg = uncomposedBackdrop };

        // Serialize publication with session invalidation, but never invoke the UI while holding the gate.
        lock (_stateGate)
        {
            ct.ThrowIfCancellationRequested();
            Volatile.Write(ref _latestCapturedFrame, frameWithBackdrop);
            Volatile.Write(ref _latestBackdropJpeg, uncomposedBackdrop);
            RecordFullFrameDimensions(frameWithBackdrop);
        }
        _overlay.UpdateCoordinateSpace(frameWithBackdrop);

        // Step 3: Switch overlay active display and sync projection if the display changed.
        nint capturedDisplay = frameWithBackdrop.MonitorHandle;
        if (capturedDisplay != 0)
        {
            bool displayChanged = _overlay.ActiveDisplayHandle != capturedDisplay;
            _overlay.SetActiveDisplay(capturedDisplay);
            if (displayChanged)
                _overlay.SyncOverlayState();

            // Step 4 (PR #42 P2): Publish ActiveCapturedDisplayHandle LAST after overlay sync completes.
            bool handleChanged;
            lock (_stateGate)
            {
                ct.ThrowIfCancellationRequested();
                handleChanged = _activeCapturedDisplayHandle != capturedDisplay;
                _activeCapturedDisplayHandle = capturedDisplay;
            }
            if (handleChanged)
            {
                bool clearVisual = false;
                lock (_prefetchGate)
                {
                    if (_warmedSpeechStartFrame is { } warmed &&
                        warmed.Frame.MonitorHandle != 0 &&
                        warmed.Frame.MonitorHandle != capturedDisplay)
                    {
                        clearVisual = true;
                    }
                }
                if (clearVisual)
                    ClearWarmedSpeechStartFrame();
                ActiveDisplayChanged?.Invoke(capturedDisplay);
            }
        }

        return frameWithBackdrop;
    }

    public void ClearLatestFrame()
    {
        Volatile.Write(ref _latestCapturedFrame, null);
        Volatile.Write(ref _latestBackdropJpeg, null);
    }

    public void RecordExternalOsActionExecuted() => EndOnset(out _, out _, _clock(), preserveVisualWarmup: false);

    public long InvalidatePrewarmedFrames(bool preserveVisualWarmup = false) =>
        EndOnset(out _, out _, actionAt: null, preserveVisualWarmup: preserveVisualWarmup);

    public void ClearWarmedSpeechStartFrame()
    {
        CancellationTokenSource? visualCts;
        lock (_prefetchGate)
        {
            _visualWarmupGeneration++;
            _warmedSpeechStartFrame = null;
            visualCts = _visualWarmupCts;
            _visualWarmupCts = null;
        }
        CancelPrefetch(visualCts);
        OnVisualWarmupInvalidated?.Invoke();
    }

    internal void ClearWarmedSpeechStartFrameIfMatching(long expectedVisualGeneration, long expectedOnsetRevision)
    {
        CancellationTokenSource? visualCts = null;
        lock (_prefetchGate)
        {
            if (_visualWarmupGeneration != expectedVisualGeneration || _onsetRevision != expectedOnsetRevision)
                return;
            _visualWarmupGeneration++;
            _warmedSpeechStartFrame = null;
            visualCts = _visualWarmupCts;
            _visualWarmupCts = null;
        }
        // Cancel ONLY the detached per-instance CTS (never global OnVisualWarmupInvalidated) so a newer
        // onset that started after unlocking can NEVER have its visual KV warmup cancelled!
        CancelPrefetch(visualCts);
    }

    internal void DetachPrewarmedFrames(
        bool preserveVisualWarmup,
        out CancellationTokenSource? prefetchCts,
        out CancellationTokenSource? visualCts)
    {
        visualCts = null;
        lock (_prefetchGate)
        {
            _onsetRevision++;
            _prefetchedFrame = null;
            prefetchCts = _speechOnsetPrefetchCts;
            _speechOnsetPrefetchCts = null;
            if (!preserveVisualWarmup)
            {
                _visualWarmupGeneration++;
                _warmedSpeechStartFrame = null;
                visualCts = _visualWarmupCts;
                _visualWarmupCts = null;
            }
        }
    }

    internal static void CancelDetachedPrefetch(CancellationTokenSource? source) => CancelPrefetch(source);

    internal bool TrySetInFlightVisualWarmup(
        WarmedSpeechStartFrame candidate,
        long expectedVisualGeneration,
        long expectedOnsetRevision,
        CancellationTokenSource warmupCts)
    {
        CancellationTokenSource? previousVisualCts = null;
        bool installed = false;
        lock (_prefetchGate)
        {
            if (_visualWarmupGeneration == expectedVisualGeneration &&
                _onsetRevision == expectedOnsetRevision &&
                candidate.CapturedAtUtc >= _lastExternalActionAtUtc)
            {
                previousVisualCts = _visualWarmupCts;
                _visualWarmupCts = warmupCts;
                _warmedSpeechStartFrame = candidate with { IsWarmed = false };
                installed = true;
            }
        }
        CancelPrefetch(previousVisualCts);
        return installed;
    }

    internal bool TryPromoteInFlightVisualWarmup(
        string frameHash,
        long expectedVisualGeneration,
        CancellationTokenSource warmupCts)
    {
        lock (_prefetchGate)
        {
            if (_visualWarmupGeneration != expectedVisualGeneration ||
                !ReferenceEquals(_visualWarmupCts, warmupCts) ||
                _warmedSpeechStartFrame is not { IsWarmed: false } current ||
                !string.Equals(current.FrameHash, frameHash, StringComparison.Ordinal) ||
                current.CapturedAtUtc < _lastExternalActionAtUtc)
            {
                return false;
            }
            _warmedSpeechStartFrame = current with { IsWarmed = true };
            _visualWarmupCts = null;
            return true;
        }
    }

    internal void ClearInFlightVisualWarmupIfMatching(
        string frameHash,
        long expectedVisualGeneration,
        CancellationTokenSource warmupCts)
    {
        lock (_prefetchGate)
        {
            if (_visualWarmupGeneration != expectedVisualGeneration ||
                !ReferenceEquals(_visualWarmupCts, warmupCts))
            {
                return;
            }
            _visualWarmupCts = null;
            if (_warmedSpeechStartFrame is { IsWarmed: false } current &&
                string.Equals(current.FrameHash, frameHash, StringComparison.Ordinal))
            {
                _warmedSpeechStartFrame = null;
            }
        }
    }

    internal void ReplacePrefetchedFramePreservingOnset(
        CapturedFrame preservedFrame,
        long? preservedStreamSequence,
        long preservedDesktopRevision,
        long preservedScreenAccessRevision,
        DateTimeOffset originalCapturedAtUtc,
        int onsetPid,
        nint onsetWindowHandle,
        nint onsetDisplayHandle,
        long expectedOnsetRevision)
    {
        lock (_prefetchGate)
        {
            if (_onsetRevision != expectedOnsetRevision || originalCapturedAtUtc < _lastExternalActionAtUtc)
                return;
            _prefetchedFrame = new PrefetchedFrame(
                preservedFrame,
                originalCapturedAtUtc,
                onsetPid,
                onsetWindowHandle,
                onsetDisplayHandle,
                preservedStreamSequence,
                preservedDesktopRevision,
                preservedScreenAccessRevision);
        }
    }

    internal (WarmedSpeechStartFrame? Warmed, PrefetchedFrame? Prefetched, DateTimeOffset LastExternalAt, long OnsetRevision, long VisualGeneration)
        SnapshotOrConsumeInitialCandidates(bool consume)
    {
        CancellationTokenSource? prefetchCts = null;
        CancellationTokenSource? visualCts = null;
        WarmedSpeechStartFrame? warmed;
        PrefetchedFrame? prefetched;
        DateTimeOffset lastExternalAt;
        long onsetRevision;
        long visualGeneration;
        lock (_prefetchGate)
        {
            warmed = _warmedSpeechStartFrame is { IsWarmed: true } w ? w : null;
            prefetched = _prefetchedFrame;
            lastExternalAt = _lastExternalActionAtUtc;
            if (consume)
            {
                onsetRevision = ++_onsetRevision;
                visualGeneration = ++_visualWarmupGeneration;
                _prefetchedFrame = null;
                _warmedSpeechStartFrame = null;
                prefetchCts = _speechOnsetPrefetchCts;
                _speechOnsetPrefetchCts = null;
                visualCts = _visualWarmupCts;
                _visualWarmupCts = null;
            }
            else
            {
                onsetRevision = _onsetRevision;
                visualGeneration = _visualWarmupGeneration;
            }
        }
        if (consume)
        {
            CancelPrefetch(prefetchCts);
            CancelPrefetch(visualCts);
            OnVisualWarmupInvalidated?.Invoke();
        }
        return (warmed, prefetched, lastExternalAt, onsetRevision, visualGeneration);
    }

    private long EndOnset(
        out PrefetchedFrame? candidate,
        out DateTimeOffset lastExternalAt,
        DateTimeOffset? actionAt = null,
        bool preserveVisualWarmup = false)
    {
        CancellationTokenSource? toCancel;
        CancellationTokenSource? visualCts = null;
        long revision;
        lock (_prefetchGate)
        {
            revision = ++_onsetRevision;
            if (actionAt > _lastExternalActionAtUtc)
                _lastExternalActionAtUtc = actionAt.Value;
            lastExternalAt = _lastExternalActionAtUtc;
            candidate = _prefetchedFrame;
            _prefetchedFrame = null;
            toCancel = _speechOnsetPrefetchCts;
            _speechOnsetPrefetchCts = null;
            if (!preserveVisualWarmup)
            {
                _visualWarmupGeneration++;
                _warmedSpeechStartFrame = null;
                visualCts = _visualWarmupCts;
                _visualWarmupCts = null;
            }
        }
        CancelPrefetch(toCancel);
        if (!preserveVisualWarmup)
        {
            CancelPrefetch(visualCts);
            OnVisualWarmupInvalidated?.Invoke();
        }
        return revision;
    }

    private static void CancelPrefetch(CancellationTokenSource? source)
    {
        try { source?.Cancel(); }
        catch (ObjectDisposedException) { } // The capture completed and disposed its own source.
    }

    public Task PreFetchVoiceFrameAsync(int turnId, Func<bool> isScreenAccessEnabled, CancellationToken ct = default,
        long? onsetRevision = null) =>
        PreFetchVoiceFrameAsync(
            turnId,
            () => (isScreenAccessEnabled(), 0L, CancellationToken.None),
            ct,
            onsetRevision,
            onCapturedAsync: null);

    internal async Task PreFetchVoiceFrameAsync(
        int turnId,
        Func<(bool Enabled, long Revision, CancellationToken RevocationToken)> readScreenAccess,
        CancellationToken ct = default,
        long? onsetRevision = null,
        Func<CapturedFrame, DateTimeOffset, StreamThumbnailSample?, StreamThumbnailSample?, int, nint, nint, long, long, long, long, CancellationToken, Task>? onCapturedAsync = null)
    {
        if (ct.IsCancellationRequested)
            return;
        var initialAccess = readScreenAccess();
        if (!initialAccess.Enabled)
        {
            if (onsetRevision is null)
                InvalidatePrewarmedFrames(preserveVisualWarmup: false);
            return;
        }

        CancellationTokenSource linkedCts;
        CancellationTokenSource? previousCts;
        long assignedOnsetRev;
        long capturedVisualGen;
        lock (_prefetchGate)
        {
            // A queued worker may start *after* another onset, consumption or session stop.
            if (onsetRevision is { } expected && expected != _onsetRevision)
                return;
            assignedOnsetRev = ++_onsetRevision;
            capturedVisualGen = _visualWarmupGeneration;
            linkedCts = initialAccess.RevocationToken.CanBeCanceled
                ? CancellationTokenSource.CreateLinkedTokenSource(ct, initialAccess.RevocationToken)
                : CancellationTokenSource.CreateLinkedTokenSource(ct);
            previousCts = _speechOnsetPrefetchCts;
            _speechOnsetPrefetchCts = linkedCts;
            _prefetchedFrame = null;
        }

        try
        {
            CancelPrefetch(previousCts);
            var preAccess = readScreenAccess();
            if (linkedCts.IsCancellationRequested || !preAccess.Enabled || preAccess.Revision != initialAccess.Revision)
                return;

            DateTimeOffset onsetCaptureStartedAt = _clock();
            int onsetPid = _desktop.ActiveExternalProcessId;
            nint onsetWindowHandle = _desktop.ActiveExternalWindowHandle;
            nint onsetDisplayHandle = _desktop.ActiveDisplayHandle;
            long preDesktopRev = _desktop.CaptureDesktopRevision;
            StreamThumbnailSample? preSample = null;
            try
            {
                preSample = await _desktop.SampleMotionThumbnailAsync(linkedCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (linkedCts.IsCancellationRequested)
            {
                return;
            }
            catch
            {
                preSample = null;
            }

            preAccess = readScreenAccess();
            if (linkedCts.IsCancellationRequested || !preAccess.Enabled || preAccess.Revision != initialAccess.Revision)
                return;

            var sw = Stopwatch.StartNew();
            CapturedFrame frame = await _desktop.CaptureScreenAsync(highDetail: false, roiOnFullImage: null, linkedCts.Token)
                .ConfigureAwait(false);
            sw.Stop();

            DateTimeOffset capturedAt = _clock();
            var postAccess = readScreenAccess();
            if (!postAccess.Enabled || postAccess.Revision != initialAccess.Revision || linkedCts.IsCancellationRequested)
                return;

            // PR #111 (Round-1 P1-3/P1-9): Strictly verify foreground focus & display did not drift during
            // prewarm capture AND guard against A->B->A focus bounce by checking actual captured frame handles!
            int postPid = _desktop.ActiveExternalProcessId;
            nint postWindowHandle = _desktop.ActiveExternalWindowHandle;
            nint postDisplayHandle = _desktop.ActiveDisplayHandle;
            long postDesktopRev = _desktop.CaptureDesktopRevision;
            if (postPid != onsetPid ||
                postWindowHandle != onsetWindowHandle ||
                postDisplayHandle != onsetDisplayHandle ||
                postDesktopRev != preDesktopRev)
            {
                return;
            }
            if (frame.WindowHandle != 0 && onsetWindowHandle != 0 && frame.WindowHandle != onsetWindowHandle)
                return;
            if (frame.MonitorHandle != 0 && onsetDisplayHandle != 0 && frame.MonitorHandle != onsetDisplayHandle)
                return;

            StreamThumbnailSample? postSample = null;
            try
            {
                postSample = await _desktop.SampleMotionThumbnailAsync(linkedCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (linkedCts.IsCancellationRequested)
            {
                return;
            }
            catch
            {
                postSample = null;
            }

            postAccess = readScreenAccess();
            if (!postAccess.Enabled || postAccess.Revision != initialAccess.Revision || linkedCts.IsCancellationRequested)
                return;

            long? boundSequence = null;
            if (preSample is not null && postSample is not null &&
                !_desktop.HasPendingOverlayPublish &&
                preSample.DisplayHandle == postSample.DisplayHandle &&
                (frame.MonitorHandle == 0 || preSample.DisplayHandle == frame.MonitorHandle) &&
                preSample.Sequence == postSample.Sequence)
            {
                boundSequence = preSample.Sequence;
            }

            // Preserve uncomposed backdrop (#27) and guard against non-cancellable pre-action capture races (#29 review fix).
            byte[] backdrop = frame.EffectiveBackdropJpeg;
            CapturedFrame preserved = frame.BackdropJpeg is { Length: > 0 } ? frame : frame with { BackdropJpeg = backdrop };

            bool stored = false;
            lock (_prefetchGate)
            {
                if (ReferenceEquals(_speechOnsetPrefetchCts, linkedCts) && !linkedCts.IsCancellationRequested &&
                    onsetCaptureStartedAt >= _lastExternalActionAtUtc &&
                    capturedAt >= _lastExternalActionAtUtc)
                {
                    _prefetchedFrame = new PrefetchedFrame(
                        preserved,
                        capturedAt,
                        onsetPid,
                        onsetWindowHandle,
                        onsetDisplayHandle,
                        boundSequence,
                        postDesktopRev,
                        initialAccess.Revision);
                    stored = true;
                }
            }

            if (stored)
            {
                _telemetry.RecordEvent("voice.prefetch_frame", turnId, new Dictionary<string, object?>
                {
                    ["frame_id"] = preserved.FrameId,
                    ["width"] = preserved.ImageWidth,
                    ["height"] = preserved.ImageHeight,
                    ["app"] = preserved.ActiveApp,
                    ["capture_ms"] = sw.ElapsedMilliseconds
                });

                if (onCapturedAsync is not null)
                {
                    await onCapturedAsync(
                        preserved,
                        onsetCaptureStartedAt,
                        preSample,
                        postSample,
                        onsetPid,
                        onsetWindowHandle,
                        onsetDisplayHandle,
                        postDesktopRev,
                        initialAccess.Revision,
                        capturedVisualGen,
                        assignedOnsetRev,
                        linkedCts.Token).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Expected when invalidated by an external action, screen-access revoke, or newer voice onset.
        }
        finally
        {
            lock (_prefetchGate)
            {
                if (ReferenceEquals(_speechOnsetPrefetchCts, linkedCts))
                    _speechOnsetPrefetchCts = null;
            }
            linkedCts.Dispose();
        }
    }

    /// <summary>
    /// Pure read-only peek of a fresh non-stale prefetched voice frame without consuming or mutating session state
    /// (used by TTFT-4 speculative inference launch so a speculative miss preserves the valid onset frame for fallback, PR #53).
    /// </summary>
    public bool TryPeekFreshPrefetchedFrame(out CapturedFrame? frame, out double ageMs) =>
        TryPeekFreshPrefetchedFrame(out frame, out ageMs, out _, out _, out _);

    /// <summary>
    /// Pure read-only peek returning both the prefetched frame and the exact speech-onset focus context
    /// <c>(onsetPid, onsetWindowHandle, onsetDisplayHandle)</c> for fail-closed drift validation (PR #111).
    /// </summary>
    public bool TryPeekFreshPrefetchedFrame(
        out CapturedFrame? frame,
        out double ageMs,
        out int onsetPid,
        out nint onsetWindowHandle,
        out nint onsetDisplayHandle)
    {
        frame = null;
        ageMs = double.PositiveInfinity;
        onsetPid = 0;
        onsetWindowHandle = 0;
        onsetDisplayHandle = 0;

        PrefetchedFrame? candidate;
        DateTimeOffset lastExternalAt;
        lock (_prefetchGate)
        {
            candidate = _prefetchedFrame;
            lastExternalAt = _lastExternalActionAtUtc;
        }

        if (candidate is null)
            return false;
        if (candidate.CapturedAtUtc < lastExternalAt || candidate.Frame.CapturedAtUtc < lastExternalAt)
            return false;

        ageMs = (_clock() - candidate.CapturedAtUtc).TotalMilliseconds;
        if (ageMs < 0 || ageMs >= _options.PrefetchedFrameMaxAgeMs)
            return false;

        frame = candidate.Frame;
        onsetPid = candidate.OnsetPid;
        onsetWindowHandle = candidate.OnsetWindowHandle;
        onsetDisplayHandle = candidate.OnsetDisplayHandle;
        return true;
    }

    /// <summary>
    /// Unified SSOT fail-closed compatibility check for a speech-onset prefetched frame across BOTH speculative
    /// peeking and formal fallback consumption (PR #111 Round-1 P1-3): verifies PID, onset window/display handles,
    /// actual captured frame window/monitor handles (catching A->B->A bounces), and live handles.
    /// </summary>
    public static bool IsPrefetchedFrameCompatible(
        CapturedFrame frame,
        int onsetPid,
        nint onsetWindowHandle,
        nint onsetDisplayHandle,
        int livePid,
        nint liveWindowHandle,
        nint liveDisplayHandle)
    {
        if (onsetPid != livePid)
            return false;

        bool hasWindowContext = onsetPid != 0 || livePid != 0 ||
                                onsetWindowHandle != 0 || liveWindowHandle != 0;
        if (hasWindowContext)
        {
            if (onsetWindowHandle == 0 || liveWindowHandle == 0 || onsetWindowHandle != liveWindowHandle)
                return false;
            if (frame.WindowHandle != 0 && frame.WindowHandle != liveWindowHandle)
                return false;
        }

        bool hasDisplayContext = onsetDisplayHandle != 0 || liveDisplayHandle != 0;
        if (hasDisplayContext)
        {
            if (onsetDisplayHandle == 0 || liveDisplayHandle == 0 || onsetDisplayHandle != liveDisplayHandle)
                return false;
            if (frame.MonitorHandle != 0 && frame.MonitorHandle != liveDisplayHandle)
                return false;
        }

        return true;
    }

    public bool TryConsumeFreshPrefetchedFrame(
        bool invalidatedByInterruptedTurn,
        out CapturedFrame? frame,
        out double ageMs)
    {
        frame = null;
        ageMs = double.PositiveInfinity;

        long revision = EndOnset(out var candidate, out var lastExternalAt);

        if (invalidatedByInterruptedTurn || candidate is null)
            return false;

        // Issue #29: reject prewarmed frames captured before the last executed external OS action.
        if (candidate.CapturedAtUtc < lastExternalAt || candidate.Frame.CapturedAtUtc < lastExternalAt)
            return false;

        ageMs = (_clock() - candidate.CapturedAtUtc).TotalMilliseconds;
        if (ageMs < 0 || ageMs >= _options.PrefetchedFrameMaxAgeMs)
            return false;

        // PR #111 Round-1 P1-3: Central fail-closed focus & display drift check at formal consumption boundary!
        int livePid = _desktop.ActiveExternalProcessId;
        nint liveWindow = _desktop.ActiveExternalWindowHandle;
        nint liveDisplay = _desktop.ActiveDisplayHandle;
        if (!IsPrefetchedFrameCompatible(
                candidate.Frame,
                candidate.OnsetPid,
                candidate.OnsetWindowHandle,
                candidate.OnsetDisplayHandle,
                livePid,
                liveWindow,
                liveDisplay))
        {
            return false;
        }

        // Foreground probes run outside the gate. Reject any intervening input, new
        // onset or permission/session change even when the clock did not advance.
        ageMs = (_clock() - candidate.CapturedAtUtc).TotalMilliseconds;
        lock (_prefetchGate)
        {
            if (revision != _onsetRevision || ageMs < 0 || ageMs >= _options.PrefetchedFrameMaxAgeMs)
                return false;
            frame = candidate.Frame;
            return true;
        }
    }

    internal bool VerifyOnsetRevisionStillCurrent(long revision)
    {
            lock (_prefetchGate)
                return revision == _onsetRevision;
    }

    /// <summary>
    /// Guard 2 (aligned with macOS PR #47 + PR #80 + Windows 11 SearchHost foreground reuse):
    /// Evaluates post-hotkey search launcher visibility against the pre-hotkey snapshot so a
    /// pre-existing unfocused modern overlay window cannot trigger a false positive when
    /// `hotkey search` failed to open, while:
    /// 1) Reused focused query (<c>preSnapshot.QueryFocus != null</c>) strictly requires the SAME
    ///    focused launcher window to still own keyboard focus;
    /// 2) Fresh <c>hotkey search</c> where Windows 11 activated &amp; focused a reused <c>SearchHost</c>
    ///    window (<c>postSnapshot.QueryFocus != null</c>) passes cleanly instead of false-negativing;
    /// 3) Unfocused classic search or newly created modern overlay window handles pass as before,
    ///    and <c>preSnapshot == null</c> fails closed for unfocused overlays.
    /// </summary>
    public static bool IsSearchLauncherVisibleAfterHotkey(
        SearchLauncherWindowSnapshot? preSnapshot,
        SearchLauncherWindowSnapshot postSnapshot)
    {
        ArgumentNullException.ThrowIfNull(postSnapshot);
        if (postSnapshot.ExternalEditableFocusDetected)
            return false;

        if (preSnapshot?.QueryFocus is { } reusedFocus)
            return postSnapshot.QueryFocus == reusedFocus;

        if (postSnapshot.ClassicWindowHandles.Count > 0)
            return true;

        // PR #47 fail-closed guard: when pre-hotkey Win32 window enumeration transiently failed
        // (preSnapshot == null), never trust a modern overlay window (even if focused, it could be pre-existing).
        if (preSnapshot is null)
            return false;

        if (postSnapshot.QueryFocus is not null)
            return true;

        foreach (nint handle in postSnapshot.OverlayWindowHandles)
        {
            if (!preSnapshot.OverlayWindowHandles.Contains(handle))
                return true;
        }
        return false;
    }

    /// <summary>
    /// Deterministic polling verification that Windows Search overlay (`Win+S` / `hotkey search`) visibly opened
    /// (or retained reused query focus per PR #80) before trailing keyboard/text commands run in the same batch.
    /// Carry the actual query owner out of the successful probe. A new visible window alone
    /// is not permission to type into whichever window happens to be in front.
    /// </summary>
    public const int SearchCommitReprobeIntervalMs = 20;
    public const int SearchCommitReprobeMaxAttempts = 2;

    public async Task<(bool? Visible, SearchLauncherQueryFocus? Focus)> VerifySearchLauncherVisibleAsync(
        AdaptiveWaitController waitController,
        long epoch,
        CancellationToken ct,
        bool usePreHotkeySnapshot = false,
        SearchLauncherWindowSnapshot? preHotkeySnapshot = null,
        bool requireQueryFocus = false)
    {
        var detailed = await VerifySearchLauncherDetailedAsync(
            waitController,
            epoch,
            ct,
            usePreHotkeySnapshot: usePreHotkeySnapshot,
            preHotkeySnapshot: preHotkeySnapshot,
            requireQueryFocus: requireQueryFocus,
            requirement: SearchReadinessRequirement.QueryReady,
            sameTurnQueryDeliveredWindowHandle: null).ConfigureAwait(false);
        return (detailed.Visible, detailed.QueryFocus);
    }

    /// <summary>
    /// Detailed 4-state Search launcher verification (PR #47 + PR #80 + macOS PR #173):
    /// - Enforces <see cref="SearchLauncherWindowSnapshot.ExternalEditableFocusDetected"/> red line FIRST;
    /// - Always validates and returns the freshly acquired snapshot (eliminating sticky <c>ActionOnly</c> re-probe);
    /// - Supports <see cref="SearchReadinessRequirement.QueryOrResultReady"/> for unmodified submit/selection keys
    ///   while keeping <see cref="SearchReadinessRequirement.QueryReady"/> strict for typing/editing commands;
    /// - Never returns <c>TargetWindowHandle == 0</c> on <c>ResultReady</c> and never forges <c>QueryFocus</c>.
    /// </summary>
    public async Task<SearchLauncherVerificationResult> VerifySearchLauncherDetailedAsync(
        AdaptiveWaitController waitController,
        long epoch,
        CancellationToken ct,
        bool usePreHotkeySnapshot = false,
        SearchLauncherWindowSnapshot? preHotkeySnapshot = null,
        bool requireQueryFocus = false,
        SearchReadinessRequirement requirement = SearchReadinessRequirement.QueryReady,
        nint? sameTurnQueryDeliveredWindowHandle = null,
        nint? boundSearchWindowHandle = null,
        Func<bool>? focusGenerationMatches = null)
    {
        int pollMs = Math.Max(1, _options.SearchLauncherVerificationPollIntervalMs);
        int timeoutMs = Math.Max(pollMs, _options.SearchLauncherVerificationTimeoutMs);
        int maxIntervals = Math.Max(1, timeoutMs / pollMs);

        if (usePreHotkeySnapshot)
        {
            // PR #80 + PR #173 R2 P1 #3: Distinguish ALREADY-BOUND Search panel (either QueryFocus or bound
            // ResultReady/turn-opened HWND) from a cold Win+S launch! Bound panels NEVER enter the cold-open
            // external-focus poll loop and strictly enforce original HWND + FocusGeneration on every probe!
            SearchLauncherQueryFocus? reusedFocus = preHotkeySnapshot?.QueryFocus;
            nint effectiveBoundHwnd = boundSearchWindowHandle is { } bh && bh != 0
                ? bh
                : (reusedFocus?.WindowHandle ?? 0);
            if (reusedFocus is not null || effectiveBoundHwnd != 0)
            {
                SearchLauncherWindowSnapshot? latestReuseSnap = null;
                SearchOverlayState latestReuseState = SearchOverlayState.Closed;
                int maxReprobes = Math.Min(SearchCommitReprobeMaxAttempts, maxIntervals);
                for (int probe = 0; probe <= maxReprobes; probe++)
                {
                    if (ct.IsCancellationRequested || waitController.EpochCoordinator.CurrentEpoch != epoch)
                        return new SearchLauncherVerificationResult(false, SearchOverlayState.Closed, null, 0, latestReuseSnap);
                    if (focusGenerationMatches is not null && !focusGenerationMatches())
                        return new SearchLauncherVerificationResult(false, SearchOverlayState.ActionOnly, null, 0, latestReuseSnap);

                    var (reuseActive, reuseCurrent) = _desktop.CaptureSearchLauncherSnapshot();
                    if (!reuseActive)
                        return new SearchLauncherVerificationResult(false, SearchOverlayState.Closed, null, 0, null);

                    latestReuseSnap = reuseCurrent;
                    if (focusGenerationMatches is not null && !focusGenerationMatches())
                        return new SearchLauncherVerificationResult(false, SearchOverlayState.ActionOnly, null, 0, latestReuseSnap);
                    if (reuseCurrent is null || reuseCurrent.ExternalEditableFocusDetected)
                    {
                        latestReuseState = ClassifySearchOverlay(reuseCurrent);
                        return new SearchLauncherVerificationResult(false, latestReuseState, null, 0, latestReuseSnap);
                    }

                    nint? continuityForBound =
                        sameTurnQueryDeliveredWindowHandle is { } cont &&
                        cont != 0 &&
                        (effectiveBoundHwnd == 0 || cont == effectiveBoundHwnd)
                            ? cont
                            : null;
                    latestReuseState = ClassifySearchOverlay(reuseCurrent, continuityForBound);

                    if (latestReuseState == SearchOverlayState.QueryReady)
                    {
                        bool queryMatches = reusedFocus is not null
                            ? reuseCurrent.QueryFocus == reusedFocus
                            : (reuseCurrent.QueryFocus is { } liveQf &&
                               (liveQf.IsInjected || liveQf.WindowHandle == effectiveBoundHwnd));
                        if (queryMatches)
                        {
                            nint targetHwnd = reuseCurrent.QueryFocus?.WindowHandle ?? effectiveBoundHwnd;
                            return new SearchLauncherVerificationResult(
                                true, SearchOverlayState.QueryReady, reuseCurrent.QueryFocus, targetHwnd, reuseCurrent, reuseCurrent.VerifiedControl);
                        }
                    }

                    if (latestReuseState == SearchOverlayState.ResultReady &&
                        requirement == SearchReadinessRequirement.QueryOrResultReady)
                    {
                        nint resultHwnd = ResolveSearchTargetWindowHandle(reuseCurrent, SearchOverlayState.ResultReady, continuityForBound);
                        bool hwndMatches = resultHwnd != 0 &&
                            ((reusedFocus?.IsInjected == true) ||
                             (effectiveBoundHwnd != 0 && resultHwnd == effectiveBoundHwnd));
                        if (hwndMatches)
                        {
                            return new SearchLauncherVerificationResult(
                                true, SearchOverlayState.ResultReady, QueryFocus: null, TargetWindowHandle: resultHwnd, LatestSnapshot: reuseCurrent, VerifiedControl: reuseCurrent.VerifiedControl);
                        }
                    }

                    if (latestReuseState == SearchOverlayState.Closed || probe >= maxReprobes)
                        break;

                    bool slept = await waitController.SleepCheckingEpochAsync(SearchCommitReprobeIntervalMs, epoch, ct).ConfigureAwait(false);
                    if (!slept)
                        return new SearchLauncherVerificationResult(false, SearchOverlayState.Closed, null, 0, latestReuseSnap);
                    if (focusGenerationMatches is not null && !focusGenerationMatches())
                        return new SearchLauncherVerificationResult(false, SearchOverlayState.ActionOnly, null, 0, latestReuseSnap);
                }

                return new SearchLauncherVerificationResult(false, latestReuseState, null, 0, latestReuseSnap);
            }

            var remainingPreOverlay = preHotkeySnapshot is not null
                ? new HashSet<nint>(preHotkeySnapshot.OverlayWindowHandles)
                : null;
            SearchLauncherWindowSnapshot? latestSnap = null;
            SearchOverlayState latestState = SearchOverlayState.Closed;

            for (int attempt = 0; attempt <= maxIntervals; attempt++)
            {
                if (ct.IsCancellationRequested || waitController.EpochCoordinator.CurrentEpoch != epoch)
                    return new SearchLauncherVerificationResult(false, SearchOverlayState.Closed, null, 0, latestSnap);

                var (active, current) = _desktop.CaptureSearchLauncherSnapshot();
                if (!active)
                    return new SearchLauncherVerificationResult(false, SearchOverlayState.Closed, null, 0, null);

                latestSnap = current;
                if (current is not null)
                {
                    if (remainingPreOverlay is not null)
                        remainingPreOverlay.IntersectWith(current.OverlayWindowHandles);

                    latestState = ClassifySearchOverlay(current, sameTurnQueryDeliveredWindowHandle);
                    if (current.ExternalEditableFocusDetected)
                    {
                        // PR #173 R1 P1 #5: On a cold Win+S launch, the original foreground app (e.g. Notepad)
                        // may remain foreground for 50-150ms while SearchHost activates asynchronously.
                        // NEVER authorize dispatch while ExternalEditableFocusDetected is true, but allow the
                        // bounded startup poll budget to continue until Search takes focus or timeout expires!
                        if (attempt >= maxIntervals)
                            return new SearchLauncherVerificationResult(false, latestState, null, 0, current);
                    }
                    else
                    {
                        SearchLauncherWindowSnapshot? effectivePre = preHotkeySnapshot is not null
                            ? new SearchLauncherWindowSnapshot(preHotkeySnapshot.ClassicWindowHandles, remainingPreOverlay!)
                            : null;

                        if (latestState == SearchOverlayState.QueryReady &&
                            IsSearchLauncherVisibleAfterHotkey(effectivePre, current))
                        {
                            nint targetHwnd = current.QueryFocus?.WindowHandle ?? 0;
                            if (!requireQueryFocus || targetHwnd != 0)
                            {
                                return new SearchLauncherVerificationResult(
                                    true, SearchOverlayState.QueryReady, current.QueryFocus, targetHwnd, current, current.VerifiedControl);
                            }
                        }
                        else if (latestState == SearchOverlayState.ResultReady &&
                                 requirement == SearchReadinessRequirement.QueryOrResultReady)
                        {
                            nint targetHwnd = ResolveSearchTargetWindowHandle(current, SearchOverlayState.ResultReady, sameTurnQueryDeliveredWindowHandle);
                            if (targetHwnd != 0 &&
                                (effectivePre is not null || sameTurnQueryDeliveredWindowHandle == targetHwnd))
                            {
                                return new SearchLauncherVerificationResult(
                                    true, SearchOverlayState.ResultReady, QueryFocus: null, TargetWindowHandle: targetHwnd, LatestSnapshot: current, VerifiedControl: current.VerifiedControl);
                            }
                        }
                        else if (!requireQueryFocus &&
                                 latestState != SearchOverlayState.Closed &&
                                 requirement == SearchReadinessRequirement.QueryReady &&
                                 current.QueryFocus is null &&
                                 current.ResultReadyWindowHandle is null &&
                                 IsSearchLauncherVisibleAfterHotkey(effectivePre, current))
                        {
                            // Preserve legacy non-input-observed classic/new-overlay visibility check when QueryFocus wasn't required.
                            return new SearchLauncherVerificationResult(
                                true, latestState, current.QueryFocus, 0, current);
                        }
                    }
                }

                if (attempt < maxIntervals)
                {
                    bool completed = await waitController.SleepCheckingEpochAsync(pollMs, epoch, ct).ConfigureAwait(false);
                    if (!completed)
                        return new SearchLauncherVerificationResult(false, SearchOverlayState.Closed, null, 0, latestSnap);
                }
            }

            return new SearchLauncherVerificationResult(false, latestState, null, 0, latestSnap);
        }

        bool? initial = _desktop.CheckSearchLauncherVisible();
        if (initial is null)
            return new SearchLauncherVerificationResult(null, SearchOverlayState.Closed, null, 0, null);
        if (initial == true)
            return new SearchLauncherVerificationResult(true, SearchOverlayState.QueryReady, null, 0, null);

        for (int attempt = 1; attempt <= maxIntervals; attempt++)
        {
            bool completed = await waitController.SleepCheckingEpochAsync(pollMs, epoch, ct).ConfigureAwait(false);
            if (!completed)
                return new SearchLauncherVerificationResult(false, SearchOverlayState.Closed, null, 0, null);

            bool? visible = _desktop.CheckSearchLauncherVisible();
            if (visible is null)
                return new SearchLauncherVerificationResult(null, SearchOverlayState.Closed, null, 0, null);
            if (visible == true)
                return new SearchLauncherVerificationResult(true, SearchOverlayState.QueryReady, null, 0, null);
        }

        return new SearchLauncherVerificationResult(false, SearchOverlayState.Closed, null, 0, null);
    }

    /// <summary>Returns <see langword="true"/> iff <paramref name="point"/> lies strictly within <paramref name="desktopBounds"/> (PR #122).</summary>
    public static bool IsPointWithinDisplayBounds(DesktopPixel point, PixelRect desktopBounds) =>
        desktopBounds.IsValid &&
        point.X >= desktopBounds.Left && point.X < desktopBounds.Right &&
        point.Y >= desktopBounds.Top && point.Y < desktopBounds.Bottom;

    /// <summary>
    /// Projects a desktop physical pixel onto clamped <c>0..(ImageWidth-1)</c>, <c>0..(ImageHeight-1)</c> picture coordinates
    /// strictly when the point lies inside <paramref name="frame"/>'s display bounds (and inside
    /// <see cref="CapturedFrame.ZoomRegionInFullImage"/> when <see cref="CapturedFrame.IsZoomed"/> is set) (PR #122).
    /// </summary>
    public static bool TryMapScreenPointToClampedPicturePx(
        DesktopPixel screenPoint,
        CapturedFrame frame,
        out int imageX,
        out int imageY)
    {
        imageX = 0;
        imageY = 0;
        if (frame is null || frame.ImageWidth <= 0 || frame.ImageHeight <= 0 ||
            !IsPointWithinDisplayBounds(screenPoint, frame.DesktopBounds))
        {
            return false;
        }

        double rawX;
        double rawY;
        if (frame.IsZoomed)
        {
            if (frame.ZoomRegionInFullImage is not { IsValid: true } roi ||
                frame.EffectiveFullWidth <= 0 ||
                frame.EffectiveFullHeight <= 0)
            {
                return false;
            }

            double fullX = (screenPoint.X - frame.DesktopBounds.Left) * (double)frame.EffectiveFullWidth / frame.DesktopBounds.Width;
            double fullY = (screenPoint.Y - frame.DesktopBounds.Top) * (double)frame.EffectiveFullHeight / frame.DesktopBounds.Height;
            if (!double.IsFinite(fullX) || !double.IsFinite(fullY) ||
                fullX < roi.Left || fullX >= roi.Right ||
                fullY < roi.Top || fullY >= roi.Bottom)
            {
                return false;
            }

            rawX = (fullX - roi.Left) * (double)frame.ImageWidth / roi.Width;
            rawY = (fullY - roi.Top) * (double)frame.ImageHeight / roi.Height;
        }
        else
        {
            rawX = (screenPoint.X - frame.DesktopBounds.Left) * (double)frame.ImageWidth / frame.DesktopBounds.Width;
            rawY = (screenPoint.Y - frame.DesktopBounds.Top) * (double)frame.ImageHeight / frame.DesktopBounds.Height;
        }

        if (!double.IsFinite(rawX) || !double.IsFinite(rawY))
            return false;

        imageX = Math.Clamp((int)Math.Round(rawX, MidpointRounding.AwayFromZero), 0, frame.ImageWidth - 1);
        imageY = Math.Clamp((int)Math.Round(rawY, MidpointRounding.AwayFromZero), 0, frame.ImageHeight - 1);
        return true;
    }

    /// <summary>
    /// Formats a concise picture-pixel continuation hint (<c>"&lt;action&gt; at (X,Y) in picture px"</c>)
    /// guarded against out-of-display cached pointer points and clamped to <c>0..(W-1)</c>, <c>0..(H-1)</c> (PR #122).
    /// </summary>
    public static string? FormatLastPointerHint(
        string actionName,
        DesktopPixel? screenPoint,
        (double X, double Y)? fallbackImagePoint,
        CapturedFrame? frame)
    {
        if (string.IsNullOrWhiteSpace(actionName) || frame is null || frame.ImageWidth <= 0 || frame.ImageHeight <= 0)
            return null;

        int x;
        int y;
        if (screenPoint is { } sp)
        {
            if (!TryMapScreenPointToClampedPicturePx(sp, frame, out x, out y))
                return null;
        }
        else if (fallbackImagePoint is { } fp &&
                 double.IsFinite(fp.X) && double.IsFinite(fp.Y) &&
                 fp.X >= 0.0 && fp.X < frame.ImageWidth &&
                 fp.Y >= 0.0 && fp.Y < frame.ImageHeight)
        {
            x = Math.Clamp((int)Math.Round(fp.X, MidpointRounding.AwayFromZero), 0, frame.ImageWidth - 1);
            y = Math.Clamp((int)Math.Round(fp.Y, MidpointRounding.AwayFromZero), 0, frame.ImageHeight - 1);
        }
        else
        {
            return null;
        }

        return $"{actionName.Trim()} at ({x},{y}) in picture px";
    }

    public static List<FrameAttachment> SelectContinuationScreenshots(
        List<FrameAttachment> recalled,
        List<FrameAttachment> explicitFrames,
        FrameAttachment? settledFrame,
        int maxCount)
    {
        var combined = new List<FrameAttachment>(recalled.Count + explicitFrames.Count + (settledFrame is null ? 0 : 1));
        combined.AddRange(recalled);
        combined.AddRange(explicitFrames);

        if (settledFrame is null)
        {
            if (combined.Count <= maxCount)
                return combined;
            return combined.Skip(combined.Count - maxCount).ToList();
        }

        if (combined.Count + 1 <= maxCount)
        {
            combined.Add(settledFrame);
            return combined;
        }

        int otherSlots = Math.Max(0, maxCount - 1);
        var selected = otherSlots == 0
            ? new List<FrameAttachment>(1)
            : combined.Skip(combined.Count - otherSlots).ToList();
        selected.Add(settledFrame);
        return selected;
    }

    /// <summary>
    /// Anti-drift thumbnail &amp; window-geometry snapshot used to detect truly unchanged screens after
    /// pure <c>sleep</c> continuation batches and substitute <c>[Screen unchanged after sleep]</c>
    /// (aligned 1:1 with macOS PR #62 <c>SleepScreenSnapshot</c>).
    /// </summary>
    public readonly record struct SleepScreenSnapshot(
        nint MonitorHandle,
        PixelRect DesktopBounds,
        int ImageWidth,
        int ImageHeight,
        nint WindowHandle,
        string ActiveApp,
        PixelRect? WindowBounds,
        byte[] Thumbnail)
    {
        public const double UnchangedMaxBlockMadThreshold = 2.0;

        public static SleepScreenSnapshot? TryCreate(CapturedFrame? frame)
        {
            if (frame is null ||
                frame.Jpeg is not { Length: > 0 } ||
                frame.LumaThumbnail is not { Length: > 0 } ||
                frame.ImageWidth <= 0 ||
                frame.ImageHeight <= 0 ||
                !frame.DesktopBounds.IsValid ||
                frame.IsZoomed)
            {
                return null;
            }

            return new SleepScreenSnapshot(
                frame.MonitorHandle,
                frame.DesktopBounds,
                frame.ImageWidth,
                frame.ImageHeight,
                frame.WindowHandle,
                frame.ActiveApp ?? string.Empty,
                frame.WindowBounds,
                frame.LumaThumbnail);
        }

        public double? TryUnchangedMaxBlockMad(SleepScreenSnapshot other)
        {
            if (MonitorHandle != other.MonitorHandle ||
                DesktopBounds != other.DesktopBounds ||
                ImageWidth != other.ImageWidth ||
                ImageHeight != other.ImageHeight ||
                WindowHandle != other.WindowHandle ||
                !string.Equals(ActiveApp, other.ActiveApp, StringComparison.Ordinal) ||
                WindowBounds != other.WindowBounds ||
                Thumbnail.Length != other.Thumbnail.Length)
            {
                return null;
            }

            double mad = ComputeThumbnailMaxBlockMad(Thumbnail, other.Thumbnail);
            return mad < UnchangedMaxBlockMadThreshold ? mad : null;
        }

        public bool Matches(SleepScreenSnapshot other) => TryUnchangedMaxBlockMad(other).HasValue;
    }

    public static bool IsScreenUnchangedAfterSleep(CapturedFrame? previous, CapturedFrame? current) =>
        SleepScreenSnapshot.TryCreate(previous) is { } prev &&
        SleepScreenSnapshot.TryCreate(current) is { } curr &&
        prev.Matches(curr);

    /// <summary>
    /// Computes the maximum per-block mean absolute difference across 4×4 blocks on a 32×20 luma thumbnail
    /// (falling back to chunked 16-byte blocks for non-640 lengths), catching small localized UI changes
    /// (spinners, caret, dialog text) that global whole-frame MAD can average away (aligned with macOS PR #62).
    /// </summary>
    public static double ComputeThumbnailMaxBlockMad(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b)
    {
        if (a.Length == 0 || a.Length != b.Length)
            return double.PositiveInfinity;

        const int thumbWidth = 32;
        const int thumbHeight = 20;
        const int blockSize = 4;
        if (a.Length == thumbWidth * thumbHeight)
        {
            double maxMad = 0.0;
            for (int by = 0; by < thumbHeight; by += blockSize)
            {
                for (int bx = 0; bx < thumbWidth; bx += blockSize)
                {
                    int sum = 0;
                    for (int dy = 0; dy < blockSize; dy++)
                    {
                        int rowOffset = (by + dy) * thumbWidth + bx;
                        for (int dx = 0; dx < blockSize; dx++)
                            sum += Math.Abs(a[rowOffset + dx] - b[rowOffset + dx]);
                    }
                    double blockMad = sum / (double)(blockSize * blockSize);
                    if (blockMad > maxMad)
                        maxMad = blockMad;
                }
            }
            return maxMad;
        }

        // Generic fallback for custom thumbnail sizes
        double fallbackMax = 0.0;
        const int chunk = 16;
        for (int i = 0; i < a.Length; i += chunk)
        {
            int len = Math.Min(chunk, a.Length - i);
            int sum = 0;
            for (int j = 0; j < len; j++)
                sum += Math.Abs(a[i + j] - b[i + j]);
            double m = sum / (double)len;
            if (m > fallbackMax)
                fallbackMax = m;
        }
        return fallbackMax;
    }

    public void RecordFullFrameDimensions(CapturedFrame frame)
    {
        lock (_stateGate)
        {
            if (frame.FullImageWidth > 0 && frame.FullImageHeight > 0)
            {
                _lastFullFrameWidth = frame.FullImageWidth;
                _lastFullFrameHeight = frame.FullImageHeight;
            }
            else if (!frame.IsZoomed && frame.ImageWidth > 0 && frame.ImageHeight > 0)
            {
                _lastFullFrameWidth = frame.ImageWidth;
                _lastFullFrameHeight = frame.ImageHeight;
            }
        }
    }

    public void Reset()
    {
        InvalidatePrewarmedFrames();
        lock (_prefetchGate)
            _lastExternalActionAtUtc = DateTimeOffset.MinValue;
        lock (_stateGate)
        {
            _activeCapturedDisplayHandle = 0;
            _lastFullFrameWidth = 0;
            _lastFullFrameHeight = 0;
            ClearLatestFrame();
        }
    }
}
