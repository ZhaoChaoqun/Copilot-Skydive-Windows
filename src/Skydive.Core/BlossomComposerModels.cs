namespace Skydive.Core;

// MARK: - Minimalist Blossom Status + Stop Pill Model & Tight Contact Shadow Layout (PR #59 + PR #65 + PR #79)

/// <summary>
/// Pure geometry &amp; contact-shadow invariants for the Blossom Status Pill (aligned 1:1 with macOS PR #79
/// <c>BlossomStatusPillLayout</c>), ensuring the status pill's full 2σ shadow reach stays strictly inside
/// the HUD panel padding (zero clipped grey rectangle edges) and the Blossom orb shadow stays tight above the 8 DIP gap.
/// </summary>
public static class BlossomStatusPillLayout
{
    public const double PillHeight = 28.0;
    public const double MinPillWidth = 94.0;
    public const double MaxPillWidth = 268.0;
    public const double PanelPadX = 16.0;
    public const double PanelPadY = 12.0;
    public const double GapBelowBlossom = 8.0;

    /// <summary>Tight 1σ contact shadow radius (3 DIP; 2σ WPF DropShadowEffect BlurRadius = 6 DIP).</summary>
    public const double PillShadowRadius = 3.0;
    public const double PillShadowOffsetY = 1.5;
    public const double PillShadowTailMultiplier = 2.0;
    public const double PillShadowWpfBlurRadius = PillShadowRadius * PillShadowTailMultiplier;

    /// <summary>Softened Blossom orb contact shadow to avoid darkening the 8 DIP Blossom-to-pill gap.</summary>
    public const double BlossomContactShadowBlurRadius = 10.0;
    public const double BlossomContactShadowDepth = 2.5;
    public const double BlossomContactShadowOpacity = 0.20;

    public static double PillShadowHorizontalReach => PillShadowRadius * PillShadowTailMultiplier;
    public static double PillShadowTopReach => Math.Max(0.0, PillShadowRadius * PillShadowTailMultiplier - PillShadowOffsetY);
    public static double PillShadowBottomReach => PillShadowOffsetY + PillShadowRadius * PillShadowTailMultiplier;

    public static bool IsShadowWithinPadding(double padX = PanelPadX, double padY = PanelPadY) =>
        PillShadowHorizontalReach <= padX &&
        PillShadowTopReach <= padY &&
        PillShadowBottomReach <= padY;
}

/// <summary>
/// Bounded elevation shadow math invariants for the Idle/Composing glass capsule (<c>Bar</c>), focus ring
/// (<c>FocusGlow</c>), and temporary error/answer platter (<c>Card</c>) inside <c>HudWindow</c>'s padded panel
/// (aligned 1:1 with macOS PR #89 <c>ElasticCapsuleGlassLayout</c>), preventing rectangular shadow clipping
/// on light backgrounds.
/// </summary>
public static class HudCapsuleShadowLayout
{
    public const double PanelPadX = 24.0;
    public const double PanelPadTop = 20.0;
    public const double PanelPadBottom = 24.0;

    // WPF DropShadowEffect.BlurRadius corresponds to full blur diameter (~2σ); 1.5× factor provides conservative 3σ reach.
    public const double ConservativeTailFactor = 1.5;

    public const double CapsuleShadowBlurRadius = 11.0;
    public const double CapsuleShadowDepth = 2.0;

    public const double FocusGlowBlurRadius = 12.0;
    public const double FocusGlowDepth = 2.0;

    public const double ErrorCardShadowBlurRadius = 8.0;
    public const double ErrorCardShadowDepth = 1.5;

    public static double CapsuleHorizontalReach => CapsuleShadowBlurRadius * ConservativeTailFactor;
    public static double CapsuleTopReach => Math.Max(0.0, CapsuleShadowBlurRadius * ConservativeTailFactor - CapsuleShadowDepth);
    public static double CapsuleBottomReach => CapsuleShadowBlurRadius * ConservativeTailFactor + CapsuleShadowDepth;

    public static double FocusHorizontalReach => FocusGlowBlurRadius * ConservativeTailFactor;
    public static double FocusTopReach => Math.Max(0.0, FocusGlowBlurRadius * ConservativeTailFactor - FocusGlowDepth);
    public static double FocusBottomReach => FocusGlowBlurRadius * ConservativeTailFactor + FocusGlowDepth;

    public static double ErrorCardHorizontalReach => ErrorCardShadowBlurRadius * ConservativeTailFactor;
    public static double ErrorCardBottomReach => ErrorCardShadowBlurRadius * ConservativeTailFactor + ErrorCardShadowDepth;

    public static bool AreAllHudShadowsWithinPadding(
        double padX = PanelPadX,
        double padTop = PanelPadTop,
        double padBottom = PanelPadBottom) =>
        CapsuleHorizontalReach < padX &&
        CapsuleTopReach < padTop &&
        CapsuleBottomReach < padBottom &&
        FocusHorizontalReach < padX &&
        FocusTopReach < padTop &&
        FocusBottomReach < padBottom &&
        ErrorCardHorizontalReach < padX &&
        ErrorCardBottomReach < padBottom;
}

public enum BlossomHudSurfaceMode
{
    IdleCapsule,
    Composing,
    ListeningBlossom,
    WorkingBlossom
}

public enum BlossomStatusPillMode
{
    Hidden,
    Listening,
    Muted,
    Working
}

public sealed record BlossomStatusPillPresentation(
    BlossomStatusPillMode Mode,
    string Label,
    bool ShowsUnmuteButton,
    bool ShowsStopButton,
    string? UnmuteHelpText,
    string StopHelpText)
{
    public bool IsVisible => Mode != BlossomStatusPillMode.Hidden && ShowsStopButton;

    public static BlossomStatusPillPresentation Resolve(
        BlossomHudSurfaceMode hudMode,
        bool isMuted,
        string? taskTitle,
        bool hasError,
        string hotkeyLabel = "Ctrl+Alt+Space")
    {
        // PR #65: Keep Stop (and Unmute when Muted) accessible even when hasError == true so users always have Stop.
        _ = hasError;

        return hudMode switch
        {
            BlossomHudSurfaceMode.ListeningBlossom when isMuted => new BlossomStatusPillPresentation(
                BlossomStatusPillMode.Muted,
                "Muted",
                ShowsUnmuteButton: true,
                ShowsStopButton: true,
                UnmuteHelpText: "取消静音",
                StopHelpText: $"停止语音 ({hotkeyLabel})"),

            BlossomHudSurfaceMode.ListeningBlossom => new BlossomStatusPillPresentation(
                BlossomStatusPillMode.Listening,
                "Listening",
                ShowsUnmuteButton: false,
                ShowsStopButton: true,
                UnmuteHelpText: null,
                StopHelpText: $"停止语音 ({hotkeyLabel})"),

            BlossomHudSurfaceMode.WorkingBlossom => new BlossomStatusPillPresentation(
                BlossomStatusPillMode.Working,
                string.IsNullOrEmpty(BlossomStatusPillModel.FormatTaskTitle(taskTitle))
                    ? "Working"
                    : BlossomStatusPillModel.FormatTaskTitle(taskTitle),
                ShowsUnmuteButton: false,
                ShowsStopButton: true,
                UnmuteHelpText: null,
                StopHelpText: "中断当前任务 (双击 Esc)"),

            _ => new BlossomStatusPillPresentation(
                BlossomStatusPillMode.Hidden,
                string.Empty,
                ShowsUnmuteButton: false,
                ShowsStopButton: false,
                UnmuteHelpText: null,
                StopHelpText: string.Empty)
        };
    }
}

/// <summary>
/// Isolated leaf observable holding the concise current command/task label for the Working Blossom status pill
/// (aligned with macOS PR #59 + PR #65: prose narration stays exclusively in the bottom Narration Capsule,
/// while the top Status Pill shows only concise status or executed command labels).
/// </summary>
public sealed class BlossomStatusPillModel
{
    public const int MaxTaskTitleCharacters = 28;

    private readonly object _gate = new();
    private string _taskTitle = string.Empty;
    private ulong _revision;

    public event Action<string>? TaskTitleChanged;

    public string TaskTitle { get { lock (_gate) return _taskTitle; } }
    public ulong Revision { get { lock (_gate) return _revision; } }

    public static string FormatTaskTitle(string? raw, int maxCharacters = MaxTaskTitleCharacters)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return string.Empty;

        string normalized = raw.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        string firstLine = normalized
            .Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(static s => s.Trim())
            .FirstOrDefault(static s => s.Length > 0) ?? string.Empty;

        string cleaned = string.Join(' ', firstLine.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        while (cleaned.StartsWith("- ", StringComparison.Ordinal) ||
               cleaned.StartsWith("• ", StringComparison.Ordinal) ||
               cleaned.StartsWith("* ", StringComparison.Ordinal))
        {
            cleaned = cleaned[2..].Trim();
        }
        if (cleaned.Length == 0)
            return string.Empty;

        int limit = Math.Max(6, maxCharacters);
        if (cleaned.Length <= limit)
            return cleaned;
        return cleaned[..(limit - 1)].TrimEnd() + "…";
    }

    public static string? CommandActionLabel(WireCommand command)
    {
        ArgumentNullException.ThrowIfNull(command);
        return command.Action switch
        {
            ClickAction => "Clicking",
            MoveAction => "Moving pointer",
            ScrollAction => "Scrolling",
            TextAction => "Typing",
            PressKeysAction => "Pressing key",
            HotkeyAction hk when hk.Chord.Equals("search", StringComparison.OrdinalIgnoreCase) ||
                                 hk.Chord.Equals("win+s", StringComparison.OrdinalIgnoreCase) => "Opening Search",
            HotkeyAction => "Pressing hotkey",
            HoldAction => "Holding input",
            ReleaseAction => "Releasing input",
            InspectAction or SeeScreenAction or ZoomAction or RecallScreenAction => "Inspecting screen",
            DrawShapeAction or LabelAction or PlatterAction or CanvasAction or HighlightAction or ShowCardAction or
            MoveShapesAction or ScaleShapesAction or CopyShapesAction or PasteShapesAction or UndoShapeAction or EraserAction => "Annotating",
            ClearOverlayAction or ClearCardsAction or ClearHighlightsAction => "Clearing annotations",
            _ => null
        };
    }

    public void BeginResponseTurn() => ClearTaskTitle();

    public bool SetCommandTaskTitle(WireCommand command)
    {
        string? label = CommandActionLabel(command);
        if (string.IsNullOrEmpty(label))
            return false;
        return SetTaskTitle(label);
    }

    public bool SetTaskTitle(string? raw)
    {
        string formatted = FormatTaskTitle(raw);
        if (formatted.Length == 0)
            return ClearTaskTitle();

        lock (_gate)
        {
            if (string.Equals(_taskTitle, formatted, StringComparison.Ordinal))
                return false;
            _taskTitle = formatted;
            unchecked { _revision++; }
        }
        TaskTitleChanged?.Invoke(formatted);
        return true;
    }

    public bool ClearTaskTitle()
    {
        lock (_gate)
        {
            if (_taskTitle.Length == 0)
                return false;
            _taskTitle = string.Empty;
            unchecked { _revision++; }
        }
        TaskTitleChanged?.Invoke(string.Empty);
        return true;
    }
}

// MARK: - Submitted Text Ink-Flow Dissolve Curve (PR #57 + PR #59)

public sealed record SubmittedInkSnapshot(
    Guid Id,
    string Text,
    DateTimeOffset SubmittedAtUtc,
    double? SourceWidthDip = null)
{
    public static SubmittedInkSnapshot Create(string text, double? sourceWidthDip = null) =>
        new(Guid.NewGuid(), text ?? string.Empty, DateTimeOffset.UtcNow, sourceWidthDip);
}

public readonly record struct SubmittedInkFrame(
    double Progress,
    double Opacity,
    double OffsetYDip,
    double BlurRadiusDip,
    double Scale,
    bool IsFinished);

public static class SubmittedInkCurve
{
    public const double DefaultDurationSeconds = 0.280;
    public const double ReduceMotionDurationSeconds = 0.120;
    public const double MaxUpwardDriftDip = 18.0;
    public const double MaxBlurRadiusDip = 8.0;
    public const double MinScale = 0.96;

    public static double EffectiveDuration(double durationSeconds = DefaultDurationSeconds, bool reduceMotion = false)
    {
        if (!double.IsFinite(durationSeconds) || durationSeconds <= 0.0)
            return 0.0;
        return reduceMotion ? Math.Min(durationSeconds, ReduceMotionDurationSeconds) : durationSeconds;
    }

    public static SubmittedInkFrame Evaluate(
        double elapsedSeconds,
        double durationSeconds = DefaultDurationSeconds,
        bool reduceMotion = false)
    {
        double activeDuration = EffectiveDuration(durationSeconds, reduceMotion);
        if (!double.IsFinite(elapsedSeconds) || activeDuration <= 0.0)
        {
            return new SubmittedInkFrame(
                Progress: 1.0,
                Opacity: 0.0,
                OffsetYDip: reduceMotion ? 0.0 : -MaxUpwardDriftDip,
                BlurRadiusDip: reduceMotion ? 0.0 : MaxBlurRadiusDip,
                Scale: reduceMotion ? 1.0 : MinScale,
                IsFinished: true);
        }

        if (elapsedSeconds <= 0.0)
            return new SubmittedInkFrame(0.0, 1.0, 0.0, 0.0, 1.0, IsFinished: false);

        if (elapsedSeconds >= activeDuration)
        {
            return new SubmittedInkFrame(
                Progress: 1.0,
                Opacity: 0.0,
                OffsetYDip: reduceMotion ? 0.0 : -MaxUpwardDriftDip,
                BlurRadiusDip: reduceMotion ? 0.0 : MaxBlurRadiusDip,
                Scale: reduceMotion ? 1.0 : MinScale,
                IsFinished: true);
        }

        double p = Math.Clamp(elapsedSeconds / activeDuration, 0.0, 1.0);
        if (reduceMotion)
            return new SubmittedInkFrame(p, 1.0 - p, 0.0, 0.0, 1.0, IsFinished: false);

        double inv = 1.0 - p;
        double lift = 1.0 - (inv * inv * inv);
        double offsetY = -MaxUpwardDriftDip * lift;
        double blur = MaxBlurRadiusDip * Math.Pow(p, 1.35);
        double opacity = Math.Pow(inv, 1.4);
        double scale = 1.0 - (1.0 - MinScale) * lift;
        return new SubmittedInkFrame(p, opacity, offsetY, blur, scale, IsFinished: false);
    }
}

// MARK: - Growing Multi-Line Composer Layout & IME Policy (PR #57)

public readonly record struct GrowingComposerLayout(
    double WidthDip,
    double HeightDip,
    int LineCount,
    int VisibleLineCount,
    double ContentHeightDip,
    double LineHeightDip,
    bool IsScrollable,
    bool IsMultiline);

public enum GrowingComposerKeyAction
{
    PassThroughToIme,
    Submit,
    InsertNewline,
    DismissPreservingDraft,
    Default
}

public static class GrowingComposerPolicy
{
    public const double DefaultMinWidthDip = 308.0;
    public const double DefaultMaxWidthDip = 384.0;
    public const double DefaultSingleLineHeightDip = 44.0;
    public const int DefaultMaxLines = 4;
    public const double DefaultChromeHorizontalInsetDip = 68.0;
    public const double DefaultCaretBreathingMarginDip = 6.0;

    /// <summary>
    /// Computes deterministic capsule width/height/scroll geometry from measured unwrapped line width and wrapped line count
    /// (allowing WPF <c>FormattedText</c> to supply exact DPI-calibrated glyph metrics while keeping rules 100% unit-testable in Core).
    /// </summary>
    public static GrowingComposerLayout ComputeLayoutFromMeasurements(
        bool isEmpty,
        double longestUnwrappedLineWidthDip,
        int measuredLineCount,
        double lineHeightDip,
        double minWidthDip = DefaultMinWidthDip,
        double maxWidthDip = DefaultMaxWidthDip,
        double singleLineHeightDip = DefaultSingleLineHeightDip,
        int maxLines = DefaultMaxLines,
        double chromeHorizontalInsetDip = DefaultChromeHorizontalInsetDip)
    {
        double clampedMinW = Math.Max(40.0, double.IsFinite(minWidthDip) ? minWidthDip : DefaultMinWidthDip);
        double clampedMaxW = Math.Max(clampedMinW, double.IsFinite(maxWidthDip) ? maxWidthDip : DefaultMaxWidthDip);
        double clampedSingleH = Math.Max(24.0, double.IsFinite(singleLineHeightDip) ? singleLineHeightDip : DefaultSingleLineHeightDip);
        int clampedMaxLines = Math.Max(1, maxLines);
        double clampedChrome = Math.Clamp(double.IsFinite(chromeHorizontalInsetDip) ? chromeHorizontalInsetDip : DefaultChromeHorizontalInsetDip, 0.0, Math.Max(0.0, clampedMinW - 24.0));
        double safeLineH = Math.Max(12.0, Math.Ceiling(double.IsFinite(lineHeightDip) ? lineHeightDip : 18.0));

        if (isEmpty)
        {
            return new GrowingComposerLayout(
                clampedMinW,
                clampedSingleH,
                LineCount: 1,
                VisibleLineCount: 1,
                ContentHeightDip: safeLineH,
                LineHeightDip: safeLineH,
                IsScrollable: false,
                IsMultiline: false);
        }

        double safeLineW = double.IsFinite(longestUnwrappedLineWidthDip) ? Math.Max(0.0, longestUnwrappedLineWidthDip) : 0.0;
        double neededW = Math.Ceiling(safeLineW + DefaultCaretBreathingMarginDip + clampedChrome);
        double resolvedW = Math.Clamp(neededW, clampedMinW, clampedMaxW);

        int lines = Math.Max(1, measuredLineCount);
        int visible = Math.Min(lines, clampedMaxLines);
        double resolvedH = visible <= 1
            ? clampedSingleH
            : Math.Ceiling(clampedSingleH + (visible - 1) * safeLineH);

        return new GrowingComposerLayout(
            resolvedW,
            resolvedH,
            LineCount: lines,
            VisibleLineCount: visible,
            ContentHeightDip: lines * safeLineH,
            LineHeightDip: safeLineH,
            IsScrollable: lines > clampedMaxLines,
            IsMultiline: lines > 1);
    }

    /// <summary>
    /// Pure CJK-IME-safe key dispatch decision for the growing composer input (aligned with macOS PR #57).
    /// </summary>
    public static GrowingComposerKeyAction ResolveKeyAction(
        bool isReturnKey,
        bool isEscapeKey,
        bool hasShiftOrAltOrCtrl,
        bool isImeComposing)
    {
        if (isImeComposing)
            return GrowingComposerKeyAction.PassThroughToIme;
        if (isReturnKey)
            return hasShiftOrAltOrCtrl ? GrowingComposerKeyAction.InsertNewline : GrowingComposerKeyAction.Submit;
        if (isEscapeKey)
            return GrowingComposerKeyAction.DismissPreservingDraft;
        return GrowingComposerKeyAction.Default;
    }
}
