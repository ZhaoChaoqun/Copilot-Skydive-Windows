namespace Skydive.Core;

public sealed partial class AgentSession
{
    private const string DecisionTrigger = "cloud_decision";
    private const string LivePartialNotice =
        "[Live partial: the speaker has not finished. Plan only the explicit request. Do not infer missing details or submit anything.]";

    private sealed record DecisionOnset(string Uid, long VoiceGeneration, long Epoch, long AccessRevision,
        long ClearRevision, ulong MemoryRevision, LiveFocusIdentity Focus, uint InputTick);

    private sealed record DecisionPlan(DecisionOnset Onset, CloudDecisionSidecar.Proposal Proposal, string Prompt);

    private DecisionOnset? _decisionOnset;
    private bool _requireFreshDecisionOnset;
    private long _decisionAccessRevision;

    private bool IsCloudDecisionEffectivelyActive =>
        !IsActiveSpeakerAdmissionEnabled && _cloudDecision is { IsActive: true };

    private bool AwaitingDecisionPredecessorLocked => IsCloudDecisionEffectivelyActive &&
        (_preemptedUtteranceIds.Count != 0 || _pendingAnonymousPreemptedFinalCount != 0);

    private void AbandonFailedDecisionChainLocked(string? uid)
    {
        if (!AwaitingDecisionPredecessorLocked || uid is null || !_preemptedUtteranceIds.Contains(uid))
            return;
        // A missing middle segment could have been a stop. Do not replay either
        // side as a command or keep the next independent utterance waiting forever.
        lock (_turnControlGate)
        {
            _cloudDecision?.Reset();
            _decisionOnset = null;
            // The dropped suffix may still arrive without an item ID.
            _requireFreshDecisionOnset = true;
            RetirePendingSpeechLocked();
            _unactedVoiceBuffer.Clear();
            _hasDeferredPreemptedVoiceFragments = false;
        }
        TryCancel(DetachSpeechStoppedWatchdogLocked());
        ClearPrefetchedFrame();
        _transcriptFeedback.Clear();
    }

    private DecisionOnset? CaptureDecisionOnset(string? uid, bool held)
    {
        if (IsActiveSpeakerAdmissionEnabled ||
            _cloudDecision is not { IsActive: true } || uid is null || (_options.PushToTalkEnabled && !held) ||
            !_options.SpeculativePartialAsrEnabled || !_model.SupportsSpeculativeResponses ||
            !ScreenAccessEnabled || !DesktopControlEnabled || HasActiveTurn || IsPromotingSpeculative)
            return null;
        long generation = Volatile.Read(ref _voiceSessionGeneration);
        long epoch = TurnEpoch;
        long access = Volatile.Read(ref _decisionAccessRevision);
        uint tick = _desktop.GetLastInputTick();
        if (tick == 0 || _desktop.IsInUnstableDisplayTransition ||
            TryCaptureLiveFocusSnapshot() is not { IsValid: true, DisplayHandle: not 0 } focus)
            return null;
        return new(uid, generation, epoch, access, CurrentDesktopClearRevision, MemoryRevision, focus, tick);
    }

    private bool DecisionDesktopCurrent(DecisionOnset onset, CloudDecisionSidecar.Proposal proposal) =>
        !_disposed && _cloudDecision is { IsActive: true } && _cloudDecision.IsSameForeground(proposal) &&
        !_desktop.IsInUnstableDisplayTransition && _desktop.HeldInputs.Count == 0 &&
        FocusMatches(onset.Focus) && _desktop.GetLastInputTick() == onset.InputTick &&
        ScreenAccessEnabled && DesktopControlEnabled && onset.AccessRevision == Volatile.Read(ref _decisionAccessRevision) &&
        onset.ClearRevision == CurrentDesktopClearRevision && onset.MemoryRevision == MemoryRevision;

    // An equivalent trailing fragment is not enough: every earlier Final must still
    // exist in the same order, with the same identity and exact text, at adoption.
    private bool DecisionPrefixMatchesLocked(CloudDecisionSidecar.Proposal? proposal, bool hasDeferred)
    {
        if (!hasDeferred)
            return proposal is null || proposal.Predecessors.Length == 0;
        if (proposal is null || proposal.Predecessors.Length != _unactedVoiceBuffer.Count)
            return false;
        for (int i = 0; i < proposal.Predecessors.Length; i++)
        {
            var entry = _unactedVoiceBuffer.Entries[i];
            if (proposal.Predecessors[i] != (entry.UtteranceId, entry.Text))
                return false;
        }
        return true;
    }

    // Called with voice -> turn ownership. No outbound work or desktop probes under these locks.
    private bool OwnsDecisionSpeechLocked(DecisionOnset onset, CloudDecisionSidecar.Proposal proposal, bool allowStopped) =>
        !_disposed && _voiceSessionActive && !_voiceMuted && _voiceSessionGeneration == onset.VoiceGeneration &&
        ReferenceEquals(onset, _decisionOnset) && TurnEpoch == onset.Epoch &&
        onset.AccessRevision == Volatile.Read(ref _decisionAccessRevision) &&
        _activeTurn is null && !IsPromotingSpeculative && !HasAnyVoiceHoldsLocked() &&
        ((_voiceUtteranceActive && !_awaitingVoiceUtteranceFinal) || (allowStopped && _awaitingVoiceUtteranceFinal)) &&
        !AwaitingDecisionPredecessorLocked &&
        _activeVoiceTelemetryUtteranceId == proposal.Uid && _activeUtteranceId == proposal.Uid &&
        onset.Uid == proposal.Uid && IsVoiceCommandAdmitted(proposal.Uid) && !IsUtteranceResolved(proposal.Uid) &&
        !_cancelledUtteranceIds.Contains(proposal.Uid) &&
        PartialASRShadowEvaluator.MatchesForSpeculativePromotion(_transcriptBuffer, proposal.Partial) &&
        DecisionPrefixMatchesLocked(proposal, HasLiveDeferredFragmentsLocked(_voiceClock()));

    private void OnDecisionPlanSuggested(CloudDecisionSidecar.Proposal proposal)
    {
        DecisionOnset? onset;
        lock (_voiceStateGate)
            onset = _decisionOnset;
        if (onset is null || onset.Uid != proposal.Uid || !_options.SpeculativePartialAsrEnabled ||
            !_model.SupportsSpeculativeResponses || ActiveTurnBargeInGuard.IsExplicitCancelOrStopUtterance(proposal.Partial) ||
            VoiceBargeInPolicy.ShouldDropNoiseFinalTranscript(proposal.Partial, hasActiveTurn: false) ||
            ShouldSkipSpeculation(proposal.Uid, DecisionTrigger) || !DecisionDesktopCurrent(onset, proposal))
            return;

        lock (_voiceStateGate)
        lock (_turnControlGate)
        {
            if (!OwnsDecisionSpeechLocked(onset, proposal, allowStopped: proposal.SalvagedPostStop))
                return;
            var prompt = proposal.Predecessors.Length == 0 ? proposal.Partial :
                _unactedVoiceBuffer.ComposePromptWithLineage(proposal.Partial, proposal.Uid, _voiceClock()).Prompt;
            var plan = new DecisionPlan(onset, proposal, prompt);
            var pending = new PendingSpeculativeTurn
            {
                Token = Guid.NewGuid(),
                UtteranceId = proposal.Uid,
                PartialText = proposal.Partial,
                StrictPromotionKey = PartialASRShadowEvaluator.StrictPromotionKey(proposal.Partial),
                TurnEpoch = onset.Epoch,
                FrontmostPid = onset.Focus.ProcessId,
                FrontmostWindowHandle = onset.Focus.WindowHandle,
                DisplayHandle = onset.Focus.DisplayHandle,
                DisplayTopologyRevision = _desktop.DisplayTopologyRevision,
                MemoryRevision = onset.MemoryRevision,
                DesktopClearRevision = onset.ClearRevision,
                LaunchCursorSpeed = _desktop.CursorSpeed,
                LaunchedAtMonotonic = _monotonicNowProvider(),
                Decision = plan,
                Attempt = new SpeculativeAttemptState { DispatchGuard = () => MaySendDecisionPlan(plan) }
            };
            if (!TryLaunchSpeculationLocked(pending))
                return;
        }
        _telemetry.RecordEvent("voice.early_turn_planning", Snapshot.TurnId, new Dictionary<string, object?>
        {
            ["chain_id"] = $"chain_{proposal.ChainId}", ["eval_seq"] = proposal.EvalSeq,
            ["post_stop_salvaged"] = proposal.SalvagedPostStop,
            ["elapsed_ms"] = Math.Round(proposal.ElapsedMs, 1),
            ["partial_chars"] = proposal.Partial.Length, ["prior_count"] = proposal.Predecessors.Length
        });
    }

    private bool MaySendDecisionPlan(DecisionPlan plan)
    {
        if (!DecisionDesktopCurrent(plan.Onset, plan.Proposal))
            return false;
        lock (_voiceStateGate)
        lock (_turnControlGate)
        {
            if (!OwnsDecisionSpeechLocked(plan.Onset, plan.Proposal, allowStopped: true))
                return false;
            lock (_speculativeGate)
                return ReferenceEquals(_pendingSpeculativeTurn?.Decision, plan);
        }
    }

    // Order is established by speech onset, not by the order in which Finals arrive.
    // Keep successors even when one of them has already reached the replay buffer.
    private int RetireThroughDecisionBrakeLocked(string? uid, List<string>? retired)
    {
        if (uid is null || !_preemptedUtteranceOrder.Contains(uid))
            ResolvePreemptedUtterancesLocked(retired);
        else
        {
            while (_preemptedUtteranceOrder.TryDequeue(out var prior))
            {
                bool outstanding = _preemptedUtteranceIds.Remove(prior);
                if (MarkUtteranceResolved(prior) && outstanding)
                    retired?.Add(prior);
                if (prior == uid) break;
            }
        }
        return _unactedVoiceBuffer.RetainNewerFragments(_preemptedUtteranceOrder);
    }

    private void DiscardChangedDecision(string? uid, string? text, bool verified)
    {
        if (_cloudDecision is not { IsActive: true })
            return;
        PendingSpeculativeTurn? pending;
        lock (_speculativeGate)
            pending = _pendingSpeculativeTurn;
        if (pending?.Decision is null || (uid is not null && uid != pending.UtteranceId) ||
            (verified && uid is not null && PartialASRShadowEvaluator.MatchesForSpeculativePromotion(text, pending.PartialText)))
            return;
        DiscardPendingSpeculative("cancelled", onlyIfSameInstance: pending);
    }
}
