namespace Skydive.Core;

/// <summary>
/// Focused unidirectional overlay, desktop `ink text1`, shape-group dismissal, and prose narration
/// backdrop-contrast projector extracted from <see cref="AgentSession"/>
/// (aligned with macOS PR #41 `DesktopOverlayProjector`, plus PR #40 `shapeGroup` dismissal seam for Wave 2).
/// </summary>
public sealed class DesktopOverlayProjector
{
    private readonly IOverlayPresenter _overlay;

    public DesktopOverlayProjector(IOverlayPresenter overlay)
    {
        _overlay = overlay ?? throw new ArgumentNullException(nameof(overlay));
        _overlay.StreamingInkTextDismissed += id => StreamingInkTextDismissed?.Invoke(id);
    }

    public event Action<string>? StreamingInkTextDismissed;

    public IOverlayPresenter Overlay => _overlay;

    public bool ProjectStreamingInkText1Safe(Guid streamingId, PartialInkText1Preview preview, CapturedFrame? activeFrame)
    {
        try { return _overlay.ProjectStreamingInkText1(streamingId, preview, activeFrame); }
        catch { return false; }
    }

    public async Task<ToolExecutionResult> FinalizeStreamingInkText1SafeAsync(
        Guid streamingId,
        WireCommand cmd,
        CapturedFrame? activeFrame,
        CancellationToken ct)
    {
        try
        {
            return await _overlay.FinalizeStreamingInkText1Async(streamingId, cmd, activeFrame, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return ToolExecutionResult.Failure("overlay.error", ex.Message);
        }
    }

    public bool CancelStreamingInkText1Safe(Guid streamingId)
    {
        try { return _overlay.CancelStreamingInkText1(streamingId); }
        catch { return false; }
    }

    public int CancelAllStreamingInkTextsSafe()
    {
        try { return _overlay.CancelAllStreamingInkTexts(); }
        catch { return 0; }
    }

    public bool HasActiveInkTool
    {
        get
        {
            try { return _overlay.HasActiveInkTool; }
            catch { return false; }
        }
    }

    public bool HasCommittedInkStrokes
    {
        get
        {
            try { return _overlay.HasCommittedInkStrokes; }
            catch { return false; }
        }
    }

    public bool HasDesktopAnnotations
    {
        get
        {
            try { return _overlay.HasDesktopAnnotations; }
            catch { return false; }
        }
    }

    public bool HasEphemeralDesktopInkTexts
    {
        get
        {
            try { return _overlay.HasEphemeralDesktopInkTexts; }
            catch { return false; }
        }
    }

    public DesktopAnnotationsClearResult ClearDesktopAnnotationsPreservingCanvasesSafe()
    {
        try { return _overlay.ClearDesktopAnnotationsPreservingCanvases(); }
        catch { return new DesktopAnnotationsClearResult(false, Array.Empty<string>()); }
    }

    public void CancelActiveInkToolsSafe()
    {
        try { _overlay.CancelActiveInkTools(); }
        catch { }
    }

    public CancelActiveInkOutcome CancelActiveInkToolsWithOutcomeSafe()
    {
        try { return _overlay.CancelActiveInkToolsWithOutcome(); }
        catch { return new CancelActiveInkOutcome(false, false); }
    }

    public async Task<ToolExecutionResult> ExecuteOverlaySafeAsync(
        WireCommand cmd,
        CapturedFrame? activeFrame,
        CancellationToken ct)
    {
        try
        {
            return await _overlay.ApplyOverlayAsync(cmd, activeFrame, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return ToolExecutionResult.Failure("overlay.error", ex.Message);
        }
    }

    public int ClearDesktopInkTextsSafe()
    {
        try { return _overlay.ClearDesktopInkTexts(); }
        catch { return 0; }
    }

    public bool TryDismissDesktopInkTextAtSafe(double imageX, double imageY, CapturedFrame? activeFrame, double tolerance = 8.0)
    {
        try { return _overlay.TryDismissDesktopInkTextAt(imageX, imageY, activeFrame, tolerance); }
        catch { return false; }
    }

    /// <summary>
    /// Removes a dismissed group of shape/pen IDs from the canonical overlay store and immediately re-projects
    /// overlay state (PR #40 Issue #34 unidirectional single source of truth).
    /// </summary>
    public bool HandleShapeGroupDismissed(IReadOnlySet<string> shapeIds)
    {
        if (shapeIds is null || shapeIds.Count == 0)
            return false;

        bool removed = _overlay.RemoveShapeGroup(shapeIds);
        if (removed)
            _overlay.SyncOverlayState();
        return removed;
    }

    /// <summary>
    /// Removes a dismissed floating label / ink text1 pill from the canonical overlay store and re-projects state (PR #40).
    /// </summary>
    public bool HandleLabelDismissed(string labelId)
    {
        if (string.IsNullOrWhiteSpace(labelId))
            return false;

        bool removed = _overlay.RemoveLabel(labelId.Trim());
        if (removed)
            _overlay.SyncOverlayState();
        return removed;
    }

    /// <summary>
    /// Atomically removes a dismissed desktop glass platter and its contained desktop labels / ink texts from the
    /// canonical overlay store and re-projects state (PR #40 / #42 / #129).
    /// </summary>
    public bool HandlePlatterDismissed(string platterId, nint? displayHandle = null)
    {
        if (string.IsNullOrWhiteSpace(platterId))
            return false;

        bool removed = _overlay.RemovePlatterAndContainedLabels(platterId.Trim(), displayHandle);
        if (removed)
            _overlay.SyncOverlayState();
        return removed;
    }

    public void ResetInkBackground()
    {
        try { _overlay.ResetInkBackground(); }
        catch { }
    }

    public string DescribeVisibleOverlays()
    {
        try { return _overlay.DescribeVisibleOverlays(); }
        catch { return string.Empty; }
    }

    /// <summary>
    /// Builds a <see cref="ProseNarrationEvent"/> guaranteeing the attached <c>BackdropFrame</c> preserves
    /// the uncomposed primary backdrop JPEG (Issue #27 / PR #32) for accurate dark/light capsule contrast.
    /// </summary>
    public static ProseNarrationEvent BuildProseNarrationEvent(
        string text,
        bool isStreaming,
        bool hasFormalVisualAnswer,
        bool isTurnContinuing,
        CapturedFrame? activeFrame,
        byte[]? uncomposedBackdropJpeg)
    {
        CapturedFrame? backdropFrame = activeFrame;
        if (backdropFrame is not null &&
            uncomposedBackdropJpeg is { Length: > 0 } &&
            backdropFrame.BackdropJpeg is not { Length: > 0 })
        {
            backdropFrame = backdropFrame with { BackdropJpeg = uncomposedBackdropJpeg };
        }

        return new ProseNarrationEvent(
            Text: text,
            IsStreaming: isStreaming,
            HasFormalVisualAnswer: hasFormalVisualAnswer,
            IsTurnContinuing: isTurnContinuing,
            BackdropFrame: backdropFrame);
    }
}
