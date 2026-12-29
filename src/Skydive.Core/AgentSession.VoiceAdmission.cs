namespace Skydive.Core;

public sealed partial class AgentSession
{
    private sealed record PendingVoiceAdmissionContext(
        string? UtteranceId,
        SpeakerMatchResult? Match,
        VoiceInteractionMode Mode);

    internal readonly record struct VoiceAdmissionEvaluationOutcome(
        bool ShouldProceed,
        VoiceAdmissionDecision Decision,
        string? UtteranceId);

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
    private readonly SemaphoreSlim _clearProfilesGate = new(1, 1);
    private PendingVoiceAdmissionContext? _pendingVoiceAdmissionContext;
    private int _enrollmentPausedForClear;
    private VoiceInteractionMode _voiceInteractionMode;
    private SpeakerAdmissionRuntimeMode _speakerAdmissionMode;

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
        get { lock (_voiceStateGate) return _speakerAdmissionMode; }
        set { lock (_voiceStateGate) _speakerAdmissionMode = value; }
    }

    internal bool IsActiveSpeakerAdmissionEnabled
    {
        get
        {
            lock (_voiceStateGate)
                return _speakerAdmissionMode == SpeakerAdmissionRuntimeMode.Active;
        }
    }

    /// <summary>
    /// Updates runtime <see cref="VoiceInteractionMode"/>, keeping legacy <c>_options.PushToTalkEnabled</c>
    /// synchronized and clearing volatile ambient &amp; pending admission state.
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
        lock (_voiceAdmissionGate)
            _pendingVoiceAdmissionContext = null;

        if (changed)
        {
            _telemetry.RecordEvent("voice.interaction_mode_changed", Snapshot.TurnId, new Dictionary<string, object?>
            {
                ["mode"] = mode.ToWireValue()
            });
        }
    }

    /// <summary>
    /// Resets volatile RAM-only ambient buffer, pending admission context, and audio tap state
    /// (called on voice session stop, disconnect, mode switch, and session reset).
    /// </summary>
    internal void ResetVoiceAdmissionState(bool resetSessionClusters)
    {
        _recentAmbientBuffer.Clear();
        lock (_voiceAdmissionGate)
            _pendingVoiceAdmissionContext = null;
        if (resetSessionClusters)
            _speakerProfileStore.ResetSessionClusters();
        _speakerAudioTap.Reset();
        _dualRailClient.CancelActiveTurn();
    }

    /// <summary>
    /// Single-flight off-UI-thread wipe of persisted local Owner voiceprints (macOS PR #139):
    /// synchronously pauses auto-enrollment, clears volatile ambient/pending/tap state, cancels active
    /// Dual-Rail turns, awaits atomic disk deletion via <see cref="SpeakerProfileStore.ClearAllProfilesAsync"/>,
    /// and emits structured telemetry without lying on I/O failure.
    /// </summary>
    public async Task<bool> ClearSpeakerProfilesAsync(CancellationToken ct = default)
    {
        if (!await _clearProfilesGate.WaitAsync(0, ct).ConfigureAwait(false))
            return false;

        Interlocked.Increment(ref _enrollmentPausedForClear);
        try
        {
            _recentAmbientBuffer.Clear();
            lock (_voiceAdmissionGate)
                _pendingVoiceAdmissionContext = null;
            _speakerAudioTap.Reset();
            _dualRailClient.CancelActiveTurn();

            bool cleared = await _speakerProfileStore.ClearAllProfilesAsync(ct).ConfigureAwait(false);
            _telemetry.RecordEvent("voice.speaker_profiles_cleared", Snapshot.TurnId, new Dictionary<string, object?>
            {
                ["ok"] = cleared
            });

            if (cleared)
            {
                _recentAmbientBuffer.Clear();
                lock (_voiceAdmissionGate)
                    _pendingVoiceAdmissionContext = null;
                _speakerAudioTap.Reset();
            }
            return cleared;
        }
        finally
        {
            Interlocked.Decrement(ref _enrollmentPausedForClear);
            _clearProfilesGate.Release();
        }
    }

    /// <summary>
    /// Evaluates Soft-Tag-Only voice admission &amp; addressee gating once for a Final transcript
    /// BEFORE any executable, buffering, speculative, or memory side effect (macOS PR #139):
    /// <list type="bullet">
    /// <item><see cref="SpeakerAdmissionRuntimeMode.Off"/>: skips speaker evaluation (explicit PTT already enforced upstream).</item>
    /// <item><see cref="SpeakerAdmissionRuntimeMode.Shadow"/> (default): pure observation — logs privacy-safe <c>voice.speaker_shadow</c> telemetry only, never suppresses utterances, never injects Tier-2 headers, never auto-enrolls voiceprints.</item>
    /// <item><see cref="SpeakerAdmissionRuntimeMode.Active"/>: enforces addressee gating, stores ignored/listen-only speech strictly in the 15s RAM-only <see cref="RecentAmbientBuffer"/>, schedules wake-confirmed single-route auto-enrollment fenced by <c>ProfileGenerationAtOnset</c>, and optionally triggers single-flight Dual-Rail cloud diarization.</item>
    /// </list>
    /// </summary>
    internal VoiceAdmissionEvaluationOutcome EvaluateVoiceAdmissionForFinal(
        string finalPrompt,
        SpeechUtteranceMetrics? utteranceMetrics,
        string? utteranceId,
        bool isPushToTalkHeld)
    {
        SpeakerAdmissionRuntimeMode admissionMode;
        VoiceInteractionMode interactionMode;
        lock (_voiceStateGate)
        {
            admissionMode = _speakerAdmissionMode;
            interactionMode = _voiceInteractionMode;
        }

        if (admissionMode == SpeakerAdmissionRuntimeMode.Off)
        {
            lock (_voiceAdmissionGate)
                _pendingVoiceAdmissionContext = null;
            return new VoiceAdmissionEvaluationOutcome(true, VoiceAdmissionDecision.Admit(), utteranceId);
        }

        VoiceSpeakerUtteranceEvaluation? tapEvaluation = _speakerAudioTap.LatestEvaluation(utteranceId);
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
            lock (_voiceAdmissionGate)
                _pendingVoiceAdmissionContext = null;
            return new VoiceAdmissionEvaluationOutcome(true, decision, utteranceId);
        }

        // Active mode: wake-confirmed silent Owner auto-enrollment fenced by audio-onset profileGeneration,
        // single-route completeness, and non-paused clear state.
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
                    if (Volatile.Read(ref _enrollmentPausedForClear) != 0)
                        return;
                    _ = store.RecordAutoEnrollmentCandidate(
                        analysis: analysis,
                        deviceBucket: bucket,
                        snrDb: snrDb,
                        isWakeConfirmed: true,
                        expectedGeneration: onsetGen);
                });
            }
        }

        // Opt-in selective Dual-Rail cloud diarization — strictly non-blocking background Task,
        // immediately stripping retained PCM upon handoff.
        if (_dualRailClient.Configuration.Enabled &&
            _speakerAudioTap.ConsumeRetainedPcm(utteranceId) is { Length: > 0 } pcmData)
        {
            bool isUrgentBrake = decision.Kind == VoiceAdmissionDecisionKind.BrakeBypass;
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
                _ = Task.Run(() => client.DiarizeIfTriggeredAsync(
                    pcmData,
                    VoiceSpeakerAudioTap.SampleRate24k,
                    interactionMode,
                    effectiveVoicedMs,
                    overlapDetected,
                    isUrgentBrake));
            }
        }

        if (!decision.ShouldExecute)
        {
            if (decision.AmbientEntry is { } entry)
                _recentAmbientBuffer.Append(entry, nowMono);
            lock (_voiceAdmissionGate)
                _pendingVoiceAdmissionContext = null;
            return new VoiceAdmissionEvaluationOutcome(false, decision, utteranceId);
        }

        lock (_voiceAdmissionGate)
        {
            _pendingVoiceAdmissionContext = decision.Kind == VoiceAdmissionDecisionKind.BrakeBypass
                ? null
                : new PendingVoiceAdmissionContext(utteranceId, match, interactionMode);
        }
        return new VoiceAdmissionEvaluationOutcome(true, decision, utteranceId);
    }

    /// <summary>
    /// Renders the Tier-2 <c>[Voice admission]</c> line for <see cref="IWireProtocol.BuildTurnHeader"/> and
    /// returns a live-pruning ephemeral provider for <c>[Recent ambient]</c> (so ambient chatter is sent
    /// ONLY on the wire with <c>store: false</c>, re-pruned on retries, and never stored in replay history or memory).
    /// </summary>
    internal (string? VoiceAdmissionHeader, Func<string?>? EphemeralAmbientProvider) PrepareVoiceAdmissionForTurn(bool consume)
    {
        PendingVoiceAdmissionContext? ctx;
        lock (_voiceAdmissionGate)
        {
            ctx = _pendingVoiceAdmissionContext;
            if (consume)
                _pendingVoiceAdmissionContext = null;
        }

        if (ctx is null)
            return (null, null);

        double nowMono = _monotonicNowProvider();
        // Format [Voice admission] metadata header WITHOUT [Recent ambient] so clean history keeps only tags.
        string voiceAdmissionOnly = VoiceAdmissionPolicy.FormatTier2Header(
            ctx.Match,
            recentAmbient: [],
            ctx.Mode,
            nowMono,
            _recentAmbientBuffer.TtlSeconds);

        // Snapshot current ambient entries and re-prune against live monotonic time on every wire send/retry.
        IReadOnlyList<AmbientUtteranceEntry> snapshotEntries = _recentAmbientBuffer.GetActiveEntries(nowMono);
        Func<string?>? ephemeralProvider = snapshotEntries.Count == 0
            ? null
            : () => RecentAmbientBuffer.FormatTier2Section(
                snapshotEntries,
                _monotonicNowProvider(),
                _recentAmbientBuffer.TtlSeconds);

        return (voiceAdmissionOnly, ephemeralProvider);
    }
}
