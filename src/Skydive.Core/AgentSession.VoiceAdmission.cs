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
        bool BrakeOnly,
        bool BypassAsTerminal = false,
        Guid? ConfirmGateExemptionReviewId = null);

    private readonly SpeakerEmbeddingEngine _speakerEmbeddingEngine;
    private readonly SpeakerProfileStore _speakerProfileStore;
    private readonly VoiceAdmissionPolicy _voiceAdmissionPolicy;
    private readonly RouterRecentAmbientBuffer _routerRecentAmbientBuffer;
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
    private readonly object _admissionModeSyncGate = new();

    public SpeakerEmbeddingEngine SpeakerEmbeddingEngine => _speakerEmbeddingEngine;
    public SpeakerProfileStore SpeakerProfileStore => _speakerProfileStore;
    public VoiceAdmissionPolicy VoiceAdmissionPolicy => _voiceAdmissionPolicy;
    public RouterRecentAmbientBuffer RouterRecentAmbientBuffer => _routerRecentAmbientBuffer;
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
        set
        {
            CancellationTokenSource? prevCts = null;
            bool changed = false;
            lock (_voiceAdmissionGate)
            {
                int next = (int)value;
                if (_speakerAdmissionModeRaw != next)
                {
                    Volatile.Write(ref _speakerAdmissionModeRaw, next);
                    _voiceAdmissionEpoch++;
                    prevCts = _admissionEpochCts;
                    _admissionEpochCts = new CancellationTokenSource();
                    _routerRecentAmbientBuffer.Clear();
                    _pendingVoiceAdmissionByUid.Clear();
                    _pendingVoiceAdmissionUidOrder.Clear();
                    _claimedVoiceAdmissionUids.Clear();
                    _claimedVoiceAdmissionUidOrder.Clear();
                    _pendingAnonymousVoiceAdmission = null;
                    changed = true;
                }
            }
            if (!changed)
                return;

            // Cancel previous epoch CTS strictly outside _voiceAdmissionGate, then serialize external
            // tap/model sync under _admissionModeSyncGate reading the LATEST mode so concurrent setters
            // can NEVER apply Active/Shadow out of order!
            if (prevCts is not null)
            {
                try { prevCts.Cancel(); } catch { }
                try { prevCts.Dispose(); } catch { }
            }
            lock (_admissionModeSyncGate)
            {
                bool latestActive = Volatile.Read(ref _speakerAdmissionModeRaw) == (int)SpeakerAdmissionRuntimeMode.Active;
                _speakerAudioTap.SetLiveSlidingWindowEnabled(latestActive);
                _model.SyncSystemPromptOptions(_replyActionOrder, latestActive);
            }
        }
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
            _routerRecentAmbientBuffer.Clear();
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
    /// launch strictly off-lock to prevent lock-order inversions, advance <c>_voiceAdmissionEpoch</c>,
    /// pause auto-enrollment, wipe ambient/tap/Dual-Rail, and await atomic disk deletion via
    /// <see cref="SpeakerProfileStore.ClearAllProfilesAsync"/>.
    /// </summary>
    public Task<bool> ClearSpeakerProfilesAsync(CancellationToken ct = default)
    {
        Task<bool> sharedTask;
        TaskCompletionSource<bool>? ownerTcs = null;
        CancellationTokenSource? prevEpochCts = null;
        lock (_voiceAdmissionGate)
        {
            if (_inFlightClearProfilesTask is { IsCompleted: false } existing)
            {
                sharedTask = existing;
            }
            else
            {
                // Synchronously fence auto-enrollment, bump _voiceAdmissionEpoch, and wipe RAM ambient/pending
                // contexts inside _voiceAdmissionGate, then launch Tap/Dual-Rail/disk wipe strictly off-lock!
                Interlocked.Increment(ref _enrollmentPausedForClear);
                _voiceAdmissionEpoch++;
                prevEpochCts = _admissionEpochCts;
                _admissionEpochCts = new CancellationTokenSource();
                _routerRecentAmbientBuffer.Clear();
                _pendingVoiceAdmissionByUid.Clear();
                _pendingVoiceAdmissionUidOrder.Clear();
                _claimedVoiceAdmissionUids.Clear();
                _claimedVoiceAdmissionUidOrder.Clear();
                _pendingAnonymousVoiceAdmission = null;

                ownerTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                sharedTask = ownerTcs.Task;
                _inFlightClearProfilesTask = sharedTask;
            }
        }

        if (ownerTcs is not null)
        {
            TryCancel(prevEpochCts);
            _ = Task.Run(() => RunClearSpeakerProfilesCoreAsync(ownerTcs));
        }

        return ct.CanBeCanceled ? sharedTask.WaitAsync(ct) : sharedTask;
    }

    private async Task RunClearSpeakerProfilesCoreAsync(TaskCompletionSource<bool> ownerTcs)
    {
        bool cleared = false;
        try
        {
            _speakerAudioTap.Reset();
            _dualRailClient.CancelActiveTurn();
            cleared = await _speakerProfileStore.ClearAllProfilesAsync(CancellationToken.None).ConfigureAwait(false);
            _telemetry.RecordEvent("voice.speaker_profiles_cleared", Snapshot.TurnId, new Dictionary<string, object?>
            {
                ["ok"] = cleared
            });

            if (cleared)
                ResetVoiceAdmissionState(resetSessionClusters: true);
        }
        catch
        {
            cleared = false;
        }
        finally
        {
            Interlocked.Decrement(ref _enrollmentPausedForClear);
            lock (_voiceAdmissionGate)
            {
                if (ReferenceEquals(_inFlightClearProfilesTask, ownerTcs.Task))
                    _inFlightClearProfilesTask = null;
            }
            ownerTcs.TrySetResult(cleared);
        }
    }

    private bool IsUtteranceStillEligibleForAdmission(string? utteranceId)
    {
        if (string.IsNullOrEmpty(utteranceId))
            return true;
        lock (_voiceStateGate)
        {
            // Cancelled utterances ALWAYS terminate eligibility (even if an earlier PartialBrake existed).
            if (_cancelledUtteranceIds.Contains(utteranceId))
                return false;
            // Re-verify live PartialBrake state (never trusting a stale pre-await boolean!).
            if (MatchPartialBrake(utteranceId, utteranceId, consume: false))
                return true;
            return !IsUtteranceResolved(utteranceId);
        }
    }

    private void RecordVoiceSpeakerShadowTelemetry(
        SpeakerMatchResult? match,
        int effectiveVoicedMs,
        VoiceInteractionMode interactionMode,
        SpeakerAdmissionRuntimeMode admissionMode,
        VoiceAdmissionDecision decision,
        string? utteranceId)
    {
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
    }

    /// <summary>
    /// Evaluates Soft-Tag-Only voice admission &amp; addressee gating once for a validated, claimed Final transcript
    /// BEFORE any executable, buffering, speculative, or memory side effect (macOS PR #139).
    /// </summary>
    private (SpeakerAdmissionRuntimeMode Mode, long Epoch, CancellationToken Token) CaptureVoiceAdmissionModeAndEpoch()
    {
        lock (_voiceAdmissionGate)
        {
            return (
                (SpeakerAdmissionRuntimeMode)_speakerAdmissionModeRaw,
                _voiceAdmissionEpoch,
                _admissionEpochCts.Token);
        }
    }

    internal (bool Claimed, SpeakerAdmissionRuntimeMode Mode, long Epoch, CancellationToken Token) TryClaimUtteranceAndCaptureAdmissionModeEpoch(string? utteranceId)
    {
        lock (_voiceAdmissionGate)
        {
            if (!string.IsNullOrEmpty(utteranceId))
            {
                if (!_claimedVoiceAdmissionUids.Add(utteranceId))
                    return (false, (SpeakerAdmissionRuntimeMode)_speakerAdmissionModeRaw, _voiceAdmissionEpoch, _admissionEpochCts.Token);
                _claimedVoiceAdmissionUidOrder.Enqueue(utteranceId);
                while (_claimedVoiceAdmissionUidOrder.Count > 64)
                {
                    string evicted = _claimedVoiceAdmissionUidOrder.Dequeue();
                    _claimedVoiceAdmissionUids.Remove(evicted);
                }
            }
            return (
                true,
                (SpeakerAdmissionRuntimeMode)_speakerAdmissionModeRaw,
                _voiceAdmissionEpoch,
                _admissionEpochCts.Token);
        }
    }

    internal async Task<VoiceAdmissionEvaluationOutcome> EvaluateVoiceAdmissionForFinalAsync(
        string finalPrompt,
        SpeechUtteranceMetrics? utteranceMetrics,
        string? utteranceId,
        bool isPushToTalkHeld,
        Func<bool> entryStillValid,
        CancellationToken ct = default,
        (SpeakerAdmissionRuntimeMode Mode, long Epoch, CancellationToken Token)? preCapturedAdmission = null,
        Guid? boundConfirmReviewId = null)
    {
        VoiceInteractionMode interactionMode;
        lock (_voiceStateGate)
            interactionMode = _voiceInteractionMode;

        // Use the atomically claimed Mode + Epoch + CancellationToken captured alongside UID claim under _voiceAdmissionGate!
        (SpeakerAdmissionRuntimeMode admissionMode, long capturedAdmissionEpoch, CancellationToken epochToken) =
            preCapturedAdmission ?? CaptureVoiceAdmissionModeAndEpoch();

        if (admissionMode == SpeakerAdmissionRuntimeMode.Off)
        {
            ClearPendingVoiceAdmissionForUid(utteranceId);
            return new VoiceAdmissionEvaluationOutcome(true, VoiceAdmissionDecision.Admit(), utteranceId, BrakeOnly: false);
        }

        // Shadow mode is strictly observation-only and non-blocking: it NEVER delays or drops a Final
        // (including when ClearSpeakerProfilesAsync bumps _voiceAdmissionEpoch during observation!).
        if (admissionMode == SpeakerAdmissionRuntimeMode.Shadow)
        {
            ClearPendingVoiceAdmissionForUid(utteranceId);
            bool hasActiveTurnNow = HasActiveTurn;
            VoiceSpeakerUtteranceEvaluation? readyEval = _speakerAudioTap.LatestEvaluation(utteranceId);
            if (SpeakerMatchOverrideForTesting is not null || readyEval is not null || string.IsNullOrEmpty(utteranceId))
            {
                SpeakerMatchResult? shadowMatch = SpeakerMatchOverrideForTesting?.Invoke(utteranceId, finalPrompt)
                    ?? readyEval?.Match;
                double shadowNow = _monotonicNowProvider();
                VoiceAdmissionDecision shadowDecision = _voiceAdmissionPolicy.EvaluateAddressee(
                    transcript: finalPrompt,
                    match: shadowMatch,
                    recentAmbient: [],
                    mode: interactionMode,
                    hasActiveTurn: hasActiveTurnNow,
                    nowMonotonicSeconds: shadowNow,
                    isPushToTalkActive: isPushToTalkHeld,
                    includeTier2Header: false);
                int shadowVoicedMs = shadowMatch?.VoicedMs ?? (int)Math.Round(utteranceMetrics?.SpeechDurationMs ?? 0.0);
                RecordVoiceSpeakerShadowTelemetry(
                    shadowMatch, shadowVoicedMs, interactionMode, SpeakerAdmissionRuntimeMode.Shadow, shadowDecision, utteranceId);
            }
            else
            {
                // Independent bounded async observation: if ClearSpeakerProfiles / Stop / ModeSwitch invalidates
                // the admission epoch while waiting, simply discard the stale score without affecting the Final!
                _ = Task.Run(async () =>
                {
                    try
                    {
                        VoiceSpeakerUtteranceEvaluation? asyncEval = await _speakerAudioTap
                            .GetEvaluationAsync(utteranceId, maxWaitMs: 40.0, epochToken)
                            .ConfigureAwait(false);
                        if (!entryStillValid() ||
                            epochToken.IsCancellationRequested ||
                            Volatile.Read(ref _voiceAdmissionEpoch) != capturedAdmissionEpoch)
                        {
                            return;
                        }
                        SpeakerMatchResult? shadowMatch = asyncEval?.Match;
                        double shadowNow = _monotonicNowProvider();
                        VoiceAdmissionDecision shadowDecision = _voiceAdmissionPolicy.EvaluateAddressee(
                            transcript: finalPrompt,
                            match: shadowMatch,
                            recentAmbient: [],
                            mode: interactionMode,
                            hasActiveTurn: hasActiveTurnNow,
                            nowMonotonicSeconds: shadowNow,
                            isPushToTalkActive: isPushToTalkHeld,
                            includeTier2Header: false);
                        int shadowVoicedMs = shadowMatch?.VoicedMs ?? (int)Math.Round(utteranceMetrics?.SpeechDurationMs ?? 0.0);
                        RecordVoiceSpeakerShadowTelemetry(
                            shadowMatch, shadowVoicedMs, interactionMode, SpeakerAdmissionRuntimeMode.Shadow, shadowDecision, utteranceId);
                    }
                    catch
                    {
                        // Best-effort observation only.
                    }
                });
            }

            return new VoiceAdmissionEvaluationOutcome(true, VoiceAdmissionDecision.Admit(), utteranceId, BrakeOnly: false);
        }

        VoiceSpeakerUtteranceEvaluation? tapEvaluation = _speakerAudioTap.LatestEvaluation(utteranceId);
        if (tapEvaluation is null && !string.IsNullOrEmpty(utteranceId) && SpeakerMatchOverrideForTesting is null)
        {
            tapEvaluation = await _speakerAudioTap.GetEvaluationAsync(utteranceId, maxWaitMs: 40.0, ct).ConfigureAwait(false);
        }

        // Re-check session validity and live utterance terminal/cancel/PartialBrake eligibility after bounded
        // async wait BEFORE triggering any telemetry, enrollment, Dual-Rail, ambient, or admission side effect!
        if (!entryStillValid())
            return new VoiceAdmissionEvaluationOutcome(false, VoiceAdmissionDecision.IgnoreAmbient(null), utteranceId, BrakeOnly: false);
        if (!IsUtteranceStillEligibleForAdmission(utteranceId))
            return new VoiceAdmissionEvaluationOutcome(false, VoiceAdmissionDecision.IgnoreAmbient(null), utteranceId, BrakeOnly: false, BypassAsTerminal: true);

        bool admissionEpochInvalidated = Volatile.Read(ref _voiceAdmissionEpoch) != capturedAdmissionEpoch;
        if (admissionEpochInvalidated)
        {
            // E.g. ClearSpeakerProfilesAsync ran mid-utterance while the voice session remained active:
            // discard any pre-clear biometric score and forbid ALL writes back into ambient/pending state
            // (never re-anchoring an older pre-clear utterance onto the freshly cleared epoch!).
            tapEvaluation = null;
        }

        SpeakerMatchResult? match = admissionEpochInvalidated
            ? null
            : (SpeakerMatchOverrideForTesting?.Invoke(utteranceId, finalPrompt) ?? tapEvaluation?.Match);
        double nowMono = _monotonicNowProvider();
        IReadOnlyList<AmbientUtteranceEntry> activeAmbient;
        if (admissionEpochInvalidated)
        {
            activeAmbient = [];
        }
        else
        {
            lock (_voiceAdmissionGate)
            {
                if (_voiceAdmissionEpoch == capturedAdmissionEpoch)
                {
                    IReadOnlyList<RouterRecentAmbientBuffer.Entry> snap = _routerRecentAmbientBuffer.Snapshot(nowMono);
                    if (snap.Count == 0)
                    {
                        activeAmbient = [];
                    }
                    else
                    {
                        var converted = new List<AmbientUtteranceEntry>(snap.Count);
                        for (int i = 0; i < snap.Count; i++)
                        {
                            RouterRecentAmbientBuffer.Entry e = snap[i];
                            string tag = e.Speaker switch
                            {
                                LiveSpeakerHint.Owner => "owner",
                                LiveSpeakerHint.Other => "other",
                                _ => "unknown"
                            };
                            converted.Add(new AmbientUtteranceEntry(tag, AcousticProximityBand.Unknown, e.Text, e.CapturedAt));
                        }
                        activeAmbient = converted;
                    }
                }
                else
                {
                    activeAmbient = [];
                }
            }
        }

        // PR #196 R2 P1#5: Re-verify the exact bound Confirm Gate review is STILL visible & active AFTER
        // awaiting 40ms speaker matching so a review that closed mid-wait never exempts ordinary chatter!
        bool liveConfirmPendingActive = false;
        if (boundConfirmReviewId is { } expectedRevId && !string.IsNullOrEmpty(utteranceId))
        {
            lock (_turnControlGate)
            {
                if (_activeTurn?.Review is { Visible: true, Invalidated: false } liveRev &&
                    liveRev.Prompt.Id == expectedRevId &&
                    string.Equals(liveRev.VoiceUid, utteranceId, StringComparison.Ordinal))
                {
                    liveConfirmPendingActive = true;
                }
            }
        }

        VoiceAdmissionDecision decision = _voiceAdmissionPolicy.EvaluateAddressee(
            transcript: finalPrompt,
            match: match,
            recentAmbient: activeAmbient,
            mode: interactionMode,
            hasActiveTurn: HasActiveTurn,
            nowMonotonicSeconds: nowMono,
            isPushToTalkActive: isPushToTalkHeld,
            includeTier2Header: false,
            confirmPendingActive: liveConfirmPendingActive);

        Guid? confirmGateExemptionReviewId = null;
        if (liveConfirmPendingActive && decision.ShouldExecute && boundConfirmReviewId is { } activeRevId)
        {
            // PR #196 R3 P1#5: Tag utterances that ONLY passed admission via the Confirm Gate exemption so
            // SingleTrackVoiceCoordinator enforces ConfirmPending + matching ReviewId all the way to dispatch!
            VoiceAdmissionDecision ordinaryDecision = _voiceAdmissionPolicy.EvaluateAddressee(
                transcript: finalPrompt,
                match: match,
                recentAmbient: activeAmbient,
                mode: interactionMode,
                hasActiveTurn: HasActiveTurn,
                nowMonotonicSeconds: nowMono,
                isPushToTalkActive: isPushToTalkHeld,
                includeTier2Header: false,
                confirmPendingActive: false);
            if (!ordinaryDecision.ShouldExecute)
                confirmGateExemptionReviewId = activeRevId;
        }

        int effectiveVoicedMs = match?.VoicedMs ?? (int)Math.Round(utteranceMetrics?.SpeechDurationMs ?? 0.0);
        RecordVoiceSpeakerShadowTelemetry(match, effectiveVoicedMs, interactionMode, admissionMode, decision, utteranceId);

        // Active mode: wake-confirmed silent Owner auto-enrollment fenced by audio-onset profileGeneration,
        // revocable _voiceAdmissionEpoch, Active mode re-verification, single-route completeness, and non-paused clear state.
        if (!admissionEpochInvalidated &&
            decision.ShouldExecute &&
            IsActiveSpeakerAdmissionEnabled &&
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
                        !IsActiveSpeakerAdmissionEnabled ||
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
        if (!admissionEpochInvalidated &&
            IsActiveSpeakerAdmissionEnabled &&
            _dualRailClient.Configuration.Enabled &&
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
                        !IsActiveSpeakerAdmissionEnabled ||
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
            if (!admissionEpochInvalidated && decision.AmbientEntry is { } entry)
            {
                // Atomically verify admission epoch, Active mode, and non-clearing state under _voiceAdmissionGate
                // so ClearSpeakerProfiles / ResetVoiceAdmissionState / mode switch can NEVER retain stale ambient!
                lock (_voiceAdmissionGate)
                {
                    if (_voiceAdmissionEpoch == capturedAdmissionEpoch &&
                        IsActiveSpeakerAdmissionEnabled &&
                        Volatile.Read(ref _enrollmentPausedForClear) == 0)
                    {
                        LiveSpeakerHint ambientSpeaker = entry.SpeakerTag == "owner"
                            ? LiveSpeakerHint.Owner
                            : entry.IsNonOwner ? LiveSpeakerHint.Other : LiveSpeakerHint.Unknown;
                        _routerRecentAmbientBuffer.Append(entry.Text, ambientSpeaker, nowMono, utteranceId);
                    }
                }
            }
            ClearPendingVoiceAdmissionForUid(utteranceId);
            return new VoiceAdmissionEvaluationOutcome(false, decision, utteranceId, BrakeOnly: false);
        }

        if (admissionEpochInvalidated)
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
        return new VoiceAdmissionEvaluationOutcome(true, decision, utteranceId, BrakeOnly: false, ConfirmGateExemptionReviewId: confirmGateExemptionReviewId);
    }

    /// <summary>
    /// Renders the Tier-2 <c>[Voice admission]</c> line bound strictly to <paramref name="utteranceId"/>
    /// (or the latest matching UID in <paramref name="lineageUtteranceIds"/> for deferred replays) and
    /// returns a live-pruning, epoch-revoked ephemeral provider for <c>[Recent ambient]</c> so ambient chatter
    /// is sent ONLY on the wire with <c>store: false</c>, immediately yields <c>null</c> after clear/stop/mode-switch,
    /// and never enters replay history or long-term memory.
    /// </summary>
    internal (string? VoiceAdmissionHeader, Func<string?>? EphemeralAmbientProvider) PrepareVoiceAdmissionForTurn(
        string? utteranceId,
        bool consume,
        IReadOnlyList<string>? lineageUtteranceIds = null)
    {
        PendingVoiceAdmissionContext? ctx = null;
        long currentEpoch;
        double nowMono = _monotonicNowProvider();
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
            else if (lineageUtteranceIds is { Count: > 0 })
            {
                for (int i = lineageUtteranceIds.Count - 1; i >= 0; i--)
                {
                    string candidateUid = lineageUtteranceIds[i];
                    if (!string.IsNullOrEmpty(candidateUid) &&
                        _pendingVoiceAdmissionByUid.TryGetValue(candidateUid, out PendingVoiceAdmissionContext? linCtx))
                    {
                        ctx = linCtx;
                        break;
                    }
                }
            }
            else if (string.IsNullOrEmpty(utteranceId) && _pendingAnonymousVoiceAdmission is not null)
            {
                ctx = _pendingAnonymousVoiceAdmission;
                if (consume)
                    _pendingAnonymousVoiceAdmission = null;
            }

            if (consume && lineageUtteranceIds is { Count: > 0 })
            {
                for (int i = 0; i < lineageUtteranceIds.Count; i++)
                {
                    string linUid = lineageUtteranceIds[i];
                    if (!string.IsNullOrEmpty(linUid))
                        _pendingVoiceAdmissionByUid.Remove(linUid);
                }
            }
        }

        if (ctx is null || ctx.AdmissionEpoch != currentEpoch || !IsActiveSpeakerAdmissionEnabled)
            return (null, null);

        string voiceAdmissionOnly = VoiceAdmissionPolicy.FormatTier2Header(
            ctx.Match,
            recentAmbient: [],
            ctx.Mode,
            nowMono,
            _routerRecentAmbientBuffer.TtlSeconds);

        // Always attach the dynamic send-time provider when SpeakerAdmissionMode == Active (even when initially empty!)
        // so ambient utterances arriving before send/retry are observed dynamically, and re-verify Active + epoch + TTL
        // on EVERY send and retry without leaking stale ambient into Tier-1 or across mode/clear boundaries!
        long expectedEpoch = ctx.AdmissionEpoch;
        Func<string?>? ephemeralProvider = () =>
        {
            if (!IsActiveSpeakerAdmissionEnabled || Volatile.Read(ref _enrollmentPausedForClear) != 0)
                return null;
            double liveNow = _monotonicNowProvider();
            lock (_voiceAdmissionGate)
            {
                if (_voiceAdmissionEpoch != expectedEpoch ||
                    !IsActiveSpeakerAdmissionEnabled ||
                    Volatile.Read(ref _enrollmentPausedForClear) != 0)
                {
                    return null;
                }
                return _routerRecentAmbientBuffer.FormatTier2Block(liveNow);
            }
        };

        return (voiceAdmissionOnly, ephemeralProvider);
    }
}
