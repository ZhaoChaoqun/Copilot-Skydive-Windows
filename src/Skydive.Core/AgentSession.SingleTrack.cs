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
        string frontmostApp,
        CancellationToken ct)
    {
        if (VoiceRouterOverrideForTesting is { } testOverride)
            return testOverride(input, frontmostApp, ct);

        if (_cloudDecision is { IsActive: true } sidecar)
            return sidecar.RouteAsync(input, frontmostApp, ct);

        return Task.FromResult(CloudDecisionSidecar.DeterministicFallbackRoute(input, reason: "router_disabled"));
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
        lock (_turnControlGate)
        {
            epoch = TurnEpoch;
            if (_activeTurn?.Review is { Visible: true, Invalidated: false } visibleReview)
            {
                routerState = VoiceRouterState.ConfirmPending;
                activeReviewId = visibleReview.Prompt.Id;
                reviewOnsetUid = visibleReview.VoiceUid;
            }
            else if (_activeTurn is not null)
            {
                routerState = VoiceRouterState.Running;
            }
            else
            {
                routerState = VoiceRouterState.Idle;
            }
        }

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
            IsTextComposing: false);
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

    async Task<Task<AgentTurnReport?>?> ISingleTrackVoiceHost.StartRunFromIdleAsync(
        string goal,
        IReadOnlyList<string> utteranceIds,
        IReadOnlyList<SingleTrackPlan.GoalSegment> segments,
        bool speechConfirmed,
        long preAwaitEpoch,
        VoiceRouteTriggerContext? trigger,
        CancellationToken ct)
    {
        if (!IsTriggerStillValid(trigger))
            return null;
        if (trigger?.PreflightTurnEpoch is { } frozenIdleEpoch && frozenIdleEpoch != preAwaitEpoch)
            return null;

        string? primaryUid = trigger?.TriggerUid ?? (utteranceIds.Count > 0 ? utteranceIds[^1] : null);
        if (speechConfirmed && !string.IsNullOrEmpty(primaryUid))
            ReleaseVoiceHold(primaryUid);

        long expectedSubmitEpoch = trigger?.PreflightTurnEpoch ?? preAwaitEpoch;
        var adoptedSignal = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<AgentTurnReport> turnTask = SubmitTurnCoreAsync(
            goal,
            fromVoice: true,
            externalCt: CancellationToken.None,
            forceFreshCapture: false,
            voiceUtteranceId: primaryUid,
            entryStillValid: BuildEffectiveEntryGuard(trigger),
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
        Func<bool> effectiveValid = BuildEffectiveEntryGuard(trigger);
        long targetEpoch = trigger?.PreflightTurnEpoch ?? preAwaitEpoch;
        if (trigger?.PreflightTurnEpoch is { } frozenRedirectEpoch && frozenRedirectEpoch != preAwaitEpoch)
        {
            ReleaseVoiceHold(primaryUid);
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
            ReleaseVoiceHold(primaryUid, wakeContinuationHold: false);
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
        ReleaseVoiceHold(primaryUid);
        if (steered)
        {
            ClearPendingVoiceAdmissionForUid(primaryUid);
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
                    turn.Permit.InvalidateApprovedDispatch();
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
        lock (_turnControlGate)
        {
            if (_activeTurn is { } turn &&
                turn.Epoch == preAwaitEpoch &&
                turn.Review is { } pending &&
                pending.Prompt.Id == reviewId)
            {
                turn.Permit.InvalidateApprovedDispatch();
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
        IReadOnlyList<string> utteranceIds,
        VoiceRouteTriggerContext? trigger)
    {
        string? uid = trigger?.TriggerUid ?? (utteranceIds.Count > 0 ? utteranceIds[^1] : null);
        lock (_turnControlGate)
        {
            if (_activeTurn is { } cur && cur.Epoch == turnEpoch)
            {
                cur.EffectiveUserInput = updatedGoal;
                if (!string.IsNullOrEmpty(uid))
                    cur.EffectiveUtteranceId = uid;
            }
        }
        if (speechConfirmed)
        {
            ReleaseVoiceHold(uid);
            UpdateSnapshotIf(
                () => TurnEpoch == turnEpoch && HasActiveTurn,
                s => s with { LiveTranscript = updatedGoal });
        }
        WakeContinuationSpeechHoldWaiter();
    }

    Task ISingleTrackVoiceHost.OnCompletedFinalSuppressedAsync(
        string goal,
        IReadOnlyList<string> utteranceIds,
        VoiceRouteTriggerContext? trigger,
        CancellationToken ct)
    {
        string? uid = trigger?.TriggerUid ?? (utteranceIds.Count > 0 ? utteranceIds[^1] : null);
        ReleaseVoiceHold(uid);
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
        string? uid = trigger?.TriggerUid;
        ReleaseVoiceHold(uid);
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

    private Func<bool> BuildEffectiveEntryGuard(VoiceRouteTriggerContext? trigger)
    {
        long capturedGen = trigger is { VoiceGeneration: > 0 }
            ? trigger.VoiceGeneration
            : Volatile.Read(ref _voiceSessionGeneration);
        Func<bool>? inner = trigger?.EntryStillValid;
        return () => Volatile.Read(ref _voiceSessionGeneration) == capturedGen && (inner is null || inner());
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
        switch (command.Action)
        {
            case TextAction textAction:
                if (textAction.Literal.Contains('\n', StringComparison.Ordinal) ||
                    textAction.Literal.Contains('\r', StringComparison.Ordinal))
                {
                    reason = "Embedded newline text input is deferred while live speech is still unconfirmed.";
                    return true;
                }
                return false;

            case PressKeysAction press:
            {
                string k = (press.Key ?? string.Empty).Trim().ToLowerInvariant();
                if (k is "return" or "enter" or "numpadenter")
                {
                    if (IsVerifiedBrowserAddressBarContext(activeFrame, focusedUiSummary))
                        return false;
                    reason = "Enter/Return submission is deferred while live speech is still unconfirmed.";
                    return true;
                }
                if (k is "delete" or "del")
                {
                    reason = "Delete key action is deferred while live speech is still unconfirmed.";
                    return true;
                }
                return false;
            }

            case HotkeyAction hotkey:
            {
                string chord = (hotkey.Chord ?? string.Empty).Trim().ToLowerInvariant();
                if (chord.Contains("return", StringComparison.Ordinal) ||
                    chord.Contains("enter", StringComparison.Ordinal) ||
                    chord.Contains("delete", StringComparison.Ordinal) ||
                    chord is "alt+f4" or "ctrl+w" or "ctrl+f4" or "shift+delete" or "ctrl+d")
                {
                    reason = $"Irreversible shortcut ({chord}) is deferred while live speech is still unconfirmed.";
                    return true;
                }
                return false;
            }

            default:
                return false;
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

        // Require verified UIA address/URL bar focus (never exempt generic browser webmail/chat/form inputs!).
        string lower = focusedUiSummary.ToLowerInvariant();
        return lower.Contains("address", StringComparison.Ordinal) ||
               lower.Contains("地址", StringComparison.Ordinal) ||
               lower.Contains("omnibox", StringComparison.Ordinal) ||
               lower.Contains("url", StringComparison.Ordinal);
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
