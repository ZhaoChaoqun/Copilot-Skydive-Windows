namespace Skydive.Core;

/// <summary>
/// Contract-5 compliant lifecycle coordinator for Tier-1 KV Cache warmup and outcome-gated HEAD connection prewarm
/// (aligned 1:1 with macOS PR #49 <c>TerraVoiceDirectTransport</c> prewarm orchestration).
/// Depends strictly on <see cref="IAgentModelClient"/> with zero concrete <c>TerraResponsesClient</c> downcasts.
/// </summary>
public sealed class ModelPrewarmCoordinator : IDisposable
{
    private readonly IAgentModelClient _model;
    private readonly object _gate = new();
    private CancellationTokenSource? _backgroundCts;
    private Guid _backgroundTaskId;
    private readonly Dictionary<Guid, CancellationTokenSource> _explicitPrewarms = [];
    private bool _isConnected;
    private bool _disposed;

    public ModelPrewarmCoordinator(IAgentModelClient model)
    {
        _model = model ?? throw new ArgumentNullException(nameof(model));
    }

    public bool IsConnected
    {
        get
        {
            lock (_gate)
                return _isConnected;
        }
    }

    public void MarkConnected(bool triggerBackgroundPrewarm = true, double connectionMaxIdleSeconds = 45.0)
    {
        lock (_gate)
        {
            if (_disposed)
                return;
            _isConnected = true;
        }

        if (triggerBackgroundPrewarm)
        {
            ScheduleBackgroundPrewarm(
                includeConnectionPrewarm: true,
                connectionMaxIdleSeconds: connectionMaxIdleSeconds,
                forceRestart: false);
        }
    }

    /// <summary>
    /// Prewarms Tier-1 KV Cache and falls through to <c>HEAD</c> connection prewarm ONLY when
    /// <see cref="TerraKvWarmupOutcomeExtensions.ShouldAllowConnectionPrewarmFallback"/> returns <c>true</c>.
    /// </summary>
    public async Task<bool> PrewarmResponsesConnectionAsync(double connectionMaxIdleSeconds = 45.0, CancellationToken ct = default)
    {
        if (ct.IsCancellationRequested)
            return false;

        Guid taskId = Guid.NewGuid();
        CancellationTokenSource linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        lock (_gate)
        {
            if (_disposed)
            {
                linkedCts.Dispose();
                return false;
            }
            _explicitPrewarms[taskId] = linkedCts;
        }

        try
        {
            var token = linkedCts.Token;
            if (token.IsCancellationRequested || _model.IsVisualKvWarmupInFlight)
                return false;

            TerraKvWarmupOutcome outcome = await _model.PrewarmKvCacheAsync(ct: token).ConfigureAwait(false);
            if (token.IsCancellationRequested || _model.IsVisualKvWarmupInFlight || !outcome.ShouldAllowConnectionPrewarmFallback())
                return outcome == TerraKvWarmupOutcome.Warmed;

            return await _model.PreWarmConnectionAsync(connectionMaxIdleSeconds, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        finally
        {
            lock (_gate)
                _explicitPrewarms.Remove(taskId);
            linkedCts.Dispose();
        }
    }

    /// <summary>
    /// Schedules a non-blocking background KV Cache (+ optional outcome-gated HEAD) prewarm task.
    /// </summary>
    public void ScheduleBackgroundPrewarm(
        bool includeConnectionPrewarm,
        double connectionMaxIdleSeconds = 45.0,
        bool forceRestart = false)
    {
        CancellationTokenSource? priorCts = null;
        CancellationTokenSource nextCts;
        CancellationToken token;
        Guid taskId;

        lock (_gate)
        {
            if (_disposed)
                return;
            if (!forceRestart && _backgroundCts is not null)
                return;

            priorCts = _backgroundCts;
            nextCts = new CancellationTokenSource();
            token = nextCts.Token;
            taskId = Guid.NewGuid();
            _backgroundCts = nextCts;
            _backgroundTaskId = taskId;
        }

        TryCancelAndDispose(priorCts);

        _ = Task.Run(async () =>
        {
            try
            {
                if (token.IsCancellationRequested || _model.IsVisualKvWarmupInFlight)
                    return;

                TerraKvWarmupOutcome outcome = await _model.PrewarmKvCacheAsync(ct: token).ConfigureAwait(false);
                if (token.IsCancellationRequested || _model.IsVisualKvWarmupInFlight || !outcome.ShouldAllowConnectionPrewarmFallback())
                    return;

                if (includeConnectionPrewarm)
                    await _model.PreWarmConnectionAsync(connectionMaxIdleSeconds, token).ConfigureAwait(false);
            }
            catch
            {
                // Best-effort background warmup only.
            }
            finally
            {
                CancellationTokenSource? toDispose = null;
                lock (_gate)
                {
                    if (_backgroundTaskId == taskId)
                    {
                        toDispose = _backgroundCts;
                        _backgroundCts = null;
                    }
                }
                if (toDispose is not null)
                {
                    try { toDispose.Dispose(); } catch { }
                }
            }
        }, CancellationToken.None);
    }

    /// <summary>
    /// Synchronizes picture geometry via <see cref="IAgentModelClient.SyncPictureGeometryCheckingChange"/> and
    /// automatically schedules a fresh KV-only rewarm if instructions changed pre-Turn-1 while connected (PR #49).
    /// </summary>
    public int? SyncPictureGeometryAndRewarmIfNeeded(
        int pictureWidth,
        int pictureHeight,
        double displayPointsPerPixel,
        CursorSpeedPreset cursorSpeedPreset)
    {
        bool changed = _model.SyncPictureGeometryCheckingChange(
            pictureWidth,
            pictureHeight,
            displayPointsPerPixel,
            cursorSpeedPreset,
            out int? promptChars);

        if (changed && IsConnected && _model.ShouldAutoRewarmAfterInstructionChange())
            ScheduleBackgroundPrewarm(includeConnectionPrewarm: false, forceRestart: true);

        return promptChars;
    }

    public void OnSpeechStarted(double connectionMaxIdleSeconds = 45.0) =>
        ScheduleBackgroundPrewarm(
            includeConnectionPrewarm: true,
            connectionMaxIdleSeconds: connectionMaxIdleSeconds,
            forceRestart: false);

    public void OnVoiceConnect(double connectionMaxIdleSeconds = 45.0) =>
        ScheduleBackgroundPrewarm(
            includeConnectionPrewarm: true,
            connectionMaxIdleSeconds: connectionMaxIdleSeconds,
            forceRestart: false);

    public void CancelTextAndConnectionPrewarms()
    {
        CancellationTokenSource? bg;
        CancellationTokenSource[] explicits;
        lock (_gate)
        {
            bg = _backgroundCts;
            _backgroundCts = null;
            _backgroundTaskId = Guid.Empty;
            explicits = [.. _explicitPrewarms.Values];
            _explicitPrewarms.Clear();
        }

        TryCancelAndDispose(bg);
        foreach (var cts in explicits)
            TryCancel(cts);

        _model.CancelTextAndConnectionPrewarms();
    }

    public void CancelAllPrewarmTasks()
    {
        CancellationTokenSource? bg;
        CancellationTokenSource[] explicits;
        lock (_gate)
        {
            bg = _backgroundCts;
            _backgroundCts = null;
            _backgroundTaskId = Guid.Empty;
            explicits = [.. _explicitPrewarms.Values];
            _explicitPrewarms.Clear();
        }

        TryCancelAndDispose(bg);
        foreach (var cts in explicits)
            TryCancel(cts);

        _model.CancelPrewarmTasks();
    }

    public void Disconnect()
    {
        lock (_gate)
            _isConnected = false;
        CancelAllPrewarmTasks();
        _model.Disconnect();
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
                return;
            _disposed = true;
            _isConnected = false;
        }
        CancelAllPrewarmTasks();
    }

    private static void TryCancel(CancellationTokenSource? cts)
    {
        if (cts is null) return;
        try { cts.Cancel(); } catch { }
    }

    private static void TryCancelAndDispose(CancellationTokenSource? cts)
    {
        if (cts is null) return;
        try { cts.Cancel(); } catch { }
        try { cts.Dispose(); } catch { }
    }
}
