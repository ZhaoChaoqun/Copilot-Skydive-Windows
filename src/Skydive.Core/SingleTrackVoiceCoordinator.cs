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
/// <see cref="LiveSpeakerHint.Other"/>, or when <see cref="SemanticVoiceRouteDecision.Chat"/>.
/// </summary>
public static class VoiceTelemetryPrivacy
{
    public static Dictionary<string, object?> BuildRouterDecisionFields(
        VoiceRouterInput input,
        VoiceRouterState state,
        bool speechConfirmed,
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
            ["state"] = state.ToWireValue(),
            ["decision"] = verdict.Decision.ToSemanticTokenLabel(),
            ["speech_confirmed"] = speechConfirmed,
            ["live_speaker"] = input.LiveSpeaker.ToWireValue(),
            ["latency_ms"] = Math.Round(Math.Max(0.0, verdict.LatencyMs), 1),
            ["short_circuited_reason"] = verdict.ShortCircuitedReason,
            ["is_fallback"] = verdict.IsFallback,
            ["text_chars"] = text.Length
        };
        if (verdict.Probabilities is { Count: > 0 } probabilities)
        {
            var probs = new Dictionary<string, double>(probabilities.Count, StringComparer.Ordinal);
            foreach (var (k, v) in probabilities)
                probs[k.ToSemanticTokenLabel()] = Math.Round(v, 4);
            fields["probabilities"] = probs;
        }
        if (!string.IsNullOrEmpty(utteranceId))
            fields["utterance_id"] = utteranceId;
        if (turnEpoch.HasValue)
            fields["turn_epoch"] = turnEpoch.Value;

        if (keepText &&
            verdict.Decision != SemanticVoiceRouteDecision.Chat &&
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
/// Per-event frozen context carried alongside a voice Partial or Final into
/// <see cref="SingleTrackVoiceCoordinator"/> (aligned with macOS PR #190 <c>RouteTriggerContext</c>).
/// Authoritative Finals NEVER borrow another utterance's <see cref="OnsetReviewId"/>.
/// </summary>
public sealed record VoiceRouteTriggerContext(
    string? TriggerUid,
    string? ItemId = null,
    SpeechUtteranceMetrics? UtteranceMetrics = null,
    Guid? OnsetReviewId = null,
    bool IsAuthoritativeFinal = false,
    long VoiceGeneration = 0,
    long? PreflightTurnEpoch = null,
    Func<bool>? EntryStillValid = null,
    Guid? ConfirmOnlyReviewId = null);

/// <summary>
/// Immutable host state snapshot queried under lock by <see cref="SingleTrackVoiceCoordinator"/>
/// before and after every router evaluation.
/// </summary>
public sealed record SingleTrackHostState(
    VoiceRouterState State,
    long TurnEpoch,
    Guid? ActiveReviewId,
    string? ReviewOnsetUtteranceId,
    bool IsMutedOrUnavailable,
    bool SpeakerAdmissionActive,
    string FrontmostApp = "",
    bool SemanticRouterActive = true,
    string? ActiveForegroundUtteranceId = null,
    bool IsTextComposing = false,
    bool AcceptingFollowUp = true);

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

    async Task<Task<AgentTurnReport?>?> StartRunFromIdleAsync(
        string goal,
        IReadOnlyList<string> utteranceIds,
        IReadOnlyList<SingleTrackPlan.GoalSegment> segments,
        bool speechConfirmed,
        long preAwaitEpoch,
        VoiceRouteTriggerContext? trigger,
        CancellationToken ct)
    {
        await OnRunFromIdleAsync(goal, utteranceIds, speechConfirmed, preAwaitEpoch, ct).ConfigureAwait(false);
        return null;
    }

    async Task<Task<AgentTurnReport?>?> StartRedirectConfirmedAsync(
        string replacementGoal,
        IReadOnlyList<string> utteranceIds,
        IReadOnlyList<SingleTrackPlan.GoalSegment> segments,
        long preAwaitEpoch,
        bool isFallbackVerdict,
        VoiceRouteTriggerContext? trigger,
        CancellationToken ct)
    {
        await OnRedirectConfirmedAsync(replacementGoal, utteranceIds, preAwaitEpoch, ct).ConfigureAwait(false);
        return null;
    }

    void OnInFlightGoalUpdated(long turnEpoch, string updatedGoal, bool speechConfirmed, IReadOnlyList<string> utteranceIds, VoiceRouteTriggerContext? trigger) { }

    void OnInFlightGoalUpdated(long turnEpoch, string updatedGoal, bool speechConfirmed, bool isDirty, IReadOnlyList<string> utteranceIds, VoiceRouteTriggerContext? trigger) =>
        OnInFlightGoalUpdated(turnEpoch, updatedGoal, speechConfirmed, utteranceIds, trigger);

    Task OnConfirmedWaitHoldReleaseAsync(IReadOnlyList<string> utteranceIds, VoiceRouteTriggerContext? trigger, CancellationToken ct) =>
        Task.CompletedTask;

    void OnStaleTriggerDiscarded(IReadOnlyList<string> utteranceIds, VoiceRouteTriggerContext? trigger) { }

    /// <summary>
    /// When <c>true</c>, <see cref="SingleTrackVoiceCoordinator"/> defers consuming <c>TranscriptFeed</c>
    /// and never pre-binds <c>SingleTrackPlan</c> on <c>Idle.Run</c> until <see cref="StartRunFromIdleAsync"/>
    /// returns a real adopted turn task (eliminating bogus pre-bound plans and rollback races!).
    /// </summary>
    bool UsesTransactionalIdleAdoption => false;

    Task OnCompletedFinalSuppressedAsync(string goal, IReadOnlyList<string> utteranceIds, VoiceRouteTriggerContext? trigger, CancellationToken ct) =>
        Task.CompletedTask;

    Task OnStopWithTriggerAsync(
        VoiceRouterState originState,
        long preAwaitEpoch,
        Guid? originReviewId,
        IReadOnlyList<string> retiredUtteranceIds,
        bool speechConfirmed,
        VoiceRouteTriggerContext? trigger,
        CancellationToken ct) =>
        OnStopAsync(originState, preAwaitEpoch, originReviewId, retiredUtteranceIds, ct);

    Task OnConfirmPendingFinalWithTriggerAsync(
        string finalText,
        string? utteranceId,
        Guid reviewId,
        ActionReviewVoiceMatch deterministicMatch,
        VoiceRouteTriggerContext? trigger,
        CancellationToken ct) =>
        OnConfirmPendingFinalAsync(finalText, utteranceId, reviewId, deterministicMatch, ct);

    Task<Task<AgentTurnReport?>?> OnConfirmPendingVoiceRunAsync(
        string finalText,
        IReadOnlyList<string> utteranceIds,
        IReadOnlyList<SingleTrackPlan.GoalSegment> segments,
        long preAwaitEpoch,
        Guid reviewId,
        ActionReviewVoiceMatch deterministicMatch,
        VoiceRouteTriggerContext? trigger,
        CancellationToken ct) =>
        OnConfirmPendingFinalWithTriggerAsync(
            finalText,
            utteranceIds.Count == 1 ? utteranceIds[0] : trigger?.TriggerUid,
            reviewId,
            deterministicMatch,
            trigger,
            ct).ContinueWith<Task<AgentTurnReport?>?>(static _ => null, TaskScheduler.Default);

    Task OnAmbientConsumedAsync(string text, LiveSpeakerHint speaker, bool speechConfirmed, VoiceRouteTriggerContext? trigger, CancellationToken ct) =>
        Task.CompletedTask;

    Task<Task<AgentTurnReport?>?> OnConfirmPendingRedirectAsync(
        string replacementGoal,
        IReadOnlyList<string> utteranceIds,
        IReadOnlyList<SingleTrackPlan.GoalSegment> segments,
        long preAwaitEpoch,
        Guid reviewId,
        VoiceRouteTriggerContext? trigger,
        CancellationToken ct) =>
        StartRedirectConfirmedAsync(replacementGoal, utteranceIds, segments, preAwaitEpoch, isFallbackVerdict: false, trigger, ct);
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
    public const string LivePartialTier2Header =
        "[Live partial: the speaker has not finished. Plan only the explicit request. Do not infer missing details or submit anything.]";

    private sealed class FinalRouteWaiter(ulong targetRevision, string? utteranceId)
    {
        public ulong TargetRevision { get; } = targetRevision;
        public string? UtteranceId { get; } = utteranceId;
        public TaskCompletionSource<Task<AgentTurnReport?>?> Completion { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private readonly object _gate = new();
    private readonly ISingleTrackVoiceHost _host;
    private readonly Func<VoiceRouterInput, VoiceRouterState, bool, string, CancellationToken, Task<VoiceRouterVerdict>> _router;
    private readonly ITelemetrySink _telemetry;
    private readonly Func<double> _clock;
    private readonly TranscriptFeed _feed = new();
    private readonly SingleTrackPlan _plan = new();
    private readonly RouterRecentAmbientBuffer _ambientBuffer;
    private readonly CancellationTokenSource _disposeCts = new();
    private readonly List<FinalRouteWaiter> _pendingFinalWaiters = [];
    private readonly Dictionary<string, (Guid ReviewId, ulong IngestedFeedRevision)> _confirmOnlyReviewIdByUid = new(StringComparer.Ordinal);

    private VoiceRouteTriggerContext? _latestTriggerContext;
    private VoiceRouterState? _lastEvaluatedRouterState;
    private LiveSpeakerHint? _lastEvaluatedLiveSpeaker;
    private long _lastClosedOrCompletedEpoch = -1;
    private bool _drainInFlight;
    private bool _drainNeedsRepass;
    private ulong _drainGeneration;
    private CancellationTokenSource? _activeDrainCts;
    private Task _activeDrainTask = Task.CompletedTask;
    private bool _disposed;

    public SingleTrackVoiceCoordinator(
        ISingleTrackVoiceHost host,
        Func<VoiceRouterInput, VoiceRouterState, bool, string, CancellationToken, Task<VoiceRouterVerdict>> router,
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

    public SingleTrackVoiceCoordinator(
        ISingleTrackVoiceHost host,
        Func<VoiceRouterInput, string, CancellationToken, Task<VoiceRouterVerdict>> router,
        ITelemetrySink? telemetry = null,
        Func<double>? clock = null,
        RouterRecentAmbientBuffer? ambientBuffer = null)
        : this(
            host,
            (input, _, _, app, ct) => router(input, app, ct),
            telemetry,
            clock,
            ambientBuffer)
    {
        ArgumentNullException.ThrowIfNull(router);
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

    public bool HasPendingWork
    {
        get { lock (_gate) return _plan.IsActive || !_feed.IsEmpty || _drainInFlight; }
    }

    public bool IsUnconfirmedActiveTurn(long turnEpoch)
    {
        if (turnEpoch < 0)
            return false;
        lock (_gate)
            return _plan.IsUnconfirmedForEpoch((ulong)turnEpoch);
    }

    public void BindActiveTurnPlan(
        string goal,
        long actualTurnEpoch,
        bool speechConfirmed,
        IReadOnlyList<string>? utteranceIds = null,
        IReadOnlyList<SingleTrackPlan.GoalSegment>? segments = null)
    {
        if (actualTurnEpoch < 0)
            return;
        lock (_gate)
        {
            if (_disposed)
                return;
            _plan.Begin(goal, (ulong)actualTurnEpoch, speechConfirmed, utteranceIds ?? [], segments);
        }
    }

    public SingleTrackPlan.DirtyGoalSnapshot? PeekDirtyGoalForContinuation(long expectedTurnEpoch)
    {
        if (expectedTurnEpoch < 0)
            return null;
        lock (_gate)
            return _plan.PeekDirtyForDrain((ulong)expectedTurnEpoch);
    }

    /// <summary>
    /// P1 #4: Atomically peeks a dirty goal OR closes follow-up admission inside the SAME <c>_gate</c> lock
    /// that <see cref="RunDrainLoopAsync"/> holds when consuming <c>Running.Run</c>, eliminating the terminal-window TOCTOU!
    /// </summary>
    public SingleTrackPlan.DirtyGoalSnapshot? PeekDirtyGoalOrCloseFollowUp(long expectedTurnEpoch, bool allowDirty)
    {
        if (expectedTurnEpoch < 0)
            return null;
        ulong ep = (ulong)expectedTurnEpoch;
        lock (_gate)
        {
            if (_disposed || !_plan.IsActive || _plan.TurnEpoch != ep)
                return null;
            if (allowDirty && _plan.PeekDirtyForDrain(ep) is { } dirty)
                return dirty;
            _plan.CloseFollowUp(ep);
            if (expectedTurnEpoch > _lastClosedOrCompletedEpoch)
                _lastClosedOrCompletedEpoch = expectedTurnEpoch;
            return null;
        }
    }

    public void CloseActiveTurnFollowUp(long expectedTurnEpoch)
    {
        if (expectedTurnEpoch < 0)
            return;
        ulong ep = (ulong)expectedTurnEpoch;
        lock (_gate)
        {
            if (!_disposed)
            {
                _plan.CloseFollowUp(ep);
                if (expectedTurnEpoch > _lastClosedOrCompletedEpoch)
                    _lastClosedOrCompletedEpoch = expectedTurnEpoch;
            }
        }
    }

    public bool AcknowledgeDirtyGoalDispatched(long expectedPlanRevision, string dispatchedGoal, IReadOnlyList<string>? dispatchedUids = null)
    {
        lock (_gate)
            return _plan.AcknowledgeDirtyDispatched(expectedPlanRevision, dispatchedGoal, dispatchedUids);
    }

    public bool UpdatePostStopPartialRevision(string? text, string? utteranceId)
    {
        SingleTrackHostState hostState = _host.CaptureState();
        if (hostState.IsMutedOrUnavailable)
            return false;
        double now = _clock();
        lock (_gate)
        {
            if (_disposed)
                return false;
            bool updated = _feed.UpdatePostStopPartialRevision(
                text, utteranceId, now, singleUtteranceOnly: hostState.State == VoiceRouterState.ConfirmPending);
            if (updated)
            {
                _lastEvaluatedRouterState = hostState.State;
                _lastEvaluatedLiveSpeaker = hostState.SpeakerAdmissionActive
                    ? _host.GetLiveSpeakerHint(utteranceId)
                    : LiveSpeakerHint.Unknown;
            }
            return updated;
        }
    }

    public void IngestPartial(string? text, string? utteranceId, VoiceRouteTriggerContext? trigger = null)
    {
        SingleTrackHostState hostState = _host.CaptureState();
        if (hostState.IsMutedOrUnavailable)
            return;

        bool singleUid = hostState.State == VoiceRouterState.ConfirmPending;
        double now = _clock();
        bool changed;
        List<string>? displacedConfirmUids = null;
        lock (_gate)
        {
            if (_disposed)
                return;
            UpdateLatestTriggerContextLocked(trigger ?? new VoiceRouteTriggerContext(utteranceId, IsAuthoritativeFinal: false));
            changed = _feed.IngestPartial(text, utteranceId, now, singleUtteranceOnly: singleUid);
            displacedConfirmUids = CollectDisplacedConfirmOnlyUidsLocked();
            if (changed)
                ScheduleDrainLocked();
        }
        if (displacedConfirmUids is { Count: > 0 })
            _host.OnStaleTriggerDiscarded(displacedConfirmUids, null);
    }

    public void IngestFinal(
        string? text,
        string? utteranceId,
        string? activeNewerUtteranceId = null,
        VoiceRouteTriggerContext? trigger = null)
    {
        _ = IngestFinalInternal(text, utteranceId, activeNewerUtteranceId, trigger, out _, out _, out _, out bool cancelUnconfirmed, out long cancelEpoch, createWaiter: false);
        if (cancelUnconfirmed)
        {
            _ = Task.Run(async () =>
            {
                try { await _host.OnCancelUnconfirmedTurnAsync(cancelEpoch, _disposeCts.Token).ConfigureAwait(false); }
                catch { }
            });
        }
    }

    /// <summary>
    /// Clears an ignored barge-in utterance's unconfirmed partial from BOTH <see cref="TranscriptFeed"/>
    /// and <see cref="SingleTrackPlan"/> atomically under <c>_gate</c> (macOS PR #196: preserves all
    /// other utterances and confirmed segments).
    /// </summary>
    public bool DiscardIgnoredBargeInUtterance(string? utteranceId)
    {
        if (string.IsNullOrWhiteSpace(utteranceId))
            return false;
        string clean = utteranceId.Trim();
        List<FinalRouteWaiter>? waitersToCancel = null;
        bool removed;
        lock (_gate)
        {
            if (_disposed)
                return false;
            _feed.ClearPartial(clean);
            _confirmOnlyReviewIdByUid.Remove(clean);
            removed = _plan.RemoveUnconfirmedSegment(clean);
            if (string.Equals(_latestTriggerContext?.TriggerUid, clean, StringComparison.Ordinal))
                _latestTriggerContext = null;
            for (int i = _pendingFinalWaiters.Count - 1; i >= 0; i--)
            {
                if (string.Equals(_pendingFinalWaiters[i].UtteranceId, clean, StringComparison.Ordinal))
                {
                    (waitersToCancel ??= []).Add(_pendingFinalWaiters[i]);
                    _pendingFinalWaiters.RemoveAt(i);
                }
            }
        }
        if (waitersToCancel is not null)
            ResolveWaiters(waitersToCancel, null);
        return removed;
    }

    /// <summary>
    /// Atomically applies a verified in-flight voice update (such as a Confirm Gate voice-Final rejection
    /// or spoken correction) onto the active <see cref="SingleTrackPlan"/> for <paramref name="expectedTurnEpoch"/>
    /// (called under <c>_turnControlGate -&gt; _voiceCoordinator._gate</c>).
    /// </summary>
    public bool TryApplyInFlightRunForEpoch(
        long expectedTurnEpoch,
        string text,
        bool speechConfirmed,
        IReadOnlyList<string> utteranceIds,
        IReadOnlyList<SingleTrackPlan.GoalSegment>? segments,
        long? voiceGeneration,
        out string updatedGoal,
        out bool planConfirmed,
        out bool planDirty,
        string? existingDispatchedGoal = null)
    {
        updatedGoal = string.Empty;
        planConfirmed = false;
        planDirty = false;
        if (expectedTurnEpoch < 0 || string.IsNullOrWhiteSpace(text))
            return false;

        ulong expectedEpochU = (ulong)expectedTurnEpoch;
        lock (_gate)
        {
            if (_disposed)
                return false;
            if (_plan.IsActive && _plan.TurnEpoch != expectedEpochU)
                return false;
            if (!_plan.IsActive && expectedTurnEpoch <= _lastClosedOrCompletedEpoch)
                return false;
            if (_plan.IsFollowUpClosedForEpoch(expectedEpochU))
                return false;

            if (!_plan.IsActive)
            {
                // PR #196 R1 P1#6: If voice was enabled mid-text-turn (RetireAllWorkAndReset cleared _plan),
                // re-seed LastDispatchedGoal from existingDispatchedGoal BEFORE applying the new spoken update
                // so _plan.IsDirty == true and `[Updated goal]` is guaranteed to reach the next LLM round!
                string seed = (existingDispatchedGoal ?? string.Empty).Trim();
                if (seed.Length > 0 && !string.Equals(seed, text.Trim(), StringComparison.Ordinal))
                {
                    _plan.Begin(seed, expectedEpochU, speechConfirmed: true, []);
                    _ = _plan.ApplyInFlightRun(text, speechConfirmed, utteranceIds, segments, voiceGeneration);
                }
                else
                {
                    _plan.Begin(text, expectedEpochU, speechConfirmed, utteranceIds, segments, voiceGeneration);
                }
            }
            else
            {
                _ = _plan.ApplyInFlightRun(text, speechConfirmed, utteranceIds, segments, voiceGeneration);
            }

            updatedGoal = _plan.ActiveGoal;
            planConfirmed = _plan.SpeechConfirmed;
            planDirty = _plan.IsDirty;
            return updatedGoal.Length > 0;
        }
    }

    public bool IsPlanRevisionCurrent(long turnEpoch, long expectedPlanRevision)
    {
        if (turnEpoch < 0)
            return false;
        ulong epochU = (ulong)turnEpoch;
        lock (_gate)
            return !_disposed && _plan.IsActive && _plan.TurnEpoch == epochU && _plan.Revision == expectedPlanRevision;
    }

    public void RetireUtterance(string? utteranceId)
    {
        if (string.IsNullOrWhiteSpace(utteranceId))
            return;
        string clean = utteranceId.Trim();
        List<FinalRouteWaiter>? waitersToCancel = null;
        lock (_gate)
        {
            if (_disposed)
                return;
            _feed.ConsumeMatching(new HashSet<string>(StringComparer.Ordinal) { clean });
            _confirmOnlyReviewIdByUid.Remove(clean);
            _plan.RetirePendingUtteranceId(clean);
            if (string.Equals(_latestTriggerContext?.TriggerUid, clean, StringComparison.Ordinal))
                _latestTriggerContext = null;
            for (int i = _pendingFinalWaiters.Count - 1; i >= 0; i--)
            {
                if (string.Equals(_pendingFinalWaiters[i].UtteranceId, clean, StringComparison.Ordinal))
                {
                    (waitersToCancel ??= []).Add(_pendingFinalWaiters[i]);
                    _pendingFinalWaiters.RemoveAt(i);
                }
            }
        }
        if (waitersToCancel is not null)
            ResolveWaiters(waitersToCancel, null);
    }

    public async Task<AgentTurnReport?> IngestFinalAndAwaitRouteAsync(
        string? text,
        string? utteranceId,
        VoiceRouteTriggerContext trigger,
        string? activeNewerUtteranceId = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(trigger);
        VoiceRouteTriggerContext authoritativeTrigger = trigger with { IsAuthoritativeFinal = true };

        bool shouldRunInline = IngestFinalInternal(
            text,
            utteranceId,
            activeNewerUtteranceId,
            authoritativeTrigger,
            out FinalRouteWaiter? waiter,
            out ulong inlineGen,
            out CancellationTokenSource? inlineCts,
            out bool cancelUnconfirmed,
            out long cancelEpoch,
            createWaiter: true);

        if (cancelUnconfirmed)
            await _host.OnCancelUnconfirmedTurnAsync(cancelEpoch, ct).ConfigureAwait(false);

        if (shouldRunInline && inlineCts is not null)
        {
            Task inlineDrainTask = RunDrainLoopAsync(inlineGen, inlineCts);
            lock (_gate)
            {
                if (_drainGeneration == inlineGen && ReferenceEquals(_activeDrainCts, inlineCts))
                    _activeDrainTask = inlineDrainTask;
            }
            await inlineDrainTask.ConfigureAwait(false);
        }

        if (cancelUnconfirmed || waiter is null)
            return null;

        Task<AgentTurnReport?>? turnTask;
        try
        {
            turnTask = await waiter.Completion.Task.WaitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return null;
        }

        if (turnTask is null)
            return null;

        return await turnTask.ConfigureAwait(false);
    }

    private bool IngestFinalInternal(
        string? text,
        string? utteranceId,
        string? activeNewerUtteranceId,
        VoiceRouteTriggerContext? trigger,
        out FinalRouteWaiter? waiter,
        out ulong inlineGen,
        out CancellationTokenSource? inlineCts,
        out bool cancelUnconfirmedInFlight,
        out long cancelEpoch,
        bool createWaiter)
    {
        waiter = null;
        inlineGen = 0;
        inlineCts = null;
        cancelUnconfirmedInFlight = false;
        cancelEpoch = 0;

        SingleTrackHostState hostState = _host.CaptureState();
        if (hostState.IsMutedOrUnavailable)
            return false;

        bool singleUid = hostState.State == VoiceRouterState.ConfirmPending;
        double now = _clock();
        string trimmed = (text ?? string.Empty).Trim();
        string? normUid = string.IsNullOrWhiteSpace(utteranceId) ? null : utteranceId.Trim();
        cancelEpoch = hostState.TurnEpoch;
        bool runInline = false;
        bool rejectedExpiredConfirmOnly = false;
        List<string>? displacedConfirmUids = null;
        VoiceRouteTriggerContext effectiveTrigger = trigger ?? new VoiceRouteTriggerContext(normUid, IsAuthoritativeFinal: true);

        lock (_gate)
        {
            if (_disposed)
                return false;

            if (effectiveTrigger.ConfirmOnlyReviewId is { } confirmOnlyId &&
                (hostState.State != VoiceRouterState.ConfirmPending || hostState.ActiveReviewId != confirmOnlyId))
            {
                rejectedExpiredConfirmOnly = true;
            }
            else
            {
                UpdateLatestTriggerContextLocked(effectiveTrigger);
                bool hadContent = _feed.IngestFinal(text, normUid, now, activeNewerUtteranceId, singleUtteranceOnly: singleUid);
                if (effectiveTrigger.ConfirmOnlyReviewId is { } validConfirmOnlyId)
                {
                    if (normUid is not null && trimmed.Length > 0)
                        _confirmOnlyReviewIdByUid[normUid] = (validConfirmOnlyId, _feed.Revision);
                }
                else if (normUid is not null)
                {
                    _confirmOnlyReviewIdByUid.Remove(normUid);
                }
                // PR #196 R6 P1: If singleUtteranceOnly overwrite (or empty Final) displaced any unsettled
                // confirm-only UID from _feed, collect it so we release its voice hold outside _gate!
                displacedConfirmUids = CollectDisplacedConfirmOnlyUidsLocked();

            if (trimmed.Length == 0)
            {
                // Strict empty-Final ownership (never allow an anonymous empty Final to cancel a named plan
                // unless foreground UID explicitly belongs to that plan!):
                bool ownsUnconfirmed = _plan.IsActive &&
                                       !_plan.SpeechConfirmed &&
                                       _plan.TurnEpoch == (ulong)Math.Max(0, hostState.TurnEpoch) &&
                                       (normUid is not null
                                           ? _plan.UtteranceIds.Contains(normUid, StringComparer.Ordinal)
                                           : (_plan.UtteranceIds.Count == 0 ||
                                              (!string.IsNullOrEmpty(hostState.ActiveForegroundUtteranceId) &&
                                               _plan.UtteranceIds.Contains(hostState.ActiveForegroundUtteranceId, StringComparer.Ordinal))));
                if (ownsUnconfirmed)
                {
                    cancelUnconfirmedInFlight = true;
                    _plan.ClearGoal();
                }
                else if (normUid is not null)
                {
                    _plan.RetirePendingUtteranceId(normUid);
                }

                // P1 #1: NEVER reserve inline _drainInFlight on an empty Final; if surviving buffered Wait text
                // remains in _feed, schedule a normal background drain cleanly without wedging single-flight!
                if (!_feed.IsEmpty)
                    ScheduleDrainLocked();
            }
            else if (hadContent || !_feed.IsEmpty)
            {
                if (createWaiter)
                {
                    waiter = new FinalRouteWaiter(_feed.Revision, normUid);
                    _pendingFinalWaiters.Add(waiter);
                }

                if (createWaiter && !_drainInFlight)
                {
                    _drainInFlight = true;
                    inlineGen = _drainGeneration;
                    inlineCts = CancellationTokenSource.CreateLinkedTokenSource(_disposeCts.Token);
                    _activeDrainCts = inlineCts;
                    runInline = true;
                }
                else
                {
                    ScheduleDrainLocked();
                }
            }
            }
        }

        if (rejectedExpiredConfirmOnly)
        {
            _host.OnStaleTriggerDiscarded(normUid is not null ? [normUid] : [], effectiveTrigger);
            return false;
        }

        if (displacedConfirmUids is { Count: > 0 })
            _host.OnStaleTriggerDiscarded(displacedConfirmUids, null);

        return runInline;
    }

    private void UpdateLatestTriggerContextLocked(VoiceRouteTriggerContext incoming)
    {
        Guid? resolvedOnsetReviewId = incoming.OnsetReviewId;
        if (resolvedOnsetReviewId is null &&
            !incoming.IsAuthoritativeFinal &&
            !string.IsNullOrEmpty(incoming.TriggerUid) &&
            string.Equals(_latestTriggerContext?.TriggerUid, incoming.TriggerUid, StringComparison.Ordinal))
        {
            resolvedOnsetReviewId = _latestTriggerContext?.OnsetReviewId;
        }
        _latestTriggerContext = incoming with { OnsetReviewId = resolvedOnsetReviewId };
    }

    /// <summary>Consumes a dirty in-flight <c>ActiveGoal</c> exactly once before terminal turn completion.</summary>
    public string? ConsumeDirtyGoalForContinuation()
    {
        lock (_gate)
            return _plan.ConsumeDirtyForDrain();
    }

    /// <summary>Notifies coordinator that the active turn completed, recording the anchor strictly when epoch matches and re-draining any buffered <c>.wait</c> or deferred follow-up text.</summary>
    public void NotifyActiveTurnCompleted(bool executedExternalOrVisual, bool hadHardRefusal, long? completedTurnEpoch = null)
    {
        double now = _clock();
        ulong? expectedEpoch = completedTurnEpoch.HasValue && completedTurnEpoch.Value >= 0
            ? (ulong)completedTurnEpoch.Value
            : null;
        lock (_gate)
        {
            if (_disposed)
                return;
            if (completedTurnEpoch.HasValue && completedTurnEpoch.Value > _lastClosedOrCompletedEpoch)
                _lastClosedOrCompletedEpoch = completedTurnEpoch.Value;
            else if (!completedTurnEpoch.HasValue && _plan.IsActive && (long)_plan.TurnEpoch > _lastClosedOrCompletedEpoch)
                _lastClosedOrCompletedEpoch = (long)_plan.TurnEpoch;
            _plan.Complete(executedExternalOrVisual, hadHardRefusal, now, expectedTurnEpoch: expectedEpoch);
            if (!_feed.IsEmpty)
                ScheduleDrainLocked();
        }
    }

    public IReadOnlyList<string> RetireAllWorkAndReset(bool clearCompletedAnchor = false, bool clearAmbient = false)
    {
        CancellationTokenSource? ctsToCancel;
        List<FinalRouteWaiter> waitersToCancel;
        var retired = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        lock (_gate)
        {
            foreach (string uid in _feed.UtteranceIds)
            {
                if (!string.IsNullOrEmpty(uid) && seen.Add(uid))
                    retired.Add(uid);
            }
            foreach (string uid in _plan.UtteranceIds)
            {
                if (!string.IsNullOrEmpty(uid) && seen.Add(uid))
                    retired.Add(uid);
            }

            _drainGeneration = unchecked(_drainGeneration + 1);
            _drainInFlight = false;
            _drainNeedsRepass = false;
            ctsToCancel = _activeDrainCts;
            _activeDrainCts = null;
            _activeDrainTask = Task.CompletedTask;
            _latestTriggerContext = null;
            _lastEvaluatedRouterState = null;
            _lastEvaluatedLiveSpeaker = null;
            _feed.Clear();
            _confirmOnlyReviewIdByUid.Clear();
            _plan.ClearGoal(clearCompletedAnchor: clearCompletedAnchor);
            if (clearAmbient)
                _ambientBuffer.Clear();
            waitersToCancel = new List<FinalRouteWaiter>(_pendingFinalWaiters);
            _pendingFinalWaiters.Clear();
        }

        if (ctsToCancel is not null)
        {
            try { ctsToCancel.Cancel(); } catch { }
        }
        for (int i = 0; i < waitersToCancel.Count; i++)
            waitersToCancel[i].Completion.TrySetResult(null);
        return retired;
    }

    /// <summary>
    /// Resets feed, plan, ambient buffer, bumps drain generation, and atomically detaches any blocked
    /// drain task so subsequent utterances immediately schedule a fresh drain on the new generation!
    /// </summary>
    public void Reset(bool clearCompletedAnchor = true)
    {
        _ = RetireAllWorkAndReset(clearCompletedAnchor: clearCompletedAnchor, clearAmbient: true);
    }

    private List<string>? CollectDisplacedConfirmOnlyUidsLocked()
    {
        if (_confirmOnlyReviewIdByUid.Count == 0)
            return null;
        HashSet<string>? live = _feed.IsEmpty ? null : new HashSet<string>(_feed.UtteranceIds, StringComparer.Ordinal);
        List<string>? displaced = null;
        foreach (string uid in _confirmOnlyReviewIdByUid.Keys)
        {
            if (live is null || !live.Contains(uid))
                (displaced ??= []).Add(uid);
        }
        if (displaced is not null)
        {
            foreach (string uid in displaced)
            {
                _confirmOnlyReviewIdByUid.Remove(uid);
                if (string.Equals(_latestTriggerContext?.TriggerUid, uid, StringComparison.Ordinal))
                    _latestTriggerContext = null;
            }
        }
        return displaced;
    }

    private bool PruneExpiredConfirmOnlySegmentsLocked(
        SingleTrackHostState hostState,
        ulong maxRevisionToPrune,
        out List<string>? prunedUids)
    {
        prunedUids = CollectDisplacedConfirmOnlyUidsLocked();
        if (_confirmOnlyReviewIdByUid.Count == 0)
            return false;
        HashSet<string>? expired = null;
        foreach (var (uid, entry) in _confirmOnlyReviewIdByUid)
        {
            // PR #196 R5 P1#5: Strictly bound pruning to entries ingested at or before maxRevisionToPrune
            // (which was captured BEFORE hostState!) so an older Running snapshot can NEVER prune a newer
            // Review's confirm-only cancel Final that arrived concurrently!
            if (entry.IngestedFeedRevision > maxRevisionToPrune)
                continue;
            if (hostState.State != VoiceRouterState.ConfirmPending || hostState.ActiveReviewId != entry.ReviewId)
                (expired ??= new HashSet<string>(StringComparer.Ordinal)).Add(uid);
        }
        if (expired is null)
            return false;
        prunedUids ??= new List<string>(expired.Count);
        foreach (string uid in expired)
        {
            _confirmOnlyReviewIdByUid.Remove(uid);
            prunedUids.Add(uid);
            if (string.Equals(_latestTriggerContext?.TriggerUid, uid, StringComparison.Ordinal))
                _latestTriggerContext = null;
        }
        _feed.ConsumeMatching(expired);
        return true;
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

    private List<FinalRouteWaiter> DetachWaitersUpToLocked(ulong evaluatedRevision)
    {
        var ready = new List<FinalRouteWaiter>();
        for (int i = _pendingFinalWaiters.Count - 1; i >= 0; i--)
        {
            if (_pendingFinalWaiters[i].TargetRevision <= evaluatedRevision)
            {
                ready.Add(_pendingFinalWaiters[i]);
                _pendingFinalWaiters.RemoveAt(i);
            }
        }
        ready.Reverse();
        return ready;
    }

    private static void ResolveWaiters(List<FinalRouteWaiter> waiters, Task<AgentTurnReport?>? turnTask)
    {
        if (waiters.Count == 0)
            return;
        for (int i = 0; i < waiters.Count; i++)
            waiters[i].Completion.TrySetResult(i == waiters.Count - 1 ? turnTask : null);
    }

    private async Task RunDrainLoopAsync(ulong startGeneration, CancellationTokenSource drainCts)
    {
        CancellationToken ct = drainCts.Token;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                // 1. Freeze feed revision BEFORE capturing host state so preHost ONLY prunes confirm-only
                //    entries already ingested before preHost was observed!
                ulong preCaptureFeedRevision;
                lock (_gate)
                {
                    if (_disposed || _drainGeneration != startGeneration)
                        return;
                    preCaptureFeedRevision = _feed.Revision;
                }

                SingleTrackHostState preHost = _host.CaptureState();
                if (preHost.IsMutedOrUnavailable)
                {
                    List<FinalRouteWaiter> mutedWaiters;
                    lock (_gate)
                    {
                        _feed.Clear();
                        _confirmOnlyReviewIdByUid.Clear();
                        mutedWaiters = new List<FinalRouteWaiter>(_pendingFinalWaiters);
                        _pendingFinalWaiters.Clear();
                    }
                    ResolveWaiters(mutedWaiters, null);
                    break;
                }

                string text;
                IReadOnlyList<string> uids;
                HashSet<long> snapshotSegmentKeys;
                bool speechConfirmed;
                ulong revision;
                ulong lastEvalRev;
                string activeGoal;
                string? activeUid;
                VoiceRouteTriggerContext? triggerCtx;
                VoiceRouterState? prevEvalState;
                LiveSpeakerHint? prevEvalSpeaker;
                bool suppressedByCompletedAnchor = false;
                bool feedEmptyAfterPrePrune = false;
                bool needFreshHostReSample = false;
                List<FinalRouteWaiter>? suppressedWaiters = null;
                List<string>? prePrunedConfirmUids = null;
                double now = _clock();

                lock (_gate)
                {
                    if (_disposed || _drainGeneration != startGeneration)
                        return;

                    _drainNeedsRepass = false;
                    _feed.PruneExpired(now);
                    _ = PruneExpiredConfirmOnlySegmentsLocked(preHost, preCaptureFeedRevision, out prePrunedConfirmUids);
                    if (_feed.IsEmpty)
                    {
                        suppressedWaiters = new List<FinalRouteWaiter>(_pendingFinalWaiters);
                        _pendingFinalWaiters.Clear();
                        feedEmptyAfterPrePrune = true;
                        text = string.Empty;
                        uids = [];
                        snapshotSegmentKeys = [];
                        speechConfirmed = false;
                        revision = 0;
                        lastEvalRev = 0;
                        activeGoal = string.Empty;
                        activeUid = null;
                        triggerCtx = null;
                        prevEvalState = null;
                        prevEvalSpeaker = null;
                    }
                    else if (_feed.Revision != preCaptureFeedRevision && _confirmOnlyReviewIdByUid.Count > 0)
                    {
                        // A confirm-only Final arrived concurrently after preCaptureFeedRevision; re-sample preHost!
                        needFreshHostReSample = true;
                        text = string.Empty;
                        uids = [];
                        snapshotSegmentKeys = [];
                        speechConfirmed = false;
                        revision = 0;
                        lastEvalRev = 0;
                        activeGoal = string.Empty;
                        activeUid = null;
                        triggerCtx = null;
                        prevEvalState = null;
                        prevEvalSpeaker = null;
                    }
                    else
                    {
                        revision = _feed.Revision;
                        lastEvalRev = _feed.LastEvaluatedRevision;
                        text = _feed.Text;
                        uids = _feed.UtteranceIds;
                        snapshotSegmentKeys = _feed.SnapshotSegmentKeys();
                        speechConfirmed = _feed.SpeechConfirmed;
                        triggerCtx = _latestTriggerContext;
                        activeUid = triggerCtx?.TriggerUid ?? _feed.ActiveUtteranceId ?? (uids.Count > 0 ? uids[^1] : null);
                        activeGoal = _plan.IsActive ? _plan.ActiveGoal : string.Empty;
                        prevEvalState = _lastEvaluatedRouterState;
                        prevEvalSpeaker = _lastEvaluatedLiveSpeaker;

                        if (preHost.State == VoiceRouterState.Idle &&
                            speechConfirmed &&
                            _plan.ShouldSuppressCompletedFinal(text, uids, now))
                        {
                            _ = _feed.ConsumeAll();
                            _confirmOnlyReviewIdByUid.Clear();
                            _latestTriggerContext = null;
                            suppressedWaiters = DetachWaitersUpToLocked(revision);
                            suppressedByCompletedAnchor = true;
                        }
                    }
                }

                if (prePrunedConfirmUids is { Count: > 0 })
                    _host.OnStaleTriggerDiscarded(prePrunedConfirmUids, null);

                if (feedEmptyAfterPrePrune)
                {
                    if (suppressedWaiters is { Count: > 0 })
                        ResolveWaiters(suppressedWaiters, null);
                    break;
                }

                if (needFreshHostReSample)
                    continue;

                if (suppressedByCompletedAnchor)
                {
                    await _host.OnCompletedFinalSuppressedAsync(text, uids, triggerCtx, ct).ConfigureAwait(false);
                    if (suppressedWaiters is not null)
                        ResolveWaiters(suppressedWaiters, null);
                    continue;
                }

                Dictionary<string, LiveSpeakerHint> CaptureSpeakersByUid(bool admissionActive, out LiveSpeakerHint aggregate)
                {
                    var map = new Dictionary<string, LiveSpeakerHint>(StringComparer.Ordinal);
                    if (!admissionActive)
                    {
                        aggregate = LiveSpeakerHint.Unknown;
                        return map;
                    }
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

                if (revision == lastEvalRev &&
                    !speechConfirmed &&
                    prevEvalState == preHost.State &&
                    prevEvalSpeaker == preSpeaker)
                {
                    break;
                }

                var routerInput = new VoiceRouterInput(text, preSpeaker);

                // 2. 0ms synchronous deterministic short-circuits (CAM++ Active Other->Chat / Overlap->Wait,
                //    ConfirmPending deterministic gate, and Off/Shadow router_disabled fallback) before ANY async RPC!
                //    PR #196: Zero voice-side 0ms local braking (no Stop/Redirect classes).
                VoiceRouterVerdict verdict;
                bool usedSyncFastPath = true;
                if (preHost.SpeakerAdmissionActive && preSpeaker == LiveSpeakerHint.Other)
                {
                    verdict = new VoiceRouterVerdict(
                        SemanticVoiceRouteDecision.Chat,
                        new Dictionary<SemanticVoiceRouteDecision, double>
                        {
                            [SemanticVoiceRouteDecision.Wait] = 0.0,
                            [SemanticVoiceRouteDecision.Chat] = 1.0,
                            [SemanticVoiceRouteDecision.Run] = 0.0
                        },
                        0.0,
                        ShortCircuitedReason: "speaker_other");
                }
                else if (preHost.SpeakerAdmissionActive && preSpeaker == LiveSpeakerHint.Overlap)
                {
                    verdict = new VoiceRouterVerdict(
                        SemanticVoiceRouteDecision.Wait,
                        new Dictionary<SemanticVoiceRouteDecision, double>
                        {
                            [SemanticVoiceRouteDecision.Wait] = 1.0,
                            [SemanticVoiceRouteDecision.Chat] = 0.0,
                            [SemanticVoiceRouteDecision.Run] = 0.0
                        },
                        0.0,
                        ShortCircuitedReason: "speaker_overlap");
                }
                else if (preHost.State == VoiceRouterState.ConfirmPending)
                {
                    verdict = CloudDecisionSidecar.DeterministicFallbackRoute(
                        routerInput,
                        preHost.State,
                        speechConfirmed,
                        reason: "confirm_pending_deterministic");
                }
                else if (!preHost.SemanticRouterActive)
                {
                    verdict = CloudDecisionSidecar.DeterministicFallbackRoute(
                        routerInput,
                        preHost.State,
                        speechConfirmed,
                        reason: "router_disabled");
                }
                else
                {
                    usedSyncFastPath = false;
                    try
                    {
                        verdict = await _router(routerInput, preHost.State, speechConfirmed, preHost.FrontmostApp, ct).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        return;
                    }
                    catch
                    {
                        verdict = CloudDecisionSidecar.DeterministicFallbackRoute(
                            routerInput,
                            preHost.State,
                            speechConfirmed,
                            reason: "router_exception");
                    }
                }

                if (ct.IsCancellationRequested)
                    return;

                // 3. Re-capture live host state & per-UID speaker hints AFTER router call!
                SingleTrackHostState postHost = usedSyncFastPath ? preHost : _host.CaptureState();
                if (postHost.IsMutedOrUnavailable)
                {
                    List<FinalRouteWaiter> mutedPostWaiters;
                    lock (_gate)
                    {
                        _feed.Clear();
                        _confirmOnlyReviewIdByUid.Clear();
                        mutedPostWaiters = new List<FinalRouteWaiter>(_pendingFinalWaiters);
                        _pendingFinalWaiters.Clear();
                    }
                    ResolveWaiters(mutedPostWaiters, null);
                    return;
                }

                Dictionary<string, LiveSpeakerHint> postSpeakersByUid = usedSyncFastPath
                    ? preSpeakersByUid
                    : CaptureSpeakersByUid(postHost.SpeakerAdmissionActive, out _);
                LiveSpeakerHint postSpeaker = usedSyncFastPath
                    ? preSpeaker
                    : ComputeAggregateSpeaker(activeUid, uids, postSpeakersByUid);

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

                // Post-await execution safety: if Active speaker admission reclassified ANY participating UID
                // to Other or Overlap during async routing, downgrade verdict so bystander/overlap speech NEVER executes!
                if (postHost.SpeakerAdmissionActive && postSpeaker == LiveSpeakerHint.Other)
                {
                    verdict = new VoiceRouterVerdict(
                        SemanticVoiceRouteDecision.Chat,
                        new Dictionary<SemanticVoiceRouteDecision, double>
                        {
                            [SemanticVoiceRouteDecision.Wait] = 0.0,
                            [SemanticVoiceRouteDecision.Chat] = 1.0,
                            [SemanticVoiceRouteDecision.Run] = 0.0
                        },
                        verdict.LatencyMs,
                        ShortCircuitedReason: "speaker_other_post_await");
                }
                else if (postHost.SpeakerAdmissionActive && postSpeaker == LiveSpeakerHint.Overlap)
                {
                    verdict = new VoiceRouterVerdict(
                        SemanticVoiceRouteDecision.Wait,
                        new Dictionary<SemanticVoiceRouteDecision, double>
                        {
                            [SemanticVoiceRouteDecision.Wait] = 1.0,
                            [SemanticVoiceRouteDecision.Chat] = 0.0,
                            [SemanticVoiceRouteDecision.Run] = 0.0
                        },
                        verdict.LatencyMs,
                        ShortCircuitedReason: "speaker_overlap_post_await");
                }

                // 4. Unconditional epoch, state, & review staleness guards across ALL 3 verdicts!
                if (postHost.TurnEpoch != preHost.TurnEpoch || postHost.State != preHost.State)
                    continue;

                if (preHost.State == VoiceRouterState.ConfirmPending &&
                    postHost.ActiveReviewId != preHost.ActiveReviewId)
                {
                    continue;
                }

                // 5. Single atomic _gate critical section verifying _feed.Revision, frozen PreflightTurnEpoch,
                //    AcceptingFollowUp closing window, AND committing state!
                bool staleRevision = false;
                bool recheckCompletedTurn = false;
                bool staleFrozenEpoch = false;
                bool deferredForClosingTurn = false;
                bool shouldReturn = false;
                bool releaseConfirmedWaitHolds = false;
                bool reDrainAfterAction = false;
                TranscriptFeed.ConsumedSnapshot consumed = default;
                List<FinalRouteWaiter> settledWaiters = [];
                bool runConfirmPending = false;
                bool runFromIdle = false;
                bool transactionalIdleRun = false;
                bool inFlightGoalChanged = false;
                bool inFlightGoalDirty = false;
                string inFlightGoalText = string.Empty;
                bool inFlightGoalConfirmed = false;
                IReadOnlyList<string> inFlightGoalUids = [];
                IReadOnlyList<string> consumedInFlightUids = [];
                bool dispatchChat = false;
                List<string>? postPrunedConfirmUids = null;

                lock (_gate)
                {
                    if (_disposed || _drainGeneration != startGeneration)
                        return;

                    // Reject stale Final whose frozen PreflightTurnEpoch no longer matches postHost.TurnEpoch
                    // BEFORE consuming or mutating Turn B's _plan (preserving exact same-UID unconfirmed partial confirmation!).
                    bool isSameUidUnconfirmedConfirm =
                        _plan.IsActive &&
                        !_plan.SpeechConfirmed &&
                        _plan.TurnEpoch == (ulong)Math.Max(0, postHost.TurnEpoch) &&
                        !string.IsNullOrEmpty(activeUid) &&
                        _plan.UtteranceIds.Contains(activeUid, StringComparer.Ordinal);
                    bool confirmOnlyPruned = PruneExpiredConfirmOnlySegmentsLocked(postHost, revision, out postPrunedConfirmUids);
                    bool confirmOnlyExpired =
                        triggerCtx?.ConfirmOnlyReviewId is { } confirmOnlyId &&
                        (postHost.State != VoiceRouterState.ConfirmPending || postHost.ActiveReviewId != confirmOnlyId);
                    if (confirmOnlyPruned)
                    {
                        if (_feed.IsEmpty)
                        {
                            settledWaiters = DetachWaitersUpToLocked(revision);
                            staleFrozenEpoch = true;
                        }
                        else
                        {
                            staleRevision = true;
                        }
                    }
                    else if (confirmOnlyExpired ||
                        (triggerCtx?.PreflightTurnEpoch is { } frozenEp &&
                         postHost.TurnEpoch != frozenEp &&
                         !isSameUidUnconfirmedConfirm))
                    {
                        _feed.ConsumeMatchingKeys(snapshotSegmentKeys, new HashSet<string>(uids, StringComparer.Ordinal));
                        for (int i = 0; i < uids.Count; i++)
                            _confirmOnlyReviewIdByUid.Remove(uids[i]);
                        if (_feed.IsEmpty)
                            _latestTriggerContext = null;
                        settledWaiters = DetachWaitersUpToLocked(revision);
                        staleFrozenEpoch = true;
                    }
                    else if (_feed.Revision != revision)
                    {
                        staleRevision = true;
                    }
                    else
                    {
                        _lastEvaluatedRouterState = postHost.State;
                        _lastEvaluatedLiveSpeaker = postSpeaker;
                        switch (verdict.Decision)
                        {
                            case SemanticVoiceRouteDecision.Wait:
                                _feed.MarkEvaluated(revision);
                                settledWaiters = DetachWaitersUpToLocked(revision);
                                releaseConfirmedWaitHolds = speechConfirmed;
                                shouldReturn = !_drainNeedsRepass && _feed.Revision == revision;
                                break;

                            case SemanticVoiceRouteDecision.Chat:
                                consumed = _feed.ConsumeAll();
                                _confirmOnlyReviewIdByUid.Clear();
                                _latestTriggerContext = null;
                                settledWaiters = DetachWaitersUpToLocked(revision);
                                if (postHost.SpeakerAdmissionActive && !string.IsNullOrEmpty(consumed.Text))
                                {
                                    string? ambientUid = consumed.UtteranceIds.Count > 0 ? consumed.UtteranceIds[^1] : null;
                                    _ambientBuffer.Append(consumed.Text, postSpeaker, _clock(), ambientUid);
                                }
                                dispatchChat = true;
                                break;

                            case SemanticVoiceRouteDecision.Run:
                                if (postHost.State == VoiceRouterState.ConfirmPending)
                                {
                                    if (!speechConfirmed)
                                    {
                                        _feed.MarkEvaluated(revision);
                                        settledWaiters = DetachWaitersUpToLocked(revision);
                                        shouldReturn = !_drainNeedsRepass && _feed.Revision == revision;
                                    }
                                    else
                                    {
                                        consumed = _feed.ConsumeAll();
                                        _confirmOnlyReviewIdByUid.Clear();
                                        _latestTriggerContext = null;
                                        settledWaiters = DetachWaitersUpToLocked(revision);
                                        runConfirmPending = true;
                                    }
                                }
                                else if (postHost.State == VoiceRouterState.Running)
                                {
                                    ulong liveEpochU = (ulong)Math.Max(0, postHost.TurnEpoch);
                                    bool planCompletedOrAdvanced =
                                        (_plan.IsActive && _plan.TurnEpoch != liveEpochU) ||
                                        (!_plan.IsActive && postHost.TurnEpoch <= _lastClosedOrCompletedEpoch);
                                    if (planCompletedOrAdvanced)
                                    {
                                        recheckCompletedTurn = true;
                                    }
                                    else if (!postHost.AcceptingFollowUp || _plan.IsFollowUpClosedForEpoch(liveEpochU))
                                    {
                                        _feed.MarkEvaluated(revision);
                                        deferredForClosingTurn = true;
                                        shouldReturn = true;
                                    }
                                    else
                                    {
                                        consumed = _feed.ConsumeAll();
                                        _confirmOnlyReviewIdByUid.Clear();
                                        _latestTriggerContext = null;
                                        settledWaiters = DetachWaitersUpToLocked(revision);
                                        long? triggerVoiceGen = triggerCtx is { VoiceGeneration: > 0 } ? triggerCtx.VoiceGeneration : null;
                                        if (!_plan.IsActive)
                                        {
                                            _plan.Begin(consumed.Text, liveEpochU, consumed.SpeechConfirmed, consumed.UtteranceIds, consumed.Segments, triggerVoiceGen);
                                            inFlightGoalChanged = true;
                                        }
                                        else
                                        {
                                            inFlightGoalChanged = _plan.ApplyInFlightRun(consumed.Text, consumed.SpeechConfirmed, consumed.UtteranceIds, consumed.Segments, triggerVoiceGen);
                                        }
                                        inFlightGoalText = _plan.ActiveGoal;
                                        inFlightGoalConfirmed = _plan.SpeechConfirmed;
                                        inFlightGoalDirty = _plan.IsDirty;
                                        inFlightGoalUids = _plan.UtteranceIds;
                                        consumedInFlightUids = consumed.UtteranceIds;
                                    }
                                }
                                else
                                {
                                    if (!speechConfirmed && postHost.IsTextComposing)
                                    {
                                        _feed.MarkEvaluated(revision);
                                        settledWaiters = DetachWaitersUpToLocked(revision);
                                        shouldReturn = !_drainNeedsRepass && _feed.Revision == revision;
                                    }
                                    else if (_host.UsesTransactionalIdleAdoption)
                                    {
                                        consumed = _feed.PeekAllSnapshot();
                                        runFromIdle = true;
                                        transactionalIdleRun = true;
                                    }
                                    else
                                    {
                                        consumed = _feed.ConsumeAll();
                                        _confirmOnlyReviewIdByUid.Clear();
                                        _latestTriggerContext = null;
                                        settledWaiters = DetachWaitersUpToLocked(revision);
                                        _plan.Begin(consumed.Text, (ulong)Math.Max(0, postHost.TurnEpoch + 1), consumed.SpeechConfirmed, consumed.UtteranceIds, consumed.Segments);
                                        runFromIdle = true;
                                    }
                                }
                                break;
                        }
                    }
                }

                if (postPrunedConfirmUids is { Count: > 0 })
                    _host.OnStaleTriggerDiscarded(postPrunedConfirmUids, null);

                if (staleFrozenEpoch)
                {
                    if (postPrunedConfirmUids is null)
                        _host.OnStaleTriggerDiscarded(uids, triggerCtx);
                    ResolveWaiters(settledWaiters, null);
                    continue;
                }

                if (recheckCompletedTurn)
                {
                    SingleTrackHostState freshHost = _host.CaptureState();
                    if (freshHost.State != VoiceRouterState.Running || freshHost.TurnEpoch != postHost.TurnEpoch)
                        continue;
                    return;
                }

                if (staleRevision)
                    continue;

                if (deferredForClosingTurn)
                    return;

                // Privacy-gated telemetry logged strictly AFTER snapshot validation and multi-UID speaker recheck!
                bool allowTelemetryPreview = _telemetry.KeepText && !speakerChangedOrBystander;
                var telemetryInput = routerInput with { LiveSpeaker = postSpeaker };
                _telemetry.RecordEvent(
                    "voice.router_decision",
                    0,
                    VoiceTelemetryPrivacy.BuildRouterDecisionFields(
                        telemetryInput, postHost.State, speechConfirmed, verdict, allowTelemetryPreview, activeUid, postHost.TurnEpoch));

                if (shouldReturn)
                {
                    if (releaseConfirmedWaitHolds)
                        await _host.OnConfirmedWaitHoldReleaseAsync(uids, triggerCtx, ct).ConfigureAwait(false);
                    ResolveWaiters(settledWaiters, null);
                    return;
                }

                // 6. Execute host effects strictly OUTSIDE _gate, settling Final waiters immediately on adoption!
                Task<AgentTurnReport?>? adoptedTurnTask = null;
                if (dispatchChat)
                {
                    await _host.OnAmbientConsumedAsync(consumed.Text, postSpeaker, consumed.SpeechConfirmed, triggerCtx, ct).ConfigureAwait(false);
                }
                else if (runConfirmPending)
                {
                    if (postHost.ActiveReviewId is { } activeRevId && consumed.SpeechConfirmed)
                    {
                        ActionReviewVoiceMatch reviewMatch = ActionReviewVoiceMatcher.EvaluateFinalTranscript(consumed.Text);
                        string? singleUid = consumed.UtteranceIds.Count == 1 ? consumed.UtteranceIds[0] : null;
                        bool onsetMatches = !string.IsNullOrEmpty(singleUid) &&
                                            string.Equals(singleUid, postHost.ReviewOnsetUtteranceId, StringComparison.Ordinal) &&
                                            triggerCtx?.OnsetReviewId == activeRevId;
                        if (onsetMatches)
                        {
                            adoptedTurnTask = await _host.OnConfirmPendingVoiceRunAsync(
                                consumed.Text,
                                consumed.UtteranceIds,
                                consumed.Segments,
                                preHost.TurnEpoch,
                                activeRevId,
                                reviewMatch,
                                triggerCtx,
                                ct).ConfigureAwait(false);
                        }
                        else
                        {
                            if (reviewMatch.Kind == ActionReviewVoiceOutcomeKind.Cancel)
                            {
                                _telemetry.RecordEvent("action_review.voice_cancel_rejected_onset_mismatch", 0, new Dictionary<string, object?>
                                {
                                    ["review_id"] = activeRevId.ToString(),
                                    ["onset_review_id"] = triggerCtx?.OnsetReviewId?.ToString() ?? "none"
                                });
                            }
                            _host.OnStaleTriggerDiscarded(consumed.UtteranceIds, triggerCtx);
                        }
                    }
                    else
                    {
                        _host.OnStaleTriggerDiscarded(consumed.UtteranceIds, triggerCtx);
                    }
                }
                else if (runFromIdle)
                {
                    adoptedTurnTask = await _host.StartRunFromIdleAsync(
                        consumed.Text, consumed.UtteranceIds, consumed.Segments, consumed.SpeechConfirmed, preHost.TurnEpoch, triggerCtx, ct).ConfigureAwait(false);
                    if (transactionalIdleRun)
                    {
                        lock (_gate)
                        {
                            if (!_disposed && _drainGeneration == startGeneration)
                            {
                                if (adoptedTurnTask is not null || consumed.SpeechConfirmed)
                                {
                                    _feed.ConsumeAdoptedSnapshot(revision, snapshotSegmentKeys, consumed.Segments);
                                    for (int i = 0; i < consumed.UtteranceIds.Count; i++)
                                        _confirmOnlyReviewIdByUid.Remove(consumed.UtteranceIds[i]);
                                    if (_feed.IsEmpty)
                                        _latestTriggerContext = null;
                                    settledWaiters = DetachWaitersUpToLocked(revision);
                                    reDrainAfterAction = !_feed.IsEmpty;
                                }
                                else
                                {
                                    _feed.MarkEvaluated(revision);
                                    settledWaiters = DetachWaitersUpToLocked(revision);
                                }
                            }
                        }
                    }
                }
                else if (inFlightGoalChanged || inFlightGoalConfirmed)
                {
                    _host.OnInFlightGoalUpdated(postHost.TurnEpoch, inFlightGoalText, inFlightGoalConfirmed, inFlightGoalDirty, consumedInFlightUids.Count > 0 ? consumedInFlightUids : inFlightGoalUids, triggerCtx);
                }

                ResolveWaiters(settledWaiters, adoptedTurnTask);

                if (reDrainAfterAction)
                    continue;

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
            List<FinalRouteWaiter>? orphanedWaiters = null;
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
                    else if (_pendingFinalWaiters.Count > 0 && _feed.IsEmpty)
                    {
                        orphanedWaiters = new List<FinalRouteWaiter>(_pendingFinalWaiters);
                        _pendingFinalWaiters.Clear();
                    }
                }
            }
            if (orphanedWaiters is not null)
                ResolveWaiters(orphanedWaiters, null);
            try { drainCts.Dispose(); } catch { }
        }
    }

    private static LiveSpeakerHint ComputeAggregateSpeaker(
        string? activeUid,
        IReadOnlyList<string> uids,
        Dictionary<string, LiveSpeakerHint> speakersByUid)
    {
        LiveSpeakerHint primary = !string.IsNullOrEmpty(activeUid) && speakersByUid.TryGetValue(activeUid, out var h0)
            ? h0
            : LiveSpeakerHint.Unknown;
        for (int i = 0; i < uids.Count; i++)
        {
            if (speakersByUid.TryGetValue(uids[i], out var h))
            {
                if (h == LiveSpeakerHint.Other)
                    primary = LiveSpeakerHint.Other;
                else if (primary != LiveSpeakerHint.Other && h == LiveSpeakerHint.Overlap)
                    primary = LiveSpeakerHint.Overlap;
            }
        }
        return primary;
    }

    public void Dispose()
    {
        CancellationTokenSource? drainCtsToCancel;
        List<FinalRouteWaiter> waitersToCancel;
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
            _activeDrainTask = Task.CompletedTask;
            _latestTriggerContext = null;
            _feed.Clear();
            _confirmOnlyReviewIdByUid.Clear();
            _plan.ClearGoal(clearCompletedAnchor: true);
            _ambientBuffer.Clear();
            waitersToCancel = new List<FinalRouteWaiter>(_pendingFinalWaiters);
            _pendingFinalWaiters.Clear();
        }
        for (int i = 0; i < waitersToCancel.Count; i++)
            waitersToCancel[i].Completion.TrySetResult(null);
        if (drainCtsToCancel is not null)
        {
            try { drainCtsToCancel.Cancel(); } catch { }
        }
        try { _disposeCts.Cancel(); } catch { }
    }

    private static double DefaultMonotonicSeconds() =>
        (double)Stopwatch.GetTimestamp() / Stopwatch.Frequency;
}
