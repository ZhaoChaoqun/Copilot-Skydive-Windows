namespace Skydive.Core;

public sealed partial class AgentSession
{
    private sealed record PendingVoiceAdmissionContext(
        string? UtteranceId,
        SpeakerMatchResult? Match,
        VoiceInteractionMode Mode,
        long AdmissionEpoch);

    internal readonly record struct VoiceAdmissionEvaluationOutcome(
        bool ShouldProceed,
        VoiceAdmissionDecision Decision,
        string? UtteranceId,
        bool BrakeOnly);

    private readonly SpeakerEmbeddingEngine _speakerEmbeddingEngine;
    private readonly SpeakerProfileStore _speakerProfileStore;
    private readonly VoiceAdmissionPolicy _voiceAdmissionPolicy;
    private readonly RecentAmbientBuffer _recentAmbientBuffer;
    private readonly VoiceSpeakerAudioTap _speakerAudioTap;
    private readonly DualRailDiarizationClient _dualRailClient;
    private readonly ActiveCallHintDetector _activeCallHintDetector;
    private readonly bool _ownsSpeakerTap;
    private readonly bool _ownsDualRailClient;

    private readonly object _voiceAdmissionGate = new();
    private readonly Dictionary<string, PendingVoiceAdmissionContext> _pendingVoiceAdmissionByUid = new(StringComparer.Ordinal);
    private readonly Queue<string> _pendingVoiceAdmissionUidOrder = new();
    private readonly HashSet<string> _claimedVoiceAdmissionUids = new(StringComparer.Ordinal);
    private readonly Queue<string> _claimedVoiceAdmissionUidOrder = new();
    private PendingVoiceAdmissionContext? _pendingAnonymousVoiceAdmission;
    private Task<bool>? _inFlightClearProfilesTask;
    private long _voiceAdmissionEpoch;
    private CancellationTokenSource _admissionEpochCts = new();
    private int _enrollmentPausedForClear;
    private VoiceInteractionMode _voiceInteractionMode;
    private int _speakerAdmissionModeRaw = (int)SpeakerAdmissionRuntimeMode.Shadow;

    public SpeakerEmbeddingEngine SpeakerEmbeddingEngine => _speakerEmbeddingEngine;
    public SpeakerProfileStore SpeakerProfileStore => _speakerProfileStore;
    public VoiceAdmissionPolicy VoiceAdmissionPolicy => _voiceAdmissionPolicy;
    public RecentAmbientBuffer RecentAmbientBuffer => _recentAmbientBuffer;
    public VoiceSpeakerAudioTap SpeakerAudioTap => _speakerAudioTap;
    public DualRailDiarizationClient DualRailDiarizationClient => _dualRailClient;
    public ActiveCallHintDetector ActiveCallHintDetector => _activeCallHintDetector;

    internal Func<string?, string, SpeakerMatchResult?>? SpeakerMatchOverrideForTesting { get; set; }

    public VoiceInteractionMode VoiceInteractionMode
    {
        get { lock (_voiceStateGate) return _voiceInteractionMode; }
    }

    public SpeakerAdmissionRuntimeMode SpeakerAdmissionMode
    {
        get => (SpeakerAdmissionRuntimeMode)Volatile.Read(ref _speakerAdmissionModeRaw);
        set => Volatile.Write(ref _speakerAdmissionModeRaw, (int)value);
    }

    internal bool IsActiveSpeakerAdmissionEnabled =>
        Volatile.Read(ref _speakerAdmissionModeRaw) == (int)SpeakerAdmissionRuntimeMode.Active;

    private long AdvanceVoiceAdmissionEpoch(out CancellationTokenSource previousCts)
    {
        lock (_voiceAdmissionGate)
        {
            long next = ++_voiceAdmissionEpoch;
            previousCts = _admissionEpochCts;
            _admissionEpochCts = new CancellationTokenSource();
            _pendingVoiceAdmissionByUid.Clear();
            _pendingVoiceAdmissionUidOrder.Clear();
            _claimedVoiceAdmissionUids.Clear();
            _claimedVoiceAdmissionUidOrder.Clear();
            _pendingAnonymousVoiceAdmission = null;
            return next;
        }
    }

    /// <summary>
    /// Atomically claims <paramref name="utteranceId"/> for exactly-once voice admission evaluation
    /// within the active admission epoch so concurrent duplicate Finals can never double-fire side effects.
    /// </summary>
    internal bool TryClaimUtteranceForVoiceAdmission(string? utteranceId)
    {
        if (string.IsNullOrEmpty(utteranceId))
            return true;
        lock (_voiceAdmissionGate)
        {
            if (!_claimedVoiceAdmissionUids.Add(utteranceId))
                return false;
            _claimedVoiceAdmissionUidOrder.Enqueue(utteranceId);
            while (_claimedVoiceAdmissionUidOrder.Count > 64)
            {
                string evicted = _claimedVoiceAdmissionUidOrder.Dequeue();
                _claimedVoiceAdmissionUids.Remove(evicted);
            }
            return true;
        }
    }

    private (long Epoch, CancellationToken Token) CaptureVoiceAdmissionEpoch()
    {
        lock (_voiceAdmissionGate)
            return (_voiceAdmissionEpoch, _admissionEpochCts.Token);
    }

    private void ClearPendingVoiceAdmissionForUid(string? utteranceId)
    {
        lock (_voiceAdmissionGate)
        {
            if (string.IsNullOrEmpty(utteranceId))
                _pendingAnonymousVoiceAdmission = null;
            else
                _pendingVoiceAdmissionByUid.Remove(utteranceId);
        }
    }

    /// <summary>
    /// Updates runtime <see cref="VoiceInteractionMode"/>, keeping legacy <c>_options.PushToTalkEnabled</c>
    /// synchronized and revoking volatile ambient &amp; pending admission epoch state.
    /// </summary>
    public void SetVoiceInteractionMode(VoiceInteractionMode mode)
    {
        bool changed;
        lock (_voiceStateGate)
        {
            changed = _voiceInteractionMode != mode;
            _voiceInteractionMode = mode;
            _options.VoiceInteractionMode = mode;
            _options.PushToTalkEnabled = mode == VoiceInteractionMode.PushToTalk;
        }

        _recentAmbientBuffer.Clear();
        _ = AdvanceVoiceAdmissionEpoch(out CancellationTokenSource prevCts);
        TryCancel(prevCts);
        _dualRailClient.CancelActiveTurn();

        if (changed)
        {
            _telemetry.RecordEvent("voice.interaction_mode_changed", Snapshot.TurnId, new Dictionary<string, object?>
            {
                ["mode"] = mode.ToWireValue()
            });
        }
    }

    /// <summary>
    /// Revokes the active admission epoch and wipes volatile RAM-only ambient buffer, pending admission
    /// contexts, in-flight audio tap state, and active Dual-Rail uploads.
    /// </summary>
    internal void ResetVoiceAdmissionState(bool resetSessionClusters)
    {
        _recentAmbientBuffer.Clear();
        _ = AdvanceVoiceAdmissionEpoch(out CancellationTokenSource prevCts);
        TryCancel(prevCts);
        if (resetSessionClusters)
            _speakerProfileStore.ResetSessionClusters();
        _speakerAudioTap.Reset();
        _dualRailClient.CancelActiveTurn();
    }

    /// <summary>
    /// Single-flight off-UI-thread wipe of persisted local Owner voiceprints (macOS PR #139):
    /// concurrent calls await the same in-flight clear task (never misreporting busy as permission failure),
    /// synchronously advance <c>_voiceAdmissionEpoch</c>, pause auto-enrollment, wipe ambient/tap/Dual-Rail,
    /// and await atomic disk deletion via <see cref="SpeakerProfileStore.ClearAllProfilesAsync"/>.
    /// </summary>
    public Task<bool> ClearSpeakerProfilesAsync(CancellationToken ct = default)
    {
        Task<bool> sharedTask;
        lock (_voiceAdmissionGate)
        {
            if (_inFlightClearProfilesTask is { IsCompleted: false } existing)
            {
                sharedTask = existing;
            }
            else
            {
                sharedTask = RunClearSpeakerProfilesCoreAsync();
                _inFlightClearProfilesTask = sharedTask;
            }
        }
        return ct.CanBeCanceled ? sharedTask.WaitAsync(ct) : sharedTask;
    }

    private async Task<bool> RunClearSpeakerProfilesCoreAsync()
    {
        Interlocked.Increment(ref _enrollmentPausedForClear);
        try
        {
            ResetVoiceAdmissionState(resetSessionClusters: false);
            bool cleared = await _speakerProfileStore.ClearAllProfilesAsync(CancellationToken.None).ConfigureAwait(false);
            _telemetry.RecordEvent("voice.speaker_profiles_cleared", Snapshot.TurnId, new Dictionary<string, object?>
            {
                ["ok"] = cleared
            });

            if (cleared)
                ResetVoiceAdmissionState(resetSessionClusters: true);

            return cleared;
        }
        finally
        {
            Interlocked.Decrement(ref _enrollmentPausedForClear);
            lock (_voiceAdmissionGate)
            {
                if (_inFlightClearProfilesTask is { IsCompleted: true })
                    _inFlightClearProfilesTask = null;
            }
        }
    }

    /// <summary>
    /// Evaluates Soft-Tag-Only voice admission &amp; addressee gating once for a validated, claimed Final transcript
    /// BEFORE any executable, buffering, speculative, or memory side effect (macOS PR #139).
    /// </summary>
    internal async Task<VoiceAdmissionEvaluationOutcome> EvaluateVoiceAdmissionForFinalAsync(
        string finalPrompt,
        SpeechUtteranceMetrics? utteranceMetrics,
        string? utteranceId,
        bool isPushToTalkHeld,
        Func<bool> entryStillValid,
        CancellationToken ct = default)
    {
        SpeakerAdmissionRuntimeMode admissionMode = SpeakerAdmissionMode;
        VoiceInteractionMode interactionMode;
        lock (_voiceStateGate)
            interactionMode = _voiceInteractionMode;

        if (admissionMode == SpeakerAdmissionRuntimeMode.Off)
        {
            ClearPendingVoiceAdmissionForUid(utteranceId);
            return new VoiceAdmissionEvaluationOutcome(true, VoiceAdmissionDecision.Admit(), utteranceId, BrakeOnly: false);
        }

        (long capturedAdmissionEpoch, CancellationToken epochToken) = CaptureVoiceAdmissionEpoch();
        bool pureUrgentBrake = VoiceAdmissionPolicy.IsUrgentBrakePhrase(finalPrompt);

        VoiceSpeakerUtteranceEvaluation? tapEvaluation = _speakerAudioTap.LatestEvaluation(utteranceId);
        if (tapEvaluation is null && !pureUrgentBrake && !string.IsNullOrEmpty(utteranceId) && SpeakerMatchOverrideForTesting is null)
        {
            tapEvaluation = await _speakerAudioTap.GetEvaluationAsync(utteranceId, maxWaitMs: 40.0, ct).ConfigureAwait(false);
        }

        // Re-check validity and admission epoch after bounded async wait before producing any side effect!
        if (!entryStillValid() || Volatile.Read(ref _voiceAdmissionEpoch) != capturedAdmissionEpoch)
            return new VoiceAdmissionEvaluationOutcome(false, VoiceAdmissionDecision.IgnoreAmbient(null), utteranceId, BrakeOnly: false);

        SpeakerMatchResult? match = SpeakerMatchOverrideForTesting?.Invoke(utteranceId, finalPrompt)
            ?? tapEvaluation?.Match;
        double nowMono = _monotonicNowProvider();
        IReadOnlyList<AmbientUtteranceEntry> activeAmbient = _recentAmbientBuffer.GetActiveEntries(nowMono);

        VoiceAdmissionDecision decision = _voiceAdmissionPolicy.EvaluateAddressee(
            transcript: finalPrompt,
            match: match,
            recentAmbient: activeAmbient,
            mode: interactionMode,
            hasActiveTurn: HasActiveTurn || IsPromotingSpeculative,
            nowMonotonicSeconds: nowMono,
            isPushToTalkActive: isPushToTalkHeld,
            includeTier2Header: false);

        int effectiveVoicedMs = match?.VoicedMs ?? (int)Math.Round(utteranceMetrics?.SpeechDurationMs ?? 0.0);
        double roundedSim = Math.Round((double)(match?.Similarity ?? 0.0f), 3);

        // Strictly numeric/enum privacy-safe telemetry: ZERO raw PCM audio, ZERO non-owner transcript text.
        var shadowFields = new Dictionary<string, object?>(11, StringComparer.Ordinal)
        {
            ["speaker"] = match?.SpeakerLabel.DisplayTag ?? "unknown",
            ["sim"] = roundedSim,
            ["conf"] = (match?.Confidence ?? SpeakerMatchConfidence.Low).ToWireValue(),
            ["voiced_ms"] = effectiveVoicedMs,
            ["device_bucket"] = (match?.DeviceBucket ?? AudioDeviceBucket.Unknown).BucketKey,
            ["proximity"] = (match?.Proximity.Proximity ?? AcousticProximityBand.Unknown).ToWireValue(),
            ["overlap"] = match?.OverlapDetected ?? false,
            ["mode"] = interactionMode.ToWireValue(),
            ["admission_mode"] = admissionMode.ToWireValue(),
            ["decision"] = decision.TelemetryDecisionName
        };
        if (!string.IsNullOrEmpty(utteranceId))
            shadowFields["utterance_id"] = utteranceId;
        _telemetry.RecordEvent("voice.speaker_shadow", Snapshot.TurnId, shadowFields);

        // Shadow mode is strictly observation-only: never drops utterances, never injects Tier-2 headers,
        // never buffers ambient chatter, and never silently writes biometric voiceprint files.
        if (admissionMode == SpeakerAdmissionRuntimeMode.Shadow)
        {
            ClearPendingVoiceAdmissionForUid(utteranceId);
            return new VoiceAdmissionEvaluationOutcome(true, decision, utteranceId, BrakeOnly: false);
        }

        // Active mode: wake-confirmed silent Owner auto-enrollment fenced by audio-onset profileGeneration,
        // revocable _voiceAdmissionEpoch, single-route completeness, and non-paused clear state.
        if (decision.ShouldExecute &&
            Volatile.Read(ref _enrollmentPausedForClear) == 0 &&
            tapEvaluation is { IsCrossRouteOrIncomplete: false, Analysis: { } analysis })
        {
            bool isNonOwnerLabel = tapEvaluation.Match.SpeakerLabel.Kind == SpeakerLabelKind.Other;
            bool isWakeConfirmed = !isNonOwnerLabel && VoiceAdmissionPolicy.ContainsWakeWord(finalPrompt);
            if (isWakeConfirmed)
            {
                SpeakerProfileStore store = _speakerProfileStore;
                ulong onsetGen = tapEvaluation.ProfileGenerationAtOnset;
                AudioDeviceBucket bucket = tapEvaluation.Match.DeviceBucket;
                double snrDb = tapEvaluation.Match.Proximity.SnrDb;
                _ = Task.Run(() =>
                {
                    if (Volatile.Read(ref _enrollmentPausedForClear) != 0 ||
                        Volatile.Read(ref _voiceAdmissionEpoch) != capturedAdmissionEpoch)
                    {
                        return;
                    }
                    _ = store.RecordAutoEnrollmentCandidate(
                        analysis: analysis,
                        deviceBucket: bucket,
                        snrDb: snrDb,
                        isWakeConfirmed: true,
                        expectedGeneration: onsetGen);
                });
            }
        }

        // Opt-in selective Dual-Rail cloud diarization — strictly non-blocking, epoch-fenced, and immediately
        // revoked if ClearSpeakerProfiles / StopVoice / Mute / ModeSwitch runs before Task.Run starts!
        if (_dualRailClient.Configuration.Enabled &&
            !epochToken.IsCancellationRequested &&
            _speakerAudioTap.ConsumeRetainedPcm(utteranceId) is { Length: > 0 } pcmData)
        {
            bool isUrgentBrake = decision.Kind == VoiceAdmissionDecisionKind.BrakeBypass ||
                                 VoiceAdmissionPolicy.HasUrgentBrakePrefix(finalPrompt);
            bool overlapDetected = match?.OverlapDetected ?? false;
            if (DualRailTriggerPolicy.ShouldTrigger(
                    enabled: true,
                    isDegradedForSession: _dualRailClient.IsDegradedForSession,
                    mode: interactionMode,
                    voicedMs: effectiveVoicedMs,
                    localOverlapDetected: overlapDetected,
                    isUrgentBrake: isUrgentBrake))
            {
                DualRailDiarizationClient client = _dualRailClient;
                _ = Task.Run(async () =>
                {
                    if (epochToken.IsCancellationRequested ||
                        Volatile.Read(ref _voiceAdmissionEpoch) != capturedAdmissionEpoch)
                    {
                        return;
                    }
                    await client.DiarizeIfTriggeredAsync(
                        pcmData,
                        VoiceSpeakerAudioTap.SampleRate24k,
                        interactionMode,
                        effectiveVoicedMs,
                        overlapDetected,
                        isUrgentBrake,
                        epochToken).ConfigureAwait(false);
                });
            }
        }

        if (!decision.ShouldExecute)
        {
            // Compound brake phrase from a suppressed speaker (e.g. high-conf other_1 saying "别发，改给玉林"):
            // honor the urgent brake-only safety stop without admitting or executing the replacement target!
            bool brakeOnly = VoiceAdmissionPolicy.HasUrgentBrakePrefix(finalPrompt);
            if (!brakeOnly && decision.AmbientEntry is { } entry &&
                Volatile.Read(ref _voiceAdmissionEpoch) == capturedAdmissionEpoch)
            {
                _recentAmbientBuffer.Append(entry, nowMono);
            }
            ClearPendingVoiceAdmissionForUid(utteranceId);
            return new VoiceAdmissionEvaluationOutcome(false, decision, utteranceId, BrakeOnly: brakeOnly);
        }

        if (decision.Kind == VoiceAdmissionDecisionKind.BrakeBypass)
        {
            ClearPendingVoiceAdmissionForUid(utteranceId);
        }
        else
        {
            var ctx = new PendingVoiceAdmissionContext(utteranceId, match, interactionMode, capturedAdmissionEpoch);
            lock (_voiceAdmissionGate)
            {
                if (_voiceAdmissionEpoch == capturedAdmissionEpoch)
                {
                    if (string.IsNullOrEmpty(utteranceId))
                    {
                        _pendingAnonymousVoiceAdmission = ctx;
                    }
                    else
                    {
                        if (!_pendingVoiceAdmissionByUid.ContainsKey(utteranceId))
                        {
                            _pendingVoiceAdmissionUidOrder.Enqueue(utteranceId);
                            while (_pendingVoiceAdmissionUidOrder.Count > 16)
                            {
                                string evicted = _pendingVoiceAdmissionUidOrder.Dequeue();
                                _pendingVoiceAdmissionByUid.Remove(evicted);
                            }
                        }
                        _pendingVoiceAdmissionByUid[utteranceId] = ctx;
                    }
                }
            }
        }
        return new VoiceAdmissionEvaluationOutcome(true, decision, utteranceId, BrakeOnly: false);
    }

    /// <summary>
    /// Renders the Tier-2 <c>[Voice admission]</c> line bound strictly to <paramref name="utteranceId"/> and
    /// returns a live-pruning, epoch-revoked ephemeral provider for <c>[Recent ambient]</c> so ambient chatter
    /// is sent ONLY on the wire with <c>store: false</c>, immediately yields <c>null</c> after clear/stop/mode-switch,
    /// and never enters replay history or long-term memory.
    /// </summary>
    internal (string? VoiceAdmissionHeader, Func<string?>? EphemeralAmbientProvider) PrepareVoiceAdmissionForTurn(
        string? utteranceId,
        bool consume)
    {
        PendingVoiceAdmissionContext? ctx = null;
        long currentEpoch;
        lock (_voiceAdmissionGate)
        {
            currentEpoch = _voiceAdmissionEpoch;
            if (!string.IsNullOrEmpty(utteranceId) &&
                _pendingVoiceAdmissionByUid.TryGetValue(utteranceId, out PendingVoiceAdmissionContext? uidCtx))
            {
                ctx = uidCtx;
                if (consume)
                    _pendingVoiceAdmissionByUid.Remove(utteranceId);
            }
            else if (string.IsNullOrEmpty(utteranceId) && _pendingAnonymousVoiceAdmission is not null)
            {
                ctx = _pendingAnonymousVoiceAdmission;
                if (consume)
                    _pendingAnonymousVoiceAdmission = null;
            }
        }

        if (ctx is null || ctx.AdmissionEpoch != currentEpoch)
            return (null, null);

        double nowMono = _monotonicNowProvider();
        string voiceAdmissionOnly = VoiceAdmissionPolicy.FormatTier2Header(
            ctx.Match,
            recentAmbient: [],
            ctx.Mode,
            nowMono,
            _recentAmbientBuffer.TtlSeconds);

        long expectedEpoch = ctx.AdmissionEpoch;
        IReadOnlyList<AmbientUtteranceEntry> initialEntries = _recentAmbientBuffer.GetActiveEntries(nowMono);
        Func<string?>? ephemeralProvider = initialEntries.Count == 0
            ? null
            : () =>
            {
                if (Volatile.Read(ref _voiceAdmissionEpoch) != expectedEpoch)
                    return null;
                double liveNow = _monotonicNowProvider();
                IReadOnlyList<AmbientUtteranceEntry> liveEntries = _recentAmbientBuffer.GetActiveEntries(liveNow);
                return RecentAmbientBuffer.FormatTier2Section(liveEntries, liveNow, _recentAmbientBuffer.TtlSeconds);
            };

        return (voiceAdmissionOnly, ephemeralProvider);
    }
}
