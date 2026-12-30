using System.Diagnostics;
using System.Text;

namespace Skydive.Core;

/// <summary>
/// Routing destination for late command receipts arriving after a turn epoch has ended or shifted
/// (aligned 1:1 with macOS PR #190 <c>LateReceiptTarget</c>).
/// </summary>
public enum LateReceiptTarget
{
    ActiveEffectLedger,
    RetainedPostStopLedger
}

/// <summary>
/// Bounded FIFO multi-epoch router (max 16 epochs) preserving late OS command receipts and skipped
/// permit-barrier commands across <c>redirect -&gt; stop</c> and <c>stop -&gt; immediate run</c> transitions
/// without mutating a newer turn's <see cref="EffectLedger.ConfirmedCount"/> or colliding on <c>#1</c> IDs.
/// </summary>
public sealed class LateReceiptEpochRouter
{
    public const int MaxTrackedEpochs = 16;

    private sealed class EpochEntry(long epoch, LateReceiptTarget target, EffectLedger ledger)
    {
        public long Epoch { get; } = epoch;
        public LateReceiptTarget Target { get; set; } = target;
        public EffectLedger Ledger { get; } = ledger;
    }

    private readonly object _gate = new();
    private readonly Dictionary<long, EpochEntry> _entriesByEpoch = new();
    private readonly List<long> _epochOrder = [];

    public int TrackedCount
    {
        get { lock (_gate) return _entriesByEpoch.Count; }
    }

    public bool IsEpochTracked(long epoch)
    {
        lock (_gate)
            return _entriesByEpoch.ContainsKey(epoch);
    }

    public LateReceiptTarget? GetTarget(long epoch)
    {
        lock (_gate)
            return _entriesByEpoch.TryGetValue(epoch, out EpochEntry? entry) ? entry.Target : null;
    }

    /// <summary>
    /// Registers or refreshes <paramref name="epoch"/> with <paramref name="target"/> and its owning
    /// source <see cref="EffectLedger"/>, deduplicating and evicting FIFO beyond <see cref="MaxTrackedEpochs"/>.
    /// </summary>
    public void RegisterEpoch(long epoch, LateReceiptTarget target, EffectLedger? sourceLedger = null)
    {
        lock (_gate)
        {
            if (_entriesByEpoch.TryGetValue(epoch, out EpochEntry? existing))
            {
                existing.Target = target;
                _epochOrder.Remove(epoch);
                _epochOrder.Add(epoch);
                return;
            }

            EffectLedger ledger = sourceLedger ?? new EffectLedger();
            _entriesByEpoch[epoch] = new EpochEntry(epoch, target, ledger);
            _epochOrder.Add(epoch);
            while (_epochOrder.Count > MaxTrackedEpochs)
            {
                long evicted = _epochOrder[0];
                _epochOrder.RemoveAt(0);
                _entriesByEpoch.Remove(evicted);
            }
        }
    }

    /// <summary>
    /// Migrates all tracked epochs currently pointing to <paramref name="fromTarget"/> to <paramref name="toTarget"/>
    /// (e.g. <c>Active -&gt; Retained</c> on voice stop; <c>Retained -&gt; Active</c> on next admitted run).
    /// </summary>
    public int MigrateTargets(LateReceiptTarget fromTarget, LateReceiptTarget toTarget)
    {
        if (fromTarget == toTarget)
            return 0;

        lock (_gate)
        {
            int migrated = 0;
            for (int i = 0; i < _epochOrder.Count; i++)
            {
                if (_entriesByEpoch.TryGetValue(_epochOrder[i], out EpochEntry? entry) &&
                    entry.Target == fromTarget)
                {
                    entry.Target = toTarget;
                    migrated++;
                }
            }
            return migrated;
        }
    }

    /// <summary>
    /// Routes a late receipt for <paramref name="epoch"/> into its exact owning source <see cref="EffectLedger"/>,
    /// preserving monotonic interrupted counts and avoiding cross-epoch <c>#1</c> command-ID collisions.
    /// Returns <see langword="false"/> if <paramref name="epoch"/> is untracked or evicted.
    /// </summary>
    public bool RecordLateReceipt(
        long epoch,
        string commandId,
        string kind,
        CommandExecutionStatus status,
        int postedEvents = 0,
        int deliveredUtf16Units = 0,
        string? detail = null,
        bool isExternalAction = true,
        bool isVisualAction = false)
    {
        // Serialize lookup + source-ledger mutation with ClearDeliveredEpochs under _gate
        // (strict lock order: LateReceiptEpochRouter._gate -> EffectLedger._gate; EffectLedger never calls back).
        lock (_gate)
        {
            if (!_entriesByEpoch.TryGetValue(epoch, out EpochEntry? entry))
                return false;
            EffectLedger sourceLedger = entry.Ledger;

            string cleanCmdId = string.IsNullOrWhiteSpace(commandId) ? string.Empty : commandId.Trim();
            if (status == CommandExecutionStatus.Interrupted)
            {
                sourceLedger.CompleteExecutingExternalAsUnknown(
                    kind,
                    postedEvents: postedEvents,
                    deliveredUtf16Units: deliveredUtf16Units,
                    detail: detail,
                    expectedCommandId: cleanCmdId.Length > 0 ? cleanCmdId : null);
            }
            else if (status == CommandExecutionStatus.Failed)
            {
                _ = sourceLedger.CompleteExecutingExternalAsFailed(
                    kind,
                    detail: detail,
                    expectedCommandId: cleanCmdId.Length > 0 ? cleanCmdId : null,
                    postedEvents: postedEvents,
                    deliveredUtf16Units: deliveredUtf16Units);
            }
            else if (status == CommandExecutionStatus.Succeeded)
            {
                _ = sourceLedger.CompleteExecutingExternalAsExecuted(
                    kind,
                    postedEvents: postedEvents,
                    deliveredUtf16Units: deliveredUtf16Units,
                    detail: detail,
                    expectedCommandId: cleanCmdId.Length > 0 ? cleanCmdId : null);
            }
            else
            {
                sourceLedger.RecordReceipt(
                    kind,
                    status,
                    postedEvents: postedEvents,
                    deliveredUtf16Units: deliveredUtf16Units,
                    detail: detail,
                    isExternalAction: isExternalAction,
                    isVisualAction: isVisualAction,
                    commandId: cleanCmdId.Length > 0 ? cleanCmdId : null);
            }
            return true;
        }
    }

    public bool HasAnyReceipts(LateReceiptTarget? targetFilter = null)
    {
        lock (_gate)
        {
            for (int i = 0; i < _epochOrder.Count; i++)
            {
                if (_entriesByEpoch.TryGetValue(_epochOrder[i], out EpochEntry? entry) &&
                    (!targetFilter.HasValue || entry.Target == targetFilter.Value) &&
                    entry.Ledger.Receipts.Count > 0)
                {
                    return true;
                }
            }
            return false;
        }
    }

    /// <summary>
    /// Renders a read-only chronological Tier-2 <c>[EffectLedger]</c> block merging tracked source ledgers
    /// matching <paramref name="targetFilter"/> together with <paramref name="currentTurnLedger"/>,
    /// returning the exact delivered <c>(Epoch, LedgerRevision)</c> snapshot so callers clear ONLY
    /// actually-delivered epochs whose content revision has NOT mutated since capture (preserving
    /// in-place Interrupted count updates such as 1 event -&gt; 2 events!).
    /// </summary>
    public (string? Block, IReadOnlyList<(long Epoch, long LedgerRevision)> DeliveredEpochs) RenderTier2BlockWithSnapshot(
        EffectLedger? currentTurnLedger,
        LateReceiptTarget targetFilter = LateReceiptTarget.ActiveEffectLedger)
    {
        List<(long Epoch, EffectLedger Ledger)> sources;
        lock (_gate)
        {
            sources = new List<(long, EffectLedger)>(_epochOrder.Count);
            for (int i = 0; i < _epochOrder.Count; i++)
            {
                long ep = _epochOrder[i];
                if (_entriesByEpoch.TryGetValue(ep, out EpochEntry? entry) &&
                    entry.Target == targetFilter &&
                    !ReferenceEquals(entry.Ledger, currentTurnLedger))
                {
                    sources.Add((ep, entry.Ledger));
                }
            }
        }

        var lines = new List<string>();
        var delivered = new List<(long Epoch, long LedgerRevision)>(sources.Count);
        bool anyDispatchedInterrupted = false;

        for (int s = 0; s < sources.Count; s++)
        {
            (long ep, EffectLedger src) = sources[s];
            long rev = src.Revision;
            IReadOnlyList<CommandReceipt> receipts = src.Receipts;
            if (receipts.Count > 0)
                delivered.Add((ep, rev));
            for (int i = 0; i < receipts.Count; i++)
            {
                CommandReceipt r = receipts[i];
                lines.Add(FormatMergedReceiptLine(r, epochPrefix: ep));
                if (r.Status == CommandExecutionStatus.Interrupted && r.HasDispatchedOutput)
                    anyDispatchedInterrupted = true;
            }
        }

        if (currentTurnLedger is not null)
        {
            IReadOnlyList<CommandReceipt> curReceipts = currentTurnLedger.Receipts;
            for (int i = 0; i < curReceipts.Count; i++)
            {
                CommandReceipt r = curReceipts[i];
                lines.Add(FormatMergedReceiptLine(r, epochPrefix: null));
                if (r.Status == CommandExecutionStatus.Interrupted && r.HasDispatchedOutput)
                    anyDispatchedInterrupted = true;
            }
        }

        if (lines.Count == 0)
            return (null, []);

        lines.Add(anyDispatchedInterrupted ? EffectLedger.InterruptedHonestNote : EffectLedger.ContinuationLedgerNote);
        return ("[EffectLedger]\n" + string.Join("\n", lines), delivered);
    }

    /// <summary>Convenience wrapper returning only the rendered Tier-2 block.</summary>
    public string? RenderTier2Block(
        EffectLedger? currentTurnLedger,
        LateReceiptTarget targetFilter = LateReceiptTarget.ActiveEffectLedger) =>
        RenderTier2BlockWithSnapshot(currentTurnLedger, targetFilter).Block;

    /// <summary>
    /// Removes ONLY the exact historical epochs whose receipts were actually committed AND whose
    /// <see cref="EffectLedger.Revision"/> has NOT changed since the snapshot was captured (including
    /// in-place count merges like 1 event -&gt; 2 events on an existing Interrupted receipt).
    /// </summary>
    public void ClearDeliveredEpochs(
        IReadOnlyList<(long Epoch, long LedgerRevision)> deliveredEpochs,
        LateReceiptTarget expectedTarget = LateReceiptTarget.ActiveEffectLedger)
    {
        if (deliveredEpochs is null || deliveredEpochs.Count == 0)
            return;

        lock (_gate)
        {
            for (int i = 0; i < deliveredEpochs.Count; i++)
            {
                (long ep, long capturedRev) = deliveredEpochs[i];
                if (_entriesByEpoch.TryGetValue(ep, out EpochEntry? entry) &&
                    entry.Target == expectedTarget &&
                    entry.Ledger.Revision == capturedRev)
                {
                    _entriesByEpoch.Remove(ep);
                    _epochOrder.Remove(ep);
                }
            }
        }
    }

    public void ClearTarget(LateReceiptTarget target)
    {
        lock (_gate)
        {
            for (int i = _epochOrder.Count - 1; i >= 0; i--)
            {
                long ep = _epochOrder[i];
                if (_entriesByEpoch.TryGetValue(ep, out EpochEntry? entry) && entry.Target == target)
                {
                    _entriesByEpoch.Remove(ep);
                    _epochOrder.RemoveAt(i);
                }
            }
        }
    }

    public void Clear()
    {
        lock (_gate)
        {
            _entriesByEpoch.Clear();
            _epochOrder.Clear();
        }
    }

    private static string FormatMergedReceiptLine(CommandReceipt r, long? epochPrefix)
    {
        var meta = new List<string>(3);
        if (r.PostedEvents > 0)
            meta.Add($"{r.PostedEvents} {(r.PostedEvents == 1 ? "event" : "events")}");
        if (r.DeliveredUtf16Units > 0)
            meta.Add($"delivered {r.DeliveredUtf16Units} utf16 {(r.DeliveredUtf16Units == 1 ? "unit" : "units")}");
        if (!string.IsNullOrEmpty(r.Detail))
            meta.Add(r.Detail);
        string suffix = meta.Count == 0 ? string.Empty : $" ({string.Join(", ", meta)})";
        string statusText = r.Status switch
        {
            CommandExecutionStatus.Succeeded => "succeeded",
            CommandExecutionStatus.Failed => "failed",
            CommandExecutionStatus.Skipped => "skipped",
            _ => "interrupted"
        };
        string idTag = epochPrefix.HasValue ? $"e{epochPrefix.Value}:{r.CommandId}" : r.CommandId;
        return $"{idTag} {r.Kind}: {statusText}{suffix}";
    }
}

/// <summary>
/// Centralized bystander-privacy telemetry whitelist shared across <c>voice.router_decision</c>,
/// <c>voice.barge_in_ignored</c>, and <c>action_review.voice_ignored_far_field</c>
/// (aligned 1:1 with macOS PR #190 Round-1 &amp; Round-2 privacy gates).
/// Invariant: raw <c>text_preview</c> is NEVER persisted when <c>!keepText</c>, when
/// <see cref="LiveSpeakerHint.Other"/>, or when <see cref="SemanticVoiceRouteDecision.Ambient"/>.
/// </summary>
public static class VoiceTelemetryPrivacy
{
    public static Dictionary<string, object?> BuildRouterDecisionFields(
        VoiceRouterInput input,
        VoiceRouterVerdict verdict,
        bool keepText,
        string? utteranceId = null,
        long? turnEpoch = null)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(verdict);

        string text = input.Text ?? string.Empty;
        var fields = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["state"] = input.State.ToWireValue(),
            ["decision"] = verdict.Decision.ToSemanticTokenLabel(),
            ["speech_confirmed"] = input.SpeechConfirmed,
            ["live_speaker"] = input.LiveSpeaker.ToWireValue(),
            ["latency_ms"] = Math.Round(Math.Max(0.0, verdict.LatencyMs), 1),
            ["short_circuited_reason"] = verdict.ShortCircuitedReason,
            ["is_fallback"] = verdict.IsFallback,
            ["text_chars"] = text.Length
        };
        if (!string.IsNullOrEmpty(utteranceId))
            fields["utterance_id"] = utteranceId;
        if (turnEpoch.HasValue)
            fields["turn_epoch"] = turnEpoch.Value;

        if (keepText &&
            verdict.Decision != SemanticVoiceRouteDecision.Ambient &&
            input.LiveSpeaker != LiveSpeakerHint.Other)
        {
            fields["text_preview"] = TruncatePreview(text, 120);
        }
        return fields;
    }

    public static Dictionary<string, object?> BuildBargeInIgnoredFields(
        string? text,
        string reason,
        SpeechUtteranceMetrics? metrics,
        LiveSpeakerHint liveSpeaker,
        bool keepText)
    {
        string raw = text ?? string.Empty;
        var fields = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["reason"] = string.IsNullOrWhiteSpace(reason) ? "ignored" : reason,
            ["live_speaker"] = liveSpeaker.ToWireValue(),
            ["text_chars"] = raw.Length,
            ["text_len"] = raw.Length
        };
        if (metrics is { } m)
        {
            fields["peak_rms"] = Math.Round(m.PeakRms, 4);
            fields["mean_rms"] = Math.Round(m.MeanRms, 4);
            fields["duration_ms"] = Math.Round(m.SpeechDurationMs, 1);
        }
        if (keepText && liveSpeaker != LiveSpeakerHint.Other)
            fields["text_preview"] = TruncatePreview(raw, 60);
        return fields;
    }

    public static Dictionary<string, object?> BuildActionReviewFarFieldIgnoredFields(
        string? text,
        double? peakRms,
        bool keepText)
    {
        string raw = text ?? string.Empty;
        var fields = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["text_chars"] = raw.Length
        };
        if (peakRms is { } rms && double.IsFinite(rms))
            fields["peak_rms"] = Math.Round(rms, 4);
        if (keepText)
            fields["text_preview"] = TruncatePreview(raw, 60);
        return fields;
    }

    private static string TruncatePreview(string text, int maxLen)
    {
        string sanitized = RouterRecentAmbientBuffer.Sanitize(text);
        if (sanitized.Length <= maxLen)
            return sanitized;
        int end = maxLen;
        if (end > 0 && char.IsHighSurrogate(sanitized[end - 1]))
            end--;
        return end > 0 ? sanitized[..end] : string.Empty;
    }
}

/// <summary>
/// Immutable host state snapshot queried under lock by <see cref="SingleTrackVoiceCoordinator"/>
/// before and after every asynchronous router evaluation.
/// </summary>
public sealed record SingleTrackHostState(
    VoiceRouterState State,
    long TurnEpoch,
    Guid? ActiveReviewId,
    string? ReviewOnsetUtteranceId,
    bool IsMutedOrUnavailable,
    bool SpeakerAdmissionActive,
    string FrontmostApp = "");

/// <summary>
/// Host callback boundary invoked strictly OUTSIDE coordinator locks by <see cref="SingleTrackVoiceCoordinator"/>.
/// Confirm Gate approval authority NEVER flows directly from a router <c>Run</c> verdict: host callbacks
/// retain full onset-UID, generation, RMS, non-repaired transcript, action-kind, focus, and no-voice-payment verification.
/// </summary>
public interface ISingleTrackVoiceHost
{
    SingleTrackHostState CaptureState();
    LiveSpeakerHint GetLiveSpeakerHint(string? utteranceId);
    Task OnRunFromIdleAsync(string goal, IReadOnlyList<string> utteranceIds, bool speechConfirmed, long preAwaitEpoch, CancellationToken ct);
    Task OnRedirectConfirmedAsync(string replacementGoal, IReadOnlyList<string> utteranceIds, long preAwaitEpoch, CancellationToken ct);
    Task OnCancelPartialRedirectAsync(long preAwaitEpoch, CancellationToken ct);
    Task OnStopAsync(VoiceRouterState originState, long preAwaitEpoch, Guid? originReviewId, IReadOnlyList<string> retiredUtteranceIds, CancellationToken ct);
    Task OnConfirmPendingFinalAsync(string finalText, string? utteranceId, Guid reviewId, ActionReviewVoiceMatch deterministicMatch, CancellationToken ct);
    Task OnCancelUnconfirmedTurnAsync(long preAwaitEpoch, CancellationToken ct);
}

/// <summary>
/// Pure event-driven, single-flight single-track voice orchestrator encapsulating <see cref="TranscriptFeed"/>,
/// <see cref="SingleTrackPlan"/>, <see cref="RouterRecentAmbientBuffer"/>, cross-await staleness guards
/// (<c>generation</c>/<c>epoch</c>/<c>revision</c>/<c>reviewId</c>/<c>mute</c>), strict single-UID Confirm Gate
/// enforcement, and privacy-gated <c>voice.router_decision</c> telemetry (Wave 2B-1 standalone verified
/// orchestrator prepared for atomic v1.79.0 <c>AgentSession</c> cutover).
/// </summary>
public sealed class SingleTrackVoiceCoordinator : IDisposable
{
    private readonly object _gate = new();
    private readonly ISingleTrackVoiceHost _host;
    private readonly Func<VoiceRouterInput, string, CancellationToken, Task<VoiceRouterVerdict>> _router;
    private readonly ITelemetrySink _telemetry;
    private readonly Func<double> _clock;
    private readonly TranscriptFeed _feed = new();
    private readonly SingleTrackPlan _plan = new();
    private readonly RouterRecentAmbientBuffer _ambientBuffer;
    private readonly CancellationTokenSource _disposeCts = new();

    private bool _drainInFlight;
    private bool _drainNeedsRepass;
    private ulong _drainGeneration;
    private CancellationTokenSource? _activeDrainCts;
    private Task _activeDrainTask = Task.CompletedTask;
    private bool _disposed;

    public SingleTrackVoiceCoordinator(
        ISingleTrackVoiceHost host,
        Func<VoiceRouterInput, string, CancellationToken, Task<VoiceRouterVerdict>> router,
        ITelemetrySink? telemetry = null,
        Func<double>? clock = null,
        RouterRecentAmbientBuffer? ambientBuffer = null)
    {
        _host = host ?? throw new ArgumentNullException(nameof(host));
        _router = router ?? throw new ArgumentNullException(nameof(router));
        _telemetry = telemetry ?? NullTelemetrySink.Instance;
        _clock = clock ?? DefaultMonotonicSeconds;
        _ambientBuffer = ambientBuffer ?? new RouterRecentAmbientBuffer(clock: _clock);
    }

    public RouterRecentAmbientBuffer AmbientBuffer => _ambientBuffer;

    public Task WhenIdle
    {
        get { lock (_gate) return _activeDrainTask; }
    }

    public bool HasActivePlan
    {
        get { lock (_gate) return _plan.IsActive; }
    }

    public bool IsPlanDirty
    {
        get { lock (_gate) return _plan.IsDirty; }
    }

    public bool IsPlanSpeechConfirmed
    {
        get { lock (_gate) return _plan.SpeechConfirmed; }
    }

    public string ActivePlanGoal
    {
        get { lock (_gate) return _plan.ActiveGoal; }
    }

    public string PendingFeedText
    {
        get { lock (_gate) return _feed.Text; }
    }

    public ulong FeedRevision
    {
        get { lock (_gate) return _feed.Revision; }
    }

    public void IngestPartial(string? text, string? utteranceId)
    {
        SingleTrackHostState hostState = _host.CaptureState();
        if (hostState.IsMutedOrUnavailable)
            return;

        bool singleUid = hostState.State == VoiceRouterState.ConfirmPending;
        double now = _clock();
        bool changed;
        lock (_gate)
        {
            if (_disposed)
                return;
            changed = _feed.IngestPartial(text, utteranceId, now, singleUtteranceOnly: singleUid);
            if (changed)
                ScheduleDrainLocked();
        }
    }

    public void IngestFinal(string? text, string? utteranceId, string? activeNewerUtteranceId = null)
    {
        SingleTrackHostState hostState = _host.CaptureState();
        if (hostState.IsMutedOrUnavailable)
            return;

        bool singleUid = hostState.State == VoiceRouterState.ConfirmPending;
        double now = _clock();
        string trimmed = (text ?? string.Empty).Trim();
        bool cancelUnconfirmedInFlight = false;
        long cancelEpoch = hostState.TurnEpoch;

        lock (_gate)
        {
            if (_disposed)
                return;
            bool hadContent = _feed.IngestFinal(text, utteranceId, now, activeNewerUtteranceId, singleUtteranceOnly: singleUid);
            if (trimmed.Length == 0)
            {
                if (_plan.IsActive && !_plan.SpeechConfirmed)
                {
                    cancelUnconfirmedInFlight = true;
                    _plan.ClearGoal();
                }
            }
            if (hadContent || !_feed.IsEmpty)
                ScheduleDrainLocked();
        }

        if (cancelUnconfirmedInFlight)
        {
            _ = Task.Run(async () =>
            {
                try { await _host.OnCancelUnconfirmedTurnAsync(cancelEpoch, _disposeCts.Token).ConfigureAwait(false); }
                catch { }
            });
        }
    }

    /// <summary>Consumes a dirty in-flight <c>ActiveGoal</c> exactly once before terminal turn completion.</summary>
    public string? ConsumeDirtyGoalForContinuation()
    {
        lock (_gate)
            return _plan.ConsumeDirtyForDrain();
    }

    /// <summary>Notifies coordinator that the active turn completed, recording the anchor and re-draining any buffered <c>.wait</c> text.</summary>
    public void NotifyActiveTurnCompleted(bool executedExternalOrVisual, bool hadHardRefusal)
    {
        double now = _clock();
        lock (_gate)
        {
            if (_disposed)
                return;
            _plan.Complete(executedExternalOrVisual, hadHardRefusal, now);
            if (!_feed.IsEmpty)
                ScheduleDrainLocked();
        }
    }

    /// <summary>
    /// Resets feed, plan, ambient buffer, bumps drain generation, and atomically detaches any blocked
    /// drain task so subsequent utterances immediately schedule a fresh drain on the new generation!
    /// </summary>
    public void Reset(bool clearCompletedAnchor = true)
    {
        CancellationTokenSource? ctsToCancel;
        lock (_gate)
        {
            _drainGeneration = unchecked(_drainGeneration + 1);
            _drainInFlight = false;
            _drainNeedsRepass = false;
            ctsToCancel = _activeDrainCts;
            _activeDrainCts = null;
            _activeDrainTask = Task.CompletedTask;
            _feed.Clear();
            _plan.ClearGoal(clearCompletedAnchor: clearCompletedAnchor);
            _ambientBuffer.Clear();
        }
        if (ctsToCancel is not null)
        {
            try { ctsToCancel.Cancel(); } catch { }
        }
    }

    private void ScheduleDrainLocked()
    {
        if (_disposed)
            return;
        if (_drainInFlight)
        {
            _drainNeedsRepass = true;
            return;
        }
        _drainInFlight = true;
        ulong gen = _drainGeneration;
        var drainCts = CancellationTokenSource.CreateLinkedTokenSource(_disposeCts.Token);
        _activeDrainCts = drainCts;
        _activeDrainTask = Task.Run(() => RunDrainLoopAsync(gen, drainCts));
    }

    private async Task RunDrainLoopAsync(ulong startGeneration, CancellationTokenSource drainCts)
    {
        CancellationToken ct = drainCts.Token;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                // 1. Capture host state outside coordinator lock, then snapshot feed + plan atomically under _gate.
                SingleTrackHostState preHost = _host.CaptureState();
                if (preHost.IsMutedOrUnavailable)
                    break;

                string text;
                IReadOnlyList<string> uids;
                bool speechConfirmed;
                ulong revision;
                string activeGoal;
                string? activeUid;
                bool suppressedByCompletedAnchor = false;
                double now = _clock();

                lock (_gate)
                {
                    if (_disposed || _drainGeneration != startGeneration)
                        return;

                    _drainNeedsRepass = false;
                    _feed.PruneExpired(now);
                    if (_feed.IsEmpty)
                        break;

                    revision = _feed.Revision;
                    text = _feed.Text;
                    uids = _feed.UtteranceIds;
                    speechConfirmed = _feed.SpeechConfirmed;
                    activeUid = _feed.ActiveUtteranceId ?? (uids.Count > 0 ? uids[^1] : null);
                    activeGoal = _plan.IsActive ? _plan.ActiveGoal : string.Empty;

                    if (preHost.State == VoiceRouterState.Idle &&
                        speechConfirmed &&
                        _plan.ShouldSuppressCompletedFinal(text, uids, now))
                    {
                        _ = _feed.ConsumeAll();
                        suppressedByCompletedAnchor = true;
                    }
                }

                if (suppressedByCompletedAnchor)
                    continue;

                Dictionary<string, LiveSpeakerHint> CaptureSpeakersByUid(bool admissionActive, out LiveSpeakerHint aggregate)
                {
                    var map = new Dictionary<string, LiveSpeakerHint>(StringComparer.Ordinal);
                    if (!admissionActive)
                    {
                        aggregate = LiveSpeakerHint.Unknown;
                        return map;
                    }
                    // Anchor aggregate strictly to the current active UID (never promoting an Unknown trailing
                    // utterance to Owner just because an earlier stitched UID was Owner!), while still honoring
                    // Other / Overlap vetoes across all contributing UIDs.
                    LiveSpeakerHint primary = _host.GetLiveSpeakerHint(activeUid);
                    if (!string.IsNullOrEmpty(activeUid))
                        map[activeUid] = primary;

                    for (int i = 0; i < uids.Count; i++)
                    {
                        string uid = uids[i];
                        if (string.IsNullOrEmpty(uid))
                            continue;
                        LiveSpeakerHint h = map.TryGetValue(uid, out LiveSpeakerHint existing)
                            ? existing
                            : (map[uid] = _host.GetLiveSpeakerHint(uid));
                        if (h == LiveSpeakerHint.Other)
                            primary = LiveSpeakerHint.Other;
                        else if (primary != LiveSpeakerHint.Other && h == LiveSpeakerHint.Overlap)
                            primary = LiveSpeakerHint.Overlap;
                    }
                    aggregate = primary;
                    return map;
                }

                Dictionary<string, LiveSpeakerHint> preSpeakersByUid = CaptureSpeakersByUid(preHost.SpeakerAdmissionActive, out LiveSpeakerHint preSpeaker);

                var routerInput = new VoiceRouterInput(
                    preHost.State,
                    activeGoal,
                    speechConfirmed,
                    text,
                    preSpeaker);

                // 2. ConfirmPending deterministic guard BEFORE calling any backend router (never approve partial,
                //    strict onset-bound single UID, never let router.Run directly authorize an action!).
                VoiceRouterVerdict verdict;
                if (preHost.State == VoiceRouterState.ConfirmPending)
                {
                    verdict = CloudDecisionSidecar.DeterministicFallbackRoute(routerInput, reason: "confirm_pending_deterministic");
                }
                else
                {
                    try
                    {
                        verdict = await _router(routerInput, preHost.FrontmostApp, ct).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        return;
                    }
                    catch
                    {
                        verdict = CloudDecisionSidecar.DeterministicFallbackRoute(routerInput, reason: "router_exception");
                    }
                }

                if (ct.IsCancellationRequested)
                    return;

                // 3. Re-capture live host state & per-UID speaker hints AFTER await!
                SingleTrackHostState postHost = _host.CaptureState();
                if (postHost.IsMutedOrUnavailable)
                    return;

                Dictionary<string, LiveSpeakerHint> postSpeakersByUid = CaptureSpeakersByUid(postHost.SpeakerAdmissionActive, out LiveSpeakerHint postSpeaker);
                bool speakerChangedOrBystander =
                    preHost.SpeakerAdmissionActive != postHost.SpeakerAdmissionActive ||
                    preSpeaker == LiveSpeakerHint.Other ||
                    postSpeaker == LiveSpeakerHint.Other ||
                    preSpeakersByUid.Count != postSpeakersByUid.Count;
                if (!speakerChangedOrBystander)
                {
                    foreach (var (uidKey, preHint) in preSpeakersByUid)
                    {
                        if (!postSpeakersByUid.TryGetValue(uidKey, out LiveSpeakerHint postHint) ||
                            preHint != postHint ||
                            postHint == LiveSpeakerHint.Other)
                        {
                            speakerChangedOrBystander = true;
                            break;
                        }
                    }
                }

                // 4. Unconditional epoch & review staleness guards across ALL verdicts (P1 #11)!
                if (postHost.TurnEpoch != preHost.TurnEpoch)
                {
                    if (verdict.Decision == SemanticVoiceRouteDecision.Stop)
                    {
                        bool hasRemainingAfterRetire = false;
                        lock (_gate)
                        {
                            if (_disposed || _drainGeneration != startGeneration)
                                return;
                            _feed.ConsumeMatching(new HashSet<string>(uids, StringComparer.Ordinal));
                            hasRemainingAfterRetire = !_feed.IsEmpty;
                        }
                        if (hasRemainingAfterRetire)
                            continue;
                        break;
                    }
                    // Non-Stop verdict crossed a turn boundary (e.g. Running A -> Running B): re-evaluate fresh!
                    continue;
                }

                if (preHost.State == VoiceRouterState.ConfirmPending &&
                    (postHost.State != VoiceRouterState.ConfirmPending || postHost.ActiveReviewId != preHost.ActiveReviewId))
                {
                    continue;
                }

                if (verdict.Decision != SemanticVoiceRouteDecision.Stop && postHost.State != preHost.State)
                    continue;

                // 5. Single atomic _gate critical section verifying _feed.Revision AND committing state (P1 #11)!
                bool staleRevision = false;
                bool shouldReturn = false;
                bool reDrainAfterAction = false;
                TranscriptFeed.ConsumedSnapshot consumed = default;
                bool runConfirmPending = false;
                bool runFromIdle = false;
                bool cancelPartialRedirect = false;
                bool dispatchConfirmedRedirect = false;
                bool dispatchStop = false;

                lock (_gate)
                {
                    if (_disposed || _drainGeneration != startGeneration)
                        return;

                    if (verdict.Decision != SemanticVoiceRouteDecision.Stop && _feed.Revision != revision)
                    {
                        staleRevision = true;
                    }
                    else
                    {
                        switch (verdict.Decision)
                        {
                            case SemanticVoiceRouteDecision.Wait:
                                _feed.MarkEvaluated(revision);
                                shouldReturn = !_drainNeedsRepass && _feed.Revision == revision;
                                break;

                            case SemanticVoiceRouteDecision.Ambient:
                                consumed = _feed.ConsumeAll();
                                if (postHost.SpeakerAdmissionActive && !string.IsNullOrEmpty(consumed.Text))
                                {
                                    string? ambientUid = consumed.UtteranceIds.Count > 0 ? consumed.UtteranceIds[^1] : null;
                                    _ambientBuffer.Append(consumed.Text, postSpeaker, _clock(), ambientUid);
                                }
                                break;

                            case SemanticVoiceRouteDecision.Stop:
                                _feed.ConsumeMatching(new HashSet<string>(uids, StringComparer.Ordinal));
                                _plan.ClearGoal();
                                reDrainAfterAction = !_feed.IsEmpty;
                                dispatchStop = true;
                                break;

                            case SemanticVoiceRouteDecision.Redirect:
                                if (!speechConfirmed)
                                {
                                    _plan.ClearGoal();
                                    _feed.MarkEvaluated(revision);
                                    cancelPartialRedirect = true;
                                }
                                else
                                {
                                    consumed = _feed.ConsumeAll();
                                    _plan.Begin(consumed.Text, (ulong)Math.Max(0, postHost.TurnEpoch + 1), consumed.SpeechConfirmed, consumed.UtteranceIds, consumed.Segments);
                                    dispatchConfirmedRedirect = true;
                                }
                                break;

                            case SemanticVoiceRouteDecision.Run:
                                consumed = _feed.ConsumeAll();
                                if (postHost.State == VoiceRouterState.ConfirmPending)
                                {
                                    runConfirmPending = true;
                                }
                                else if (postHost.State == VoiceRouterState.Running)
                                {
                                    if (!_plan.IsActive)
                                        _plan.Begin(consumed.Text, (ulong)Math.Max(0, postHost.TurnEpoch), consumed.SpeechConfirmed, consumed.UtteranceIds, consumed.Segments);
                                    else
                                        _plan.ApplyInFlightRun(consumed.Text, consumed.SpeechConfirmed, consumed.UtteranceIds, consumed.Segments);
                                }
                                else
                                {
                                    _plan.Begin(consumed.Text, (ulong)Math.Max(0, postHost.TurnEpoch + 1), consumed.SpeechConfirmed, consumed.UtteranceIds, consumed.Segments);
                                    runFromIdle = true;
                                }
                                break;
                        }
                    }
                }

                if (staleRevision)
                    continue;

                // Privacy-gated telemetry logged strictly AFTER snapshot validation and multi-UID speaker recheck (P1 #12)!
                bool allowTelemetryPreview = _telemetry.KeepText && !speakerChangedOrBystander;
                var telemetryInput = routerInput with { LiveSpeaker = postSpeaker };
                _telemetry.RecordEvent(
                    "voice.router_decision",
                    0,
                    VoiceTelemetryPrivacy.BuildRouterDecisionFields(
                        telemetryInput, verdict, allowTelemetryPreview, activeUid, postHost.TurnEpoch));

                if (shouldReturn)
                    return;

                // 6. Execute host effects strictly OUTSIDE _gate.
                if (dispatchStop)
                {
                    await _host.OnStopAsync(preHost.State, preHost.TurnEpoch, preHost.ActiveReviewId, uids, ct).ConfigureAwait(false);
                    if (reDrainAfterAction)
                        continue;
                }
                else if (cancelPartialRedirect)
                {
                    await _host.OnCancelPartialRedirectAsync(preHost.TurnEpoch, ct).ConfigureAwait(false);
                    lock (_gate)
                    {
                        if (_disposed || _drainGeneration != startGeneration)
                            return;
                        if (!_drainNeedsRepass && _feed.Revision == revision)
                            return;
                    }
                }
                else if (dispatchConfirmedRedirect)
                {
                    await _host.OnRedirectConfirmedAsync(consumed.Text, consumed.UtteranceIds, preHost.TurnEpoch, ct).ConfigureAwait(false);
                }
                else if (runConfirmPending)
                {
                    string? singleUid = consumed.UtteranceIds.Count == 1 ? consumed.UtteranceIds[0] : null;
                    bool matchesOnset = postHost.ActiveReviewId.HasValue &&
                                        consumed.SpeechConfirmed &&
                                        !string.IsNullOrEmpty(singleUid) &&
                                        string.Equals(singleUid, postHost.ReviewOnsetUtteranceId, StringComparison.Ordinal);
                    if (matchesOnset)
                    {
                        ActionReviewVoiceMatch reviewMatch = ActionReviewVoiceMatcher.EvaluateFinalTranscript(consumed.Text);
                        await _host.OnConfirmPendingFinalAsync(
                            consumed.Text, singleUid, postHost.ActiveReviewId!.Value, reviewMatch, ct).ConfigureAwait(false);
                    }
                }
                else if (runFromIdle)
                {
                    await _host.OnRunFromIdleAsync(consumed.Text, consumed.UtteranceIds, consumed.SpeechConfirmed, preHost.TurnEpoch, ct).ConfigureAwait(false);
                }

                lock (_gate)
                {
                    if (_disposed || _drainGeneration != startGeneration)
                        return;
                    if (!_drainNeedsRepass && _feed.IsEmpty)
                        return;
                }
            }
        }
        finally
        {
            // Generation-fenced cleanup: an older cancelled/reset drain task NEVER clears a newer drain's _drainInFlight!
            lock (_gate)
            {
                if (_drainGeneration == startGeneration)
                {
                    _drainInFlight = false;
                    if (ReferenceEquals(_activeDrainCts, drainCts))
                        _activeDrainCts = null;
                    if (!_disposed && _drainNeedsRepass)
                    {
                        _drainNeedsRepass = false;
                        ScheduleDrainLocked();
                    }
                }
            }
            try { drainCts.Dispose(); } catch { }
        }
    }

    public void Dispose()
    {
        CancellationTokenSource? drainCtsToCancel;
        lock (_gate)
        {
            if (_disposed)
                return;
            _disposed = true;
            _drainGeneration = unchecked(_drainGeneration + 1);
            _drainInFlight = false;
            _drainNeedsRepass = false;
            drainCtsToCancel = _activeDrainCts;
            _activeDrainCts = null;
            _feed.Clear();
            _plan.ClearGoal(clearCompletedAnchor: true);
            _ambientBuffer.Clear();
        }
        if (drainCtsToCancel is not null)
        {
            try { drainCtsToCancel.Cancel(); } catch { }
        }
        try { _disposeCts.Cancel(); } catch { }
    }

    private static double DefaultMonotonicSeconds() =>
        (double)Stopwatch.GetTimestamp() / Stopwatch.Frequency;
}
