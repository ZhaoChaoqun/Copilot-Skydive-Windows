namespace Skydive.Core;

public enum NarrationExitKind
{
    NaturalTimeout,
    ActiveInterrupt
}

public enum NarrationInterruptReason
{
    NewVoiceTurn,
    NewTask,
    EscapeInterrupt,
    ClearCommand,
    ManualClose
}

public enum NarrationPhase
{
    Hidden,
    Visible,
    Exiting
}

public readonly record struct NarrationExitSnapshot(
    NarrationExitKind ExitKind,
    double Progress,
    double Opacity,
    double BlurRadius,
    double Scale,
    double WipeProgress,
    bool IsComplete);

/// <summary>
/// Pure deterministic auto-dismiss dwell &amp; dual-mode exit timing policy for the bottom narration capsule
/// (aligned 1:1 with macOS 93bea0a PR #13).
/// </summary>
public sealed record NarrationAutoDismissPolicy(
    double VisualAnswerPostStreamSeconds = 1.40,
    double VisualAnswerGraceSeconds = 0.80,
    double ActionOnlyMinSeconds = 2.50,
    double ActionOnlyPerCharSeconds = 0.04,
    double ActionOnlyMaxSeconds = 4.50,
    double MidTaskHardCapSeconds = 4.50,
    double HoverResumeGraceSeconds = 0.80,
    int NaturalTimeoutExitMs = 220,
    double NaturalTimeoutMaxBlur = 4.0,
    double NaturalTimeoutEndScale = 0.96,
    int ActiveInterruptExitMs = 67)
{
    public static NarrationAutoDismissPolicy Default { get; } = new();

    /// <summary>Total dwell when a formal visual answer is present (~2.20s = 1.40s post-stream cycle + 0.80s grace).</summary>
    public double VisualAnswerDwellSeconds => VisualAnswerPostStreamSeconds + VisualAnswerGraceSeconds;

    /// <summary>Action-only dwell scaled by character count: clamp(2.50 + chars * 0.04, 2.50, 4.50) seconds.</summary>
    public double ActionOnlyDwellSeconds(int charCount)
    {
        int safeChars = Math.Max(0, charCount);
        double raw = ActionOnlyMinSeconds + safeChars * ActionOnlyPerCharSeconds;
        return Math.Clamp(raw, ActionOnlyMinSeconds, ActionOnlyMaxSeconds);
    }

    /// <summary>Computes the effective dwell duration for a narration entry.</summary>
    public double ResolveDwellSeconds(int charCount, bool hasVisualAnswer, bool isMidTask)
    {
        double dwell = hasVisualAnswer ? VisualAnswerDwellSeconds : ActionOnlyDwellSeconds(charCount);
        if (isMidTask)
            dwell = Math.Min(dwell, MidTaskHardCapSeconds);
        return Math.Max(0.1, dwell);
    }

    /// <summary>Evaluates pure visual parameters for either the 220ms soft blur/fade/shrink exit or 67ms L-to-R wipe exit.</summary>
    public NarrationExitSnapshot EvaluateExitSnapshot(NarrationExitKind exitKind, double elapsedMs)
    {
        double durationMs = exitKind == NarrationExitKind.NaturalTimeout
            ? Math.Max(1.0, NaturalTimeoutExitMs)
            : Math.Max(1.0, ActiveInterruptExitMs);

        double progress = Math.Clamp((double.IsFinite(elapsedMs) ? elapsedMs : 0.0) / durationMs, 0.0, 1.0);
        bool isComplete = progress >= 1.0;

        if (exitKind == NarrationExitKind.NaturalTimeout)
        {
            double opacity = 1.0 - progress;
            double blur = NaturalTimeoutMaxBlur * progress;
            double scale = 1.0 - (1.0 - NaturalTimeoutEndScale) * progress;
            return new NarrationExitSnapshot(exitKind, progress, opacity, blur, scale, WipeProgress: 0.0, IsComplete: isComplete);
        }

        // ActiveInterrupt: crisp 67ms left-to-right clip-mask wipe sweep (full opacity, zero blur, 1.0x scale).
        return new NarrationExitSnapshot(exitKind, progress, Opacity: isComplete ? 0.0 : 1.0, BlurRadius: 0.0, Scale: 1.0, WipeProgress: progress, IsComplete: isComplete);
    }
}

/// <summary>
/// Deterministic state machine for the single-slot bottom narration capsule:
/// handles in-place replacement (resetting timers without stacking), hover pause + 0.80s resume grace,
/// natural timeout dismissal (220ms blur/fade/shrink), and active interrupt dismissal (67ms wipe).
/// </summary>
public sealed class NarrationCapsuleStateMachine
{
    private readonly NarrationAutoDismissPolicy _policy;
    private double _remainingDwellSeconds;
    private double _exitElapsedMs;
    private long _generation;

    public NarrationCapsuleStateMachine(NarrationAutoDismissPolicy? policy = null)
    {
        _policy = policy ?? NarrationAutoDismissPolicy.Default;
    }

    public NarrationAutoDismissPolicy Policy => _policy;
    public NarrationPhase Phase { get; private set; } = NarrationPhase.Hidden;
    public string Text { get; private set; } = string.Empty;
    public bool IsHovered { get; private set; }
    public bool HasVisualAnswer { get; private set; }
    public bool IsMidTask { get; private set; }
    public double RemainingDwellSeconds => _remainingDwellSeconds;
    public NarrationExitKind? ActiveExitKind { get; private set; }
    public NarrationInterruptReason? LastInterruptReason { get; private set; }
    public long Generation => _generation;

    /// <summary>
    /// Displays or replaces narration text in place, resetting the dwell timer cleanly without stacking capsules.
    /// </summary>
    public double ShowOrReplace(string text, bool hasVisualAnswer = false, bool isMidTask = false)
    {
        string normalized = NormalizeSingleLine(text);
        if (string.IsNullOrEmpty(normalized))
            return 0.0;

        _generation++;
        Text = normalized;
        HasVisualAnswer = hasVisualAnswer;
        IsMidTask = isMidTask;
        Phase = NarrationPhase.Visible;
        ActiveExitKind = null;
        LastInterruptReason = null;
        _exitElapsedMs = 0.0;
        _remainingDwellSeconds = _policy.ResolveDwellSeconds(normalized.Length, hasVisualAnswer, isMidTask);
        return _remainingDwellSeconds;
    }

    public void SetHovered(bool hovered)
    {
        if (IsHovered == hovered)
            return;
        IsHovered = hovered;
        if (!hovered && Phase == NarrationPhase.Visible)
        {
            // Pointer exit resumes auto-dismiss with at least HoverResumeGraceSeconds (0.80s) grace.
            _remainingDwellSeconds = Math.Max(_remainingDwellSeconds, _policy.HoverResumeGraceSeconds);
        }
    }

    /// <summary>Triggers immediate active-interrupt 67ms left-to-right wipe dismissal if visible.</summary>
    public bool Interrupt(NarrationInterruptReason reason)
    {
        if (Phase == NarrationPhase.Hidden)
            return false;

        if (Phase == NarrationPhase.Exiting && ActiveExitKind == NarrationExitKind.ActiveInterrupt)
            return true;

        _generation++;
        Phase = NarrationPhase.Exiting;
        ActiveExitKind = NarrationExitKind.ActiveInterrupt;
        LastInterruptReason = reason;
        IsHovered = false;
        _remainingDwellSeconds = 0.0;
        _exitElapsedMs = 0.0;
        return true;
    }

    /// <summary>Advances the state machine deterministically by <paramref name="deltaSeconds"/>.</summary>
    public NarrationExitSnapshot? Advance(double deltaSeconds)
    {
        if (!double.IsFinite(deltaSeconds) || deltaSeconds <= 0)
            return Phase == NarrationPhase.Exiting && ActiveExitKind is { } kindNow
                ? _policy.EvaluateExitSnapshot(kindNow, _exitElapsedMs)
                : null;

        if (Phase == NarrationPhase.Visible)
        {
            if (IsHovered)
                return null;

            _remainingDwellSeconds -= deltaSeconds;
            if (_remainingDwellSeconds <= 0)
            {
                double overflowMs = Math.Max(0.0, -_remainingDwellSeconds * 1000.0);
                _remainingDwellSeconds = 0.0;
                Phase = NarrationPhase.Exiting;
                ActiveExitKind = NarrationExitKind.NaturalTimeout;
                _exitElapsedMs = overflowMs;
                var snap = _policy.EvaluateExitSnapshot(NarrationExitKind.NaturalTimeout, _exitElapsedMs);
                if (snap.IsComplete)
                    CompleteHide();
                return snap;
            }
            return null;
        }

        if (Phase == NarrationPhase.Exiting && ActiveExitKind is { } exitKind)
        {
            _exitElapsedMs += deltaSeconds * 1000.0;
            var snap = _policy.EvaluateExitSnapshot(exitKind, _exitElapsedMs);
            if (snap.IsComplete)
                CompleteHide();
            return snap;
        }

        return null;
    }

    private void CompleteHide()
    {
        Phase = NarrationPhase.Hidden;
        Text = string.Empty;
        ActiveExitKind = null;
        IsHovered = false;
        _remainingDwellSeconds = 0.0;
        _exitElapsedMs = 0.0;
    }

    private static string NormalizeSingleLine(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return string.Empty;
        string collapsed = text.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return collapsed.Length <= 220 ? collapsed : collapsed[..219] + "…";
    }
}
