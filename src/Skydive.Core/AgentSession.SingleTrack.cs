namespace Skydive.Core;

public sealed partial class AgentSession : ISingleTrackVoiceHost
{
    private SingleTrackVoiceCoordinator _voiceCoordinator = null!;

    /// <summary>
    /// Unified per-turn voice completion notification fired ONCE per unique <see cref="AgentTurnReport.TurnId"/>
    /// for every completed/errored voice turn (covering both Final-triggered and Active-mode Partial-triggered turns).
    /// </summary>
    public event Action<AgentTurnReport>? VoiceTurnCompleted;

    /// <summary>
    /// Optional deterministic 5-class semantic router override for unit &amp; contract tests.
    /// Production ALWAYS routes through <see cref="CloudDecisionSidecar.RouteAsync"/> only when
    /// explicitly enabled in <c>Active</c> mode, and uses 0ms <see cref="CloudDecisionSidecar.DeterministicFallbackRoute"/>
    /// in <c>Off</c> / <c>Shadow</c> modes.
    /// </summary>
    internal Func<VoiceRouterInput, string, CancellationToken, Task<VoiceRouterVerdict>>? VoiceRouterOverrideForTesting { get; set; }

    /// <summary>
    /// Thread-safe editor focus / IME composition state provider supplied by the host UI (macOS PR #190):
    /// blocks unconfirmed live partial speech from launching <c>Idle.Run</c> while the user is typing
    /// or composing text in the HUD editor.
    /// </summary>
    public Func<bool>? IsTextComposingProvider { get; set; }

    internal SingleTrackVoiceCoordinator VoiceCoordinatorForTesting => _voiceCoordinator;

    internal bool IsSemanticVoiceRouterActive =>
        VoiceRouterOverrideForTesting is not null ||
        _cloudDecision is { IsActive: true };

    private void InitializeSingleTrackVoiceCoordinator()
    {
        _voiceCoordinator = new SingleTrackVoiceCoordinator(
            host: this,
            router: EvaluateSemanticVoiceRouterAsync,
            telemetry: _telemetry,
            clock: _monotonicNowProvider,
            ambientBuffer: _routerRecentAmbientBuffer);
    }

    private Task<VoiceRouterVerdict> EvaluateSemanticVoiceRouterAsync(
        VoiceRouterInput input,
        VoiceRouterState state,
        bool speechConfirmed,
        string frontmostApp,
        CancellationToken ct)
    {
        if (VoiceRouterOverrideForTesting is { } testOverride)
            return testOverride(input, frontmostApp, ct);

        if (_cloudDecision is { IsActive: true } sidecar)
            return sidecar.RouteAsync(input, state, speechConfirmed, frontmostApp, ct);

        return Task.FromResult(CloudDecisionSidecar.DeterministicFallbackRoute(input, state, speechConfirmed, reason: "router_disabled"));
    }

    // --- ISingleTrackVoiceHost implementation ---

    SingleTrackHostState ISingleTrackVoiceHost.CaptureState()
    {
        bool mutedOrUnavailable;
        string? foregroundUid;
        lock (_voiceStateGate)
        {
            mutedOrUnavailable = _disposed || !_voiceSessionActive || _voiceMuted;
            foregroundUid = _activeVoiceTelemetryUtteranceId ?? _activeUtteranceId;
        }

        VoiceRouterState routerState;
        long epoch;
        Guid? activeReviewId = null;
        string? reviewOnsetUid = null;
        bool acceptingFollowUp = true;
        lock (_turnControlGate)
        {
            epoch = TurnEpoch;
            if (_activeTurn?.Review is { Visible: true, Invalidated: false } visibleReview)
            {
                routerState = VoiceRouterState.ConfirmPending;
                activeReviewId = visibleReview.Prompt.Id;
                reviewOnsetUid = visibleReview.VoiceUid;
                acceptingFollowUp = _activeTurn.AcceptingSteering;
            }
            else if (_activeTurn is not null)
            {
                routerState = VoiceRouterState.Running;
                acceptingFollowUp = _activeTurn.AcceptingSteering;
            }
            else
            {
                routerState = VoiceRouterState.Idle;
            }
        }

        bool textComposing = false;
        try { textComposing = IsTextComposingProvider?.Invoke() == true; }
        catch { /* Best-effort UI focus probe; never break voice routing. */ }

        return new SingleTrackHostState(
            State: routerState,
            TurnEpoch: epoch,
            ActiveReviewId: activeReviewId,
            ReviewOnsetUtteranceId: reviewOnsetUid,
            IsMutedOrUnavailable: mutedOrUnavailable,
            SpeakerAdmissionActive: IsActiveSpeakerAdmissionEnabled,
            FrontmostApp: _desktop.ActiveAppName ?? string.Empty,
            SemanticRouterActive: IsSemanticVoiceRouterActive,
            ActiveForegroundUtteranceId: foregroundUid,
            IsTextComposing: textComposing,
            AcceptingFollowUp: acceptingFollowUp);
    }

    private LiveSpeakerHint ResolveLiveSpeakerHintForTelemetry(string? utteranceId)
    {
        if (!IsActiveSpeakerAdmissionEnabled)
            return LiveSpeakerHint.Unknown;
        if (SpeakerMatchOverrideForTesting is { } testMatch)
        {
            SpeakerMatchResult? res = testMatch(utteranceId, string.Empty);
            if (res is not null)
            {
                if (res.OverlapDetected)
                    return LiveSpeakerHint.Overlap;
                return res.SpeakerLabel.Kind switch
                {
                    SpeakerLabelKind.Owner => LiveSpeakerHint.Owner,
                    SpeakerLabelKind.Other => LiveSpeakerHint.Other,
                    _ => LiveSpeakerHint.Unknown
                };
            }
        }
        return _speakerAudioTap.GetLiveSpeakerHint(utteranceId);
    }

    LiveSpeakerHint ISingleTrackVoiceHost.GetLiveSpeakerHint(string? utteranceId) =>
        ResolveLiveSpeakerHintForTelemetry(utteranceId);

    Task ISingleTrackVoiceHost.OnRunFromIdleAsync(
        string goal,
        IReadOnlyList<string> utteranceIds,
        bool speechConfirmed,
        long preAwaitEpoch,
        CancellationToken ct) =>
        ((ISingleTrackVoiceHost)this).StartRunFromIdleAsync(goal, utteranceIds, [], speechConfirmed, preAwaitEpoch, null, ct);

    bool ISingleTrackVoiceHost.UsesTransactionalIdleAdoption => true;

    async Task<Task<AgentTurnReport?>?> ISingleTrackVoiceHost.StartRunFromIdleAsync(
        string goal,
        IReadOnlyList<string> utteranceIds,
        IReadOnlyList<SingleTrackPlan.GoalSegment> segments,
        bool speechConfirmed,
        long preAwaitEpoch,
        VoiceRouteTriggerContext? trigger,
        CancellationToken ct)
    {
        string? primaryUid = trigger?.TriggerUid ?? (utteranceIds.Count > 0 ? utteranceIds[^1] : null);
        bool blockedByRetirement = speechConfirmed
            ? IsUtteranceCancelled(primaryUid)
            : IsUtteranceRetiredOrCancelled(primaryUid);
        bool blockedByComposing = !speechConfirmed && IsTextComposingSafe();
        if (!IsTriggerStillValid(trigger) ||
            blockedByRetirement ||
            blockedByComposing ||
            (trigger?.PreflightTurnEpoch is { } frozenIdleEpoch && frozenIdleEpoch != preAwaitEpoch))
        {
            ReleaseVoiceHoldsForUtterances(utteranceIds, primaryUid);
            return null;
        }

        if (speechConfirmed)
            ReleaseVoiceHoldsForUtterances(utteranceIds, primaryUid);

        long expectedSubmitEpoch = trigger?.PreflightTurnEpoch ?? preAwaitEpoch;
        var adoptedSignal = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<AgentTurnReport> turnTask = SubmitTurnCoreAsync(
            goal,
            fromVoice: true,
            externalCt: CancellationToken.None,
            forceFreshCapture: false,
            voiceUtteranceId: primaryUid,
            entryStillValid: BuildEffectiveEntryGuard(trigger, primaryUid, speechConfirmed),
            expectedEpochForFallback: expectedSubmitEpoch,
            speechConfirmed: speechConfirmed,
            goalSegments: segments,
            goalUtteranceIds: utteranceIds,
            adoptedSignal: adoptedSignal);

        // Wait ONLY for lock-level turn adoption (microseconds, before screenshot/SSE) so TurnEpoch & SingleTrackPlan
        // are immediately visible to the next drain pass WITHOUT ever blocking RouteAndDrain on full SSE!
        bool adopted = await adoptedSignal.Task.ConfigureAwait(false);
        if (!adopted)
        {
            _ = await turnTask.ConfigureAwait(false);
            return null;
        }

        return WrapNullableTurnTask(turnTask);
    }

    private bool IsTextComposingSafe()
    {
        try { return IsTextComposingProvider?.Invoke() == true; }
        catch { return false; }
    }

    Task ISingleTrackVoiceHost.OnRedirectConfirmedAsync(
        string replacementGoal,
        IReadOnlyList<string> utteranceIds,
        long preAwaitEpoch,
        CancellationToken ct) =>
        ((ISingleTrackVoiceHost)this).StartRedirectConfirmedAsync(replacementGoal, utteranceIds, [], preAwaitEpoch, false, null, ct);

    async Task<Task<AgentTurnReport?>?> ISingleTrackVoiceHost.StartRedirectConfirmedAsync(
        string replacementGoal,
        IReadOnlyList<string> utteranceIds,
        IReadOnlyList<SingleTrackPlan.GoalSegment> segments,
        long preAwaitEpoch,
        bool isFallbackVerdict,
        VoiceRouteTriggerContext? trigger,
        CancellationToken ct)
    {
        string? primaryUid = trigger?.TriggerUid ?? (utteranceIds.Count > 0 ? utteranceIds[^1] : null);
        Func<bool> effectiveValid = BuildEffectiveEntryGuard(trigger, primaryUid, speechConfirmed: true);
        long targetEpoch = trigger?.PreflightTurnEpoch ?? preAwaitEpoch;
        if (!IsTriggerStillValid(trigger) ||
            IsUtteranceCancelled(primaryUid) ||
            (trigger?.PreflightTurnEpoch is { } frozenRedirectEpoch && frozenRedirectEpoch != preAwaitEpoch))
        {
            ReleaseVoiceHoldsForUtterances(utteranceIds, primaryUid);
            return null;
        }

        _ = TryConsumePreflightFinalBrake(primaryUid, out _, requiredEpoch: trigger?.PreflightTurnEpoch);

        // In fallback mode on an unacted voice turn before any command executes, preserve unacted merge semantics.
        bool unactedAndIdleExec = false;
        lock (_turnControlGate)
        {
            if (_activeTurn is { } cur && cur.Epoch == targetEpoch)
            {
                unactedAndIdleExec = IsActiveTurnUnactedVoiceLocked(cur) && !cur.EffectLedger.HasExternalSideEffect;
            }
        }

        List<string> redirectSegments = ActiveTurnBargeInGuard.NormalizeSegments(replacementGoal);
        if (isFallbackVerdict && unactedAndIdleExec && !ActiveTurnBargeInGuard.StartsWithBrakeClause(replacementGoal, redirectSegments))
        {
            ReleaseVoiceHoldsForUtterances(utteranceIds, primaryUid, wakeContinuationHold: false);
            var mergeAdopted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            Task<AgentTurnReport> mergeTask = SubmitTurnCoreAsync(
                replacementGoal,
                fromVoice: true,
                externalCt: CancellationToken.None,
                forceFreshCapture: false,
                voiceUtteranceId: primaryUid,
                entryStillValid: effectiveValid,
                expectedEpochForFallback: targetEpoch,
                speechConfirmed: true,
                goalSegments: segments,
                goalUtteranceIds: utteranceIds,
                adoptedSignal: mergeAdopted);
            bool adopted = await mergeAdopted.Task.ConfigureAwait(false);
            if (!adopted)
            {
                _ = await mergeTask.ConfigureAwait(false);
                return null;
            }
            return WrapNullableTurnTask(mergeTask);
        }

        string steerUid = primaryUid ?? _telemetry.AllocateUtteranceId();
        (string? steerAdmissionHeader, Func<string?>? steerAmbientProvider) =
            PrepareVoiceAdmissionForTurn(primaryUid, consume: false, lineageUtteranceIds: utteranceIds);
        bool steered = EnqueueSteering(
            replacementGoal,
            steerUid,
            effectiveValid,
            expectedTurnEpoch: targetEpoch,
            mode: _options.JevMode,
            voiceAdmissionHeader: steerAdmissionHeader,
            ephemeralAmbientProvider: steerAmbientProvider);
        if (!steered && TryRevokePreflightSteeringBrake(primaryUid, callerClaimedAdmission: true) is { } failedSteerRevoked)
            await InterruptInternalAsync("voice_brake", discardSpeechHolds: false, expectedTurnEpoch: failedSteerRevoked).ConfigureAwait(false);
        ReleaseVoiceHoldsForUtterances(utteranceIds, primaryUid);
        if (steered)
        {
            ClearPendingVoiceAdmissionForUid(primaryUid);
            // P1 #6: Re-verify active turn ownership inside _turnControlGate (canonical lock order
            // _turnControlGate -> _voiceCoordinator._gate) so a superseded Turn A can NEVER overwrite Turn B's plan!
            lock (_turnControlGate)
            {
                if (_activeTurn is { } cur && cur.Epoch == targetEpoch)
                    _voiceCoordinator.BindActiveTurnPlan(replacementGoal, targetEpoch, speechConfirmed: true, utteranceIds, segments);
            }
            return null;
        }
        if (!effectiveValid())
            return null;

        // Active turn finished or was preflight-revoked just before EnqueueSteering — start clean replacement turn
        // strictly anchored to targetEpoch (never borrowing a newer turn's epoch)!
        var replAdopted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<AgentTurnReport> replTask = SubmitTurnCoreAsync(
            replacementGoal,
            fromVoice: true,
            externalCt: CancellationToken.None,
            forceFreshCapture: false,
            voiceUtteranceId: primaryUid,
            allowCompoundRedirect: true,
            entryStillValid: effectiveValid,
            expectedEpochForFallback: targetEpoch,
            speechConfirmed: true,
            goalSegments: segments,
            goalUtteranceIds: utteranceIds,
            adoptedSignal: replAdopted);
        bool replOk = await replAdopted.Task.ConfigureAwait(false);
        if (!replOk)
        {
            _ = await replTask.ConfigureAwait(false);
            return null;
        }
        return WrapNullableTurnTask(replTask);
    }

    async Task ISingleTrackVoiceHost.OnCancelPartialRedirectAsync(long preAwaitEpoch, CancellationToken ct)
    {
        // P0 #1 partial `.redirect` hygiene: 0ms local cancel (0 cloud LLM calls), retaining 4-state EffectLedger!
        long? revoked = RevokePermitAndDetachBrakingHold(null, expectedTurnEpoch: preAwaitEpoch);
        if (revoked is { } validEpoch)
            await InterruptInternalAsync("voice_brake", discardSpeechHolds: false, expectedTurnEpoch: validEpoch, preserveAnonymousPartialBrake: true).ConfigureAwait(false);
    }

    Task ISingleTrackVoiceHost.OnStopAsync(
        VoiceRouterState originState,
        long preAwaitEpoch,
        Guid? originReviewId,
        IReadOnlyList<string> retiredUtteranceIds,
        CancellationToken ct) =>
        ((ISingleTrackVoiceHost)this).OnStopWithTriggerAsync(originState, preAwaitEpoch, originReviewId, retiredUtteranceIds, true, null, ct);

    async Task ISingleTrackVoiceHost.OnStopWithTriggerAsync(
        VoiceRouterState originState,
        long preAwaitEpoch,
        Guid? originReviewId,
        IReadOnlyList<string> retiredUtteranceIds,
        bool speechConfirmed,
        VoiceRouteTriggerContext? trigger,
        CancellationToken ct)
    {
        string? uid = trigger?.TriggerUid ?? (retiredUtteranceIds.Count > 0 ? retiredUtteranceIds[^1] : null);
        ClearPendingVoiceAdmissionForUid(uid);
        for (int i = 0; i < retiredUtteranceIds.Count; i++)
            MarkUtteranceResolved(retiredUtteranceIds[i]);

        if (originState == VoiceRouterState.ConfirmPending)
        {
            bool cancelledReview = false;
            lock (_turnControlGate)
            {
                if (_activeTurn is { } turn &&
                    turn.Epoch == preAwaitEpoch &&
                    turn.Review is { } pending &&
                    (!originReviewId.HasValue || pending.Prompt.Id == originReviewId.Value))
                {
                    if (!pending.Choice.TrySetResult(ActionReviewStatus.Cancelled))
                        pending.Invalidated = true;
                    cancelledReview = true;
                }
            }
            if (cancelledReview || HasActiveTurn)
            {
                long? revoked = TryRevokePreflightSteeringBrake(uid, callerClaimedAdmission: true)
                    ?? RevokePermitAndDetachBrakingHold(uid, BuildEffectiveEntryGuard(trigger), expectedTurnEpoch: preAwaitEpoch);
                if (revoked is { } validEpoch)
                    await InterruptInternalAsync("voice_brake", discardSpeechHolds: false, expectedTurnEpoch: validEpoch).ConfigureAwait(false);
                else
                    ReleaseVoiceHold(uid);
            }
            else
            {
                ReleaseVoiceHold(uid);
            }
            return;
        }

        if (originState == VoiceRouterState.Running || HasActiveTurn)
        {
            long? steeringRevoked = TryRevokePreflightSteeringBrake(uid, callerClaimedAdmission: true);
            long brakeTargetEpoch = steeringRevoked
                ?? (TryConsumePreflightFinalBrake(uid, out long pfEpoch, requiredEpoch: trigger?.PreflightTurnEpoch)
                    ? pfEpoch
                    : preAwaitEpoch);
            long? brakingEpoch = steeringRevoked
                ?? RevokePermitAndDetachBrakingHold(uid, BuildEffectiveEntryGuard(trigger), expectedTurnEpoch: brakeTargetEpoch);
            if (brakingEpoch is { } validEpoch)
                await InterruptInternalAsync("voice_brake", discardSpeechHolds: false, expectedTurnEpoch: validEpoch).ConfigureAwait(false);
            else
                ReleaseVoiceHold(uid);
            return;
        }

        // Idle `.stop`: clear deferred fragments, release hold, restore idle listening HUD with 0 LLM calls.
        lock (_voiceStateGate)
        {
            lock (_turnControlGate)
            {
                _unactedVoiceBuffer.Clear();
                _hasDeferredPreemptedVoiceFragments = false;
            }
        }
        ReleaseVoiceHold(uid);
        if (speechConfirmed)
            RestoreIdleListeningHudIfInactive();
    }

    Task<Task<AgentTurnReport?>?> ISingleTrackVoiceHost.OnConfirmPendingVoiceRunAsync(
        string finalText,
        IReadOnlyList<string> utteranceIds,
        IReadOnlyList<SingleTrackPlan.GoalSegment> segments,
        long preAwaitEpoch,
        Guid reviewId,
        ActionReviewVoiceMatch deterministicMatch,
        VoiceRouteTriggerContext? trigger,
        CancellationToken ct)
    {
        string? primaryUid = utteranceIds.Count == 1 ? utteranceIds[0] : trigger?.TriggerUid;
        long voiceGen = trigger is { VoiceGeneration: > 0 } ? trigger.VoiceGeneration : Volatile.Read(ref _voiceSessionGeneration);
        long expectedEpoch = trigger?.PreflightTurnEpoch ?? preAwaitEpoch;

        // Strict single-UID, near-field RMS, non-repaired transcript, and onset review binding enforcement!
        bool meetsAcousticConfirmGate =
            !string.IsNullOrEmpty(primaryUid) &&
            utteranceIds.Count == 1 &&
            trigger?.OnsetReviewId == reviewId &&
            trigger.UtteranceMetrics is { TranscriptRepaired: false } heard &&
            double.IsFinite(heard.PeakRms) &&
            heard.PeakRms >= _options.VadActiveTurnMinPeakRms;

        if (!meetsAcousticConfirmGate)
        {
            if (deterministicMatch.Kind == ActionReviewVoiceOutcomeKind.Cancel)
            {
                _telemetry.RecordEvent("action_review.voice_cancel_rejected_onset_mismatch", Snapshot.TurnId, new Dictionary<string, object?>
                {
                    ["review_id"] = reviewId.ToString(),
                    ["onset_review_id"] = trigger?.OnsetReviewId?.ToString() ?? "none"
                });
            }
            else if (trigger?.UtteranceMetrics is { } farMetrics &&
                     (!double.IsFinite(farMetrics.PeakRms) || farMetrics.PeakRms < _options.VadActiveTurnMinPeakRms))
            {
                _telemetry.RecordEvent(
                    "action_review.voice_ignored_far_field",
                    Snapshot.TurnId,
                    VoiceTelemetryPrivacy.BuildActionReviewFarFieldIgnoredFields(finalText, farMetrics.PeakRms, _telemetry.KeepText));
            }
            ReleaseVoiceHoldsForUtterances(utteranceIds, primaryUid);
            return Task.FromResult<Task<AgentTurnReport?>?>(null);
        }

        string? updatedLiveTranscript = null;
        bool wakeContinuation = false;

        if (deterministicMatch.Kind == ActionReviewVoiceOutcomeKind.Approve)
        {
            lock (_turnControlGate)
            {
                if (_activeTurn is { } turn &&
                    turn.Epoch == expectedEpoch &&
                    Volatile.Read(ref _voiceSessionGeneration) == voiceGen &&
                    turn.Review is { Visible: true, Invalidated: false } pending &&
                    pending.Prompt.Id == reviewId &&
                    string.Equals(pending.VoiceUid, primaryUid, StringComparison.Ordinal) &&
                    pending.VoiceGeneration == voiceGen)
                {
                    ReviewActionKind kind = pending.Prompt.Target.Kind;
                    bool kindMatches = kind == ReviewActionKind.Pacing
                        ? deterministicMatch.ApprovedActionKind.HasValue
                        : kind != ReviewActionKind.Payment && deterministicMatch.ApprovedActionKind == kind;
                    if (kindMatches)
                        pending.Respond(reviewId, approve: true);
                }
            }
            ReleaseVoiceHoldsForUtterances(utteranceIds, primaryUid);
            if (!string.IsNullOrEmpty(primaryUid))
                MarkUtteranceResolved(primaryUid);
            return Task.FromResult<Task<AgentTurnReport?>?>(null);
        }

        // PR #196: Cancel or spoken correction on Confirm Gate dismisses/invalidates the pending review
        // WITHOUT calling BrakeVoice or revoking ExecutionPermit, updating SingleTrackPlan FIRST under
        // canonical lock order `_turnControlGate -> _voiceCoordinator._gate` so the next continuation
        // round delivers `[Action review]` + `[Updated goal]` to the LLM cleanly!
        ActionReviewStatus targetStatus = deterministicMatch.Kind == ActionReviewVoiceOutcomeKind.Cancel
            ? ActionReviewStatus.Cancelled
            : ActionReviewStatus.Invalidated;

        // PR #196 R1 P1#1 & P1#6: Atomically win Choice.TrySetResult FIRST inside `_turnControlGate` before
        // touching SingleTrackPlan (so a voice Final that loses the race to UI Approve/Cancel NEVER pollutes
        // the plan!), and pass turn.EffectiveUserInput so mid-text-turn voice enablement still marks IsDirty!
        lock (_turnControlGate)
        {
            if (_activeTurn is { } turn &&
                turn.Epoch == expectedEpoch &&
                Volatile.Read(ref _voiceSessionGeneration) == voiceGen &&
                turn.Review is { Visible: true, Invalidated: false } pending &&
                pending.Prompt.Id == reviewId &&
                string.Equals(pending.VoiceUid, primaryUid, StringComparison.Ordinal) &&
                pending.VoiceGeneration == voiceGen &&
                pending.ResolveFromVoice(reviewId, targetStatus))
            {
                wakeContinuation = true;
                if (_voiceCoordinator.TryApplyInFlightRunForEpoch(
                    expectedEpoch,
                    finalText,
                    speechConfirmed: true,
                    utteranceIds,
                    segments,
                    voiceGen,
                    out string updatedGoal,
                    out _,
                    out bool planDirty,
                    existingDispatchedGoal: turn.EffectiveUserInput))
                {
                    updatedLiveTranscript = updatedGoal;
                    if (!planDirty)
                    {
                        turn.SpeechConfirmedForDispatchedGoal = true;
                        turn.EffectiveUserInput = updatedGoal;
                        if (!string.IsNullOrEmpty(primaryUid))
                            turn.EffectiveUtteranceId = primaryUid;
                    }
                }
            }
        }

        ReleaseVoiceHoldsForUtterances(utteranceIds, primaryUid);
        if (!string.IsNullOrEmpty(primaryUid))
            MarkUtteranceResolved(primaryUid);
        if (updatedLiveTranscript is not null)
        {
            string liveGoal = updatedLiveTranscript;
            UpdateSnapshotIf(() => TurnEpoch == expectedEpoch, s => s with { LiveTranscript = liveGoal });
        }
        if (wakeContinuation)
            WakeContinuationSpeechHoldWaiter();

        return Task.FromResult<Task<AgentTurnReport?>?>(null);
    }

    Task ISingleTrackVoiceHost.OnConfirmPendingFinalAsync(
        string finalText,
        string? utteranceId,
        Guid reviewId,
        ActionReviewVoiceMatch deterministicMatch,
        CancellationToken ct) =>
        ((ISingleTrackVoiceHost)this).OnConfirmPendingFinalWithTriggerAsync(finalText, utteranceId, reviewId, deterministicMatch, null, ct);

    Task ISingleTrackVoiceHost.OnConfirmPendingFinalWithTriggerAsync(
        string finalText,
        string? utteranceId,
        Guid reviewId,
        ActionReviewVoiceMatch deterministicMatch,
        VoiceRouteTriggerContext? trigger,
        CancellationToken ct)
    {
        long epoch = trigger?.PreflightTurnEpoch ?? TurnEpoch;
        long voiceGen = trigger is { VoiceGeneration: > 0 } ? trigger.VoiceGeneration : Volatile.Read(ref _voiceSessionGeneration);
        _ = TryHandleReviewFinal(finalText, utteranceId, trigger?.UtteranceMetrics, epoch, voiceGen);
        return Task.CompletedTask;
    }

    async Task<Task<AgentTurnReport?>?> ISingleTrackVoiceHost.OnConfirmPendingRedirectAsync(
        string replacementGoal,
        IReadOnlyList<string> utteranceIds,
        IReadOnlyList<SingleTrackPlan.GoalSegment> segments,
        long preAwaitEpoch,
        Guid reviewId,
        VoiceRouteTriggerContext? trigger,
        CancellationToken ct)
    {
        string? primaryUid = trigger?.TriggerUid ?? (utteranceIds.Count > 0 ? utteranceIds[^1] : null);
        // Far-field RMS guard: never let faint background chatter invalidate a visible Confirm Gate card!
        if (!CreateVoiceRouter().Policy.AllowsBasePeak(trigger?.UtteranceMetrics?.PeakRms))
        {
            ReleaseVoiceHoldsForUtterances(utteranceIds, primaryUid);
            return null;
        }

        lock (_turnControlGate)
        {
            if (_activeTurn is { } turn &&
                turn.Epoch == preAwaitEpoch &&
                turn.Review is { } pending &&
                pending.Prompt.Id == reviewId)
            {
                pending.Invalidated = true;
                pending.Choice.TrySetResult(ActionReviewStatus.Invalidated);
            }
        }
        return await ((ISingleTrackVoiceHost)this)
            .StartRedirectConfirmedAsync(replacementGoal, utteranceIds, segments, preAwaitEpoch, isFallbackVerdict: false, trigger, ct)
            .ConfigureAwait(false);
    }

    void ISingleTrackVoiceHost.OnInFlightGoalUpdated(
        long turnEpoch,
        string updatedGoal,
        bool speechConfirmed,
        bool isDirty,
        IReadOnlyList<string> utteranceIds,
        VoiceRouteTriggerContext? trigger)
    {
        string? uid = trigger?.TriggerUid ?? (utteranceIds.Count > 0 ? utteranceIds[^1] : null);
        lock (_turnControlGate)
        {
            if (_activeTurn is { } cur && cur.Epoch == turnEpoch)
            {
                // P0 #3: ONLY flip SpeechConfirmedForDispatchedGoal when the confirmed Final literally matches
                // the ALREADY-dispatched goal (!isDirty). If the confirmed Final revised the goal (isDirty == true,
                // e.g. "发100" -> "发1000"), keep SpeechConfirmedForDispatchedGoal == false for the old step so
                // old SSE irreversible actions stay blocked until the revised dirty continuation actually runs!
                // P1 #6: Do NOT eagerly overwrite EffectiveUserInput while isDirty == true (Wait for actual dirty commit).
                if (!isDirty)
                {
                    if (speechConfirmed)
                        cur.SpeechConfirmedForDispatchedGoal = true;
                    cur.EffectiveUserInput = updatedGoal;
                    if (!string.IsNullOrEmpty(uid))
                        cur.EffectiveUtteranceId = uid;
                }
            }
        }
        if (speechConfirmed)
        {
            ReleaseVoiceHoldsForUtterances(utteranceIds, uid);
            UpdateSnapshotIf(
                () => TurnEpoch == turnEpoch,
                s => s with { LiveTranscript = updatedGoal });
        }
        WakeContinuationSpeechHoldWaiter();
    }

    Task ISingleTrackVoiceHost.OnConfirmedWaitHoldReleaseAsync(
        IReadOnlyList<string> utteranceIds,
        VoiceRouteTriggerContext? trigger,
        CancellationToken ct)
    {
        ReleaseVoiceHoldsForUtterances(utteranceIds, trigger?.TriggerUid);
        return Task.CompletedTask;
    }

    void ISingleTrackVoiceHost.OnStaleTriggerDiscarded(
        IReadOnlyList<string> utteranceIds,
        VoiceRouteTriggerContext? trigger) =>
        ReleaseVoiceHoldsForUtterances(utteranceIds, trigger?.TriggerUid);

    Task ISingleTrackVoiceHost.OnCompletedFinalSuppressedAsync(
        string goal,
        IReadOnlyList<string> utteranceIds,
        VoiceRouteTriggerContext? trigger,
        CancellationToken ct)
    {
        ReleaseVoiceHoldsForUtterances(utteranceIds, trigger?.TriggerUid);
        RestoreIdleListeningHudIfInactive();
        return Task.CompletedTask;
    }

    Task ISingleTrackVoiceHost.OnAmbientConsumedAsync(
        string text,
        LiveSpeakerHint speaker,
        bool speechConfirmed,
        VoiceRouteTriggerContext? trigger,
        CancellationToken ct)
    {
        ReleaseVoiceHoldsForUtterances(null, trigger?.TriggerUid);
        if (speechConfirmed)
            RestoreIdleListeningHudIfInactive();
        return Task.CompletedTask;
    }

    async Task ISingleTrackVoiceHost.OnCancelUnconfirmedTurnAsync(long preAwaitEpoch, CancellationToken ct)
    {
        long? revoked = RevokePermitAndDetachBrakingHold(null, expectedTurnEpoch: preAwaitEpoch);
        if (revoked is { } validEpoch)
            await InterruptInternalAsync("empty_final_cancel_unconfirmed", discardSpeechHolds: false, expectedTurnEpoch: validEpoch).ConfigureAwait(false);
    }

    private void ReleaseVoiceHoldsForUtterances(
        IReadOnlyList<string>? utteranceIds,
        string? primaryUid = null,
        bool wakeContinuationHold = true)
    {
        bool releasedPrimary = false;
        if (utteranceIds is not null)
        {
            for (int i = 0; i < utteranceIds.Count; i++)
            {
                string uid = utteranceIds[i];
                if (string.IsNullOrEmpty(uid))
                    continue;
                if (string.Equals(uid, primaryUid, StringComparison.Ordinal))
                    releasedPrimary = true;
                ReleaseVoiceHold(uid, wakeContinuationHold: wakeContinuationHold);
            }
        }
        if (!releasedPrimary && !string.IsNullOrEmpty(primaryUid))
            ReleaseVoiceHold(primaryUid, wakeContinuationHold: wakeContinuationHold);
    }

    // P1 #1 (R3): Acquire ONLY leaf _speculativeGate (NEVER _voiceStateGate!) so BuildEffectiveEntryGuard
    // preserves strict canonical lock hierarchy `_voiceStateGate -> _turnControlGate -> _speculativeGate`
    // even when invoked under `_turnControlGate` inside EnqueueSteering!
    private bool IsUtteranceCancelled(string? uid)
    {
        if (string.IsNullOrWhiteSpace(uid))
            return false;
        lock (_speculativeGate)
            return _voiceUtteranceLedger.Contains(uid.Trim(), VoiceUtteranceFlags.Cancelled);
    }

    private bool IsUtteranceRetiredOrCancelled(string? uid)
    {
        if (string.IsNullOrWhiteSpace(uid))
            return false;
        string clean = uid.Trim();
        lock (_speculativeGate)
        {
            return _voiceUtteranceLedger.Contains(clean, VoiceUtteranceFlags.Resolved) ||
                   _voiceUtteranceLedger.Contains(clean, VoiceUtteranceFlags.Cancelled) ||
                   _voiceUtteranceLedger.Contains(clean, VoiceUtteranceFlags.Superseded);
        }
    }

    private void CancelUnconfirmedActiveTurnOnVoiceEnd(string reason)
    {
        long? unconfirmedEpoch = null;
        List<TaskCompletionSource<bool>>? waiters = null;
        lock (_turnControlGate)
        {
            if (_activeTurn is { SpeechConfirmedForDispatchedGoal: false } turn)
            {
                unconfirmedEpoch = turn.Epoch;
                turn.AcceptingSteering = false;
                waiters = turn.Permit.RevokeDetachingWaiters();
            }
        }
        ExecutionPermit.ResumeWaiters(waiters);
        if (unconfirmedEpoch is { } ep)
            _ = InterruptInternalAsync(reason, discardSpeechHolds: false, expectedTurnEpoch: ep);
    }

    private void RestoreIdleListeningHudIfInactive()
    {
        if (HasActiveTurn)
            return;
        bool activeVoice;
        bool muted;
        lock (_voiceStateGate)
        {
            _transcriptBuffer = string.Empty;
            activeVoice = _voiceSessionActive;
            muted = _voiceMuted;
        }
        _transcriptFeedback.Clear();
        UpdateSnapshotIf(
            () => !HasActiveTurn,
            s => s with
            {
                State = activeVoice ? AgentSessionState.Listening : AgentSessionState.Idle,
                StatusText = activeVoice ? (muted ? "已静音" : "正在聆听…") : "Ready",
                LiveTranscript = string.Empty,
                VoiceActive = activeVoice
            });
    }

    private bool IsTriggerStillValid(VoiceRouteTriggerContext? trigger)
    {
        if (trigger is null)
            return true;
        if (trigger.VoiceGeneration > 0 && Volatile.Read(ref _voiceSessionGeneration) != trigger.VoiceGeneration)
            return false;
        return trigger.EntryStillValid is null || trigger.EntryStillValid();
    }

    private Func<bool> BuildEffectiveEntryGuard(
        VoiceRouteTriggerContext? trigger,
        string? primaryUid = null,
        bool speechConfirmed = true)
    {
        long capturedGen = trigger is { VoiceGeneration: > 0 }
            ? trigger.VoiceGeneration
            : Volatile.Read(ref _voiceSessionGeneration);
        Func<bool>? inner = trigger?.EntryStillValid;
        return () =>
        {
            if (Volatile.Read(ref _voiceSessionGeneration) != capturedGen)
                return false;
            if (inner is not null && !inner())
                return false;
            // P1 #5: Re-verify UID retirement/cancellation INSIDE SubmitTurnCoreAsync's adoption critical section
            // (respecting canonical lock order _voiceStateGate -> _turnControlGate -> _speculativeGate)!
            if (!string.IsNullOrEmpty(primaryUid))
            {
                if (speechConfirmed)
                {
                    if (IsUtteranceCancelled(primaryUid))
                        return false;
                }
                else
                {
                    if (IsUtteranceRetiredOrCancelled(primaryUid))
                        return false;
                }
            }
            // #190 P1: Re-check live editor focus / IME composition inside SubmitTurnCoreAsync adoption
            // so a late post-await unconfirmed Partial can NEVER hijack active user typing!
            if (!speechConfirmed)
            {
                try
                {
                    if (IsTextComposingProvider?.Invoke() == true)
                        return false;
                }
                catch { }
            }
            return true;
        };
    }

    private static async Task<AgentTurnReport?> WrapNullableTurnTask(Task<AgentTurnReport> task) =>
        await task.ConfigureAwait(false);

    /// <summary>
    /// P0 #184 Unconfirmed Partial Irreversible Action Gate (independent of Enterprise Guardrail):
    /// blocks irreversible external submissions while live speech has not yet reached <c>speechConfirmed == true</c>,
    /// allowing only verified browser address-bar navigation.
    /// </summary>
    internal bool IsBlockedForUnconfirmedPartialTurn(
        WireCommand command,
        CapturedFrame? activeFrame,
        string? focusedUiSummary,
        out string reason)
    {
        reason = string.Empty;
        IReadOnlyCollection<string> held = _desktop.HeldInputs;
        bool altHeld = HasHeldNormalizedModifier(held, "alt");
        bool ctrlHeld = HasHeldNormalizedModifier(held, "ctrl");
        bool shiftHeld = HasHeldNormalizedModifier(held, "shift");

        switch (command.Action)
        {
            case ConfirmAction:
                reason = "Confirm review is deferred until live speech finishes.";
                return true;

            case TextAction textAction:
                if (textAction.Literal.Contains('\n', StringComparison.Ordinal) ||
                    textAction.Literal.Contains('\r', StringComparison.Ordinal))
                {
                    reason = "Embedded newline text input is deferred while live speech is still unconfirmed.";
                    return true;
                }
                return false;

            case PressKeysAction press:
                return IsIrreversibleSingleKey(press.Key, altHeld, ctrlHeld, shiftHeld, activeFrame, focusedUiSummary, out reason);

            case HoldAction hold:
                // P0 #4: HoldAction on Return/Enter/Delete/irreversible chord keys must be gated identically to PressKeysAction!
                return IsIrreversibleSingleKey(hold.Target, altHeld, ctrlHeld, shiftHeld, activeFrame, focusedUiSummary, out reason);

            case HotkeyAction hotkey:
            {
                string rawChord = (hotkey.Chord ?? string.Empty).Trim().ToLowerInvariant();
                if (rawChord.Length == 0)
                    return false;
                string[] parts = rawChord.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                bool hasAlt = altHeld;
                bool hasCtrl = ctrlHeld;
                bool hasShift = shiftHeld;
                string? mainKey = null;
                for (int i = 0; i < parts.Length; i++)
                {
                    string tok = NormalizeKeyToken(parts[i]);
                    if (tok == "alt") hasAlt = true;
                    else if (tok == "ctrl") hasCtrl = true;
                    else if (tok == "shift") hasShift = true;
                    else if (tok != "win") mainKey = tok;
                }

                if (mainKey is "return" or "delete")
                {
                    reason = $"Irreversible shortcut ({rawChord}) is deferred while live speech is still unconfirmed.";
                    return true;
                }
                // Outlook Send (Alt+S), Close window/tab (Alt+F4, Ctrl+W, Ctrl+F4), Delete/Trash (Ctrl+D, Shift+Delete):
                if ((hasAlt && mainKey is "s" or "f4") ||
                    (hasCtrl && mainKey is "w" or "f4" or "d") ||
                    (hasShift && mainKey is "delete"))
                {
                    reason = $"Irreversible shortcut ({rawChord}) is deferred while live speech is still unconfirmed.";
                    return true;
                }
                return false;
            }

            default:
                return false;
        }
    }

    private bool IsIrreversibleSingleKey(
        string? rawKey,
        bool altHeld,
        bool ctrlHeld,
        bool shiftHeld,
        CapturedFrame? activeFrame,
        string? focusedUiSummary,
        out string reason)
    {
        reason = string.Empty;
        string k = NormalizeKeyToken(rawKey);
        if (k == "return")
        {
            if (!altHeld && !ctrlHeld && !shiftHeld && IsVerifiedBrowserAddressBarContext(activeFrame, focusedUiSummary))
                return false;
            reason = "Enter/Return submission is deferred while live speech is still unconfirmed.";
            return true;
        }
        if (k == "delete")
        {
            reason = "Delete key action is deferred while live speech is still unconfirmed.";
            return true;
        }
        if ((altHeld && k is "s" or "f4") || (ctrlHeld && k is "w" or "f4" or "d"))
        {
            reason = $"Irreversible modified key ({k}) is deferred while live speech is still unconfirmed.";
            return true;
        }
        return false;
    }

    // P0 #3: Mirrors DesktopActions.TryResolveKey (DesktopActions.cs:2564-2595) 1:1 so NO alias (e.g. forwarddelete,
    // opt, roption, rcontrol) can ever bypass the unconfirmed partial irreversible action gate!
    private static string NormalizeKeyToken(string? raw)
    {
        string k = (raw ?? string.Empty).Trim().ToLowerInvariant();
        return k switch
        {
            "enter" or "return" or "numpadenter" or "kp_enter" or "keypad_enter" or "kpenter" => "return",
            "del" or "delete" or "forwarddelete" or "kp_delete" => "delete",
            "alt" or "lalt" or "ralt" or "menu" or "lmenu" or "rmenu" or "option" or "opt" or "roption" => "alt",
            "ctrl" or "control" or "lctrl" or "rctrl" or "lcontrol" or "rcontrol" => "ctrl",
            "shift" or "lshift" or "rshift" => "shift",
            "win" or "windows" or "cmd" or "command" or "meta" or "super" or "lwin" or "rwin" => "win",
            _ => k
        };
    }

    private static bool HasHeldNormalizedModifier(IReadOnlyCollection<string> held, string canonicalModifier)
    {
        if (held is null || held.Count == 0)
            return false;
        foreach (string item in held)
        {
            if (string.Equals(NormalizeKeyToken(item), canonicalModifier, StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    private async Task<string?> CaptureLiveFocusedUiForUnconfirmedGateAsync(
        WireCommand cmd,
        string? fallbackFocusedUi,
        CancellationToken ct)
    {
        bool mayExemptBrowserReturn = cmd.Action switch
        {
            PressKeysAction p => NormalizeKeyToken(p.Key) == "return",
            HoldAction h => NormalizeKeyToken(h.Target) == "return",
            _ => false
        };
        if (!mayExemptBrowserReturn)
            return fallbackFocusedUi;
        if (!ScreenAccessEnabled)
            return null;
        try
        {
            // P0 #4: Always inspect LIVE focus right before Return/Enter on an unconfirmed partial turn!
            return await _desktop.InspectFocusedUiAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { throw; }
        catch
        {
            // Fail closed when live focus cannot be verified!
            return null;
        }
    }

    private bool IsVerifiedBrowserAddressBarContext(CapturedFrame? activeFrame, string? focusedUiSummary)
    {
        string app = (activeFrame?.ActiveApp ?? _desktop.ActiveAppName ?? string.Empty).Trim().ToLowerInvariant();
        bool isBrowser = app.Contains("edge", StringComparison.Ordinal) ||
                         app.Contains("chrome", StringComparison.Ordinal) ||
                         app.Contains("firefox", StringComparison.Ordinal) ||
                         app.Contains("brave", StringComparison.Ordinal) ||
                         app.Contains("arc", StringComparison.Ordinal) ||
                         app.Contains("msedge", StringComparison.Ordinal);
        if (!isBrowser || string.IsNullOrWhiteSpace(focusedUiSummary))
            return false;

        // P0 #4: Strictly parse ONLY the live `Focused: <Role> "<Name>"` line (NEVER match Window title like
        // "Address book" or background Controls list!). Require Edit/ComboBox role + known browser address-bar name.
        string? focusedLine = null;
        foreach (string rawLine in focusedUiSummary.Split('\n'))
        {
            string line = rawLine.Trim();
            if (line.StartsWith("Focused:", StringComparison.OrdinalIgnoreCase))
            {
                focusedLine = line["Focused:".Length..].Trim();
                break;
            }
        }
        if (focusedLine is null)
            return false;

        bool isEditableRole =
            focusedLine.StartsWith("Edit ", StringComparison.OrdinalIgnoreCase) ||
            focusedLine.StartsWith("ComboBox ", StringComparison.OrdinalIgnoreCase);
        if (!isEditableRole)
            return false;

        int firstQuote = focusedLine.IndexOf('"');
        int secondQuote = firstQuote >= 0 ? focusedLine.IndexOf('"', firstQuote + 1) : -1;
        if (firstQuote < 0 || secondQuote <= firstQuote + 1)
            return false;

        string controlName = focusedLine[(firstQuote + 1)..secondQuote].Trim().ToLowerInvariant();
        return controlName is "address and search bar" or "address bar" or "omnibox"
                   or "search or enter address" or "search or enter web address"
                   or "地址和搜索栏" or "地址栏"
               || controlName.Contains("address and search bar", StringComparison.Ordinal)
               || controlName.Contains("search with", StringComparison.Ordinal) && controlName.Contains("enter address", StringComparison.Ordinal)
               || controlName.Contains("地址和搜索栏", StringComparison.Ordinal);
    }

    private void MarkUtterancesResolved(IReadOnlyList<string> utteranceIds)
    {
        if (utteranceIds is null || utteranceIds.Count == 0)
            return;
        for (int i = 0; i < utteranceIds.Count; i++)
            MarkUtteranceResolved(utteranceIds[i]);
    }

    private void RaiseVoiceTurnCompletedOnce(TurnRunState turn, AgentTurnReport report)
    {
        if (!turn.FromVoice)
            return;
        if (Interlocked.Exchange(ref turn.VoiceCompletionNotified, 1) != 0)
            return;
        VoiceTurnCompleted?.Invoke(report);
    }
}
