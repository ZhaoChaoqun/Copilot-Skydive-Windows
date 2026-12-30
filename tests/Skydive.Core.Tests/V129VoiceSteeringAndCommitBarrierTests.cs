using System.Collections.Concurrent;

namespace Skydive.Core.Tests;

/// <summary>
/// Comprehensive verification suite for v1.29.0 (macOS PR #120):
/// - VoiceCommitRisk (Windows VK/modifier/click/mouse-hold/multiline/Calculator '=' classification; release NEVER gated)
/// - VoiceRouter &amp; ActiveTurnBargeInGuard.IsStandaloneBrake (soft-brake 0.015 vs active 0.024, compound stop+redirect preserved)
/// - SteeringInbox (provisional InFlight across consecutive rollbacks, strict versioned generation ACK)
/// - EffectLedger (4 isolated bounded buckets: cancelled tails never evict confirmedExecuted or dispatchedOutcomeUnknown)
/// - ExecutionPermit (atomic Hold/Release/YieldPlan/Revoke, WithheldBeforeDispatchException, async WaitForCommitAsync)
/// - PersistentVoiceClient typed SpeechDiscardReason (benign vs failure classification, partial RMS propagation)
/// - End-to-end AgentSession G1-G6 + negative-control tests (hold/benign release, fail-closed ASR error, cooperative
///   steering yield with [EffectLedger], partial brake + compound Final promotion + one-shot anonymous brake,
///   scoped surviving younger holds on older timeout, mute focus-drift preservation, and live focus drift abort).
/// </summary>
internal static class V129VoiceSteeringAndCommitBarrierTests
{
    public static async Task RunAsync(Action<bool, string> check)
    {
        TestVoiceCommitRisk(check);
        TestVoiceRouterAndStandaloneBrake(check);
        TestSteeringInboxAndEffectLedger(check);
        await TestBoundedSteeringInboxAsync(check);
        await TestExecutionPermitAsync(check);
        await TestIndependentInputBlockersAsync(check);
        TestPhysicalInputScopes(check);
        await TestPhysicalHandoffAsync(check);
        await TestInterruptedHandoffGenerationAsync(check);
        await TestPhysicalHandoffWhileHoldingAsync(check);
        await TestPhysicalHandoffStopsAsync(check);
        TestReviewLifecycle(check);
        await TestDispatchFencesAsync(check);
        await TestReviewAndOwnInputAsync(check);
        await TestLocalActionReviewsAsync(check);
        await TestReviewVoiceAsync(check);
        await TestPushToTalkAsync(check);
        await TestPersistentVoiceClientTypedDiscardAndPartialMetricsAsync(check);
        await TestG1HoldAndBenignShortBurstReleaseAsync(check);
        await TestOverlappingSpeechAfterTurnCompletionAsync(check);
        await TestG2FailClosedOnServerErrorAndCommitFailedAsync(check);
        await TestG3CooperativeSteeringYieldAndEffectLedgerAsync(check);
        await TestSteeringFragmentsAsync(check);
        await TestG4PartialBrakeAndCompoundFinalPromotionAsync(check);
        await TestG5ScopedSurvivingHoldsAndMuteFocusDriftAsync(check);
        await TestG6FocusDriftDuringVoiceHoldAbortsCommitAsync(check);
        await TestTypedTargetContinuityAsync(check);
        await TestV156KeyboardFocusLeaseAndQuitSealingAsync(check);
        await TestV158AdaptiveSleepAndContinuationSpeechHoldAsync(check);
        await TestV159VisualKvWarmupAndStaticScreenshotReuseAsync(check);
        await TestV160SearchFourStateAndPhysicalReasonAsync(check);
        await TestRound1P0P1HardeningRegressionsAsync(check);
        await TestRound3HardeningRegressionsAsync(check);
    }

    private static void TestVoiceCommitRisk(Action<bool, string> check)
    {
        check(VoiceCommitRisk.RequiresBarrier(new ClickAction("left")),
            "v1.29 PR#120: primary left click requires commit barrier");
        check(!VoiceCommitRisk.RequiresBarrier(new ClickAction("right")),
            "v1.29 PR#120: right click does NOT require commit barrier");
        check(VoiceCommitRisk.RequiresBarrier(new HoldAction("left")),
            "v1.29 PR#120: primary mouse hold requires commit barrier");
        check(VoiceCommitRisk.RequiresBarrier(new HoldAction("primary")),
            "v1.29 PR#120: primary mouse alias hold requires commit barrier");
        check(!VoiceCommitRisk.RequiresBarrier(new ReleaseAction()),
            "v1.29 PR#120: ReleaseAction is NEVER gated");
        check(VoiceCommitRisk.RequiresBarrier(new PressKeysAction("return", 1)) &&
              VoiceCommitRisk.RequiresBarrier(new PressKeysAction("enter", 1)) &&
              VoiceCommitRisk.RequiresBarrier(new PressKeysAction("backspace", 1)) &&
              VoiceCommitRisk.RequiresBarrier(new PressKeysAction("delete", 1)),
            "v1.29 PR#120: Return/Enter/Backspace/Delete require commit barrier");
        check(VoiceCommitRisk.RequiresBarrier(new HotkeyAction("alt+s")) &&
              VoiceCommitRisk.RequiresBarrier(new HotkeyAction("ctrl+shift+d")) &&
              VoiceCommitRisk.RequiresBarrier(new HotkeyAction("ctrl+enter")),
            "v1.29 PR#120: Alt+S, Ctrl+Shift+D, and Ctrl+Enter require commit barrier");
        check(VoiceCommitRisk.RequiresBarrier(new PressKeysAction("s", 1), heldInputs: ["alt"]) &&
              VoiceCommitRisk.RequiresBarrier(new PressKeysAction("d", 1), heldInputs: ["ctrl", "shift"]),
            "v1.29 PR#120: held modifier + s/d combines into commit-risk chord");
        check(!VoiceCommitRisk.RequiresBarrier(new PressKeysAction("a", 1)) &&
              !VoiceCommitRisk.RequiresBarrier(new HotkeyAction("ctrl+c")) &&
              !VoiceCommitRisk.RequiresBarrier(new MoveAction(100, 100, false, false, false)),
            "v1.29 PR#120: non-destructive keys/copy/move do NOT require commit barrier");
        check(VoiceCommitRisk.RequiresBarrier(new TextAction("line1\nline2")) &&
              VoiceCommitRisk.RequiresBarrier(new TextAction("12+34="), activeAppName: "CalculatorApp") &&
              !VoiceCommitRisk.RequiresBarrier(new TextAction("12+34="), activeAppName: "Notepad"),
            "v1.29 PR#120: multiline text and Calculator '=' require commit barrier while Notepad '=' does not");
    }

    private static void TestVoiceRouterAndStandaloneBrake(Action<bool, string> check)
    {
        var guard = new ActiveTurnBargeInGuard(minUtterancePeakRms: 0.015, activeTurnMinPeakRms: 0.024);
        var router = new VoiceRouter(guard);

        var softMetrics = new SpeechUtteranceMetrics(PeakRms: 0.018, MeanRms: 0.010, SpeechDurationMs: 300, FrameCount: 15);
        var strongMetrics = new SpeechUtteranceMetrics(PeakRms: 0.032, MeanRms: 0.018, SpeechDurationMs: 500, FrameCount: 25);
        var farFieldMetrics = new SpeechUtteranceMetrics(PeakRms: 0.008, MeanRms: 0.004, SpeechDurationMs: 300, FrameCount: 15);

        // Standalone brakes pass at soft-brake 0.015 floor; ordinary steering requires active 0.024 floor.
        check(router.Route("别发", softMetrics, unacted: false) == VoiceRouteDecision.Brake &&
              router.Route("停", softMetrics, unacted: false) == VoiceRouteDecision.Brake &&
              router.Route("don't send it", softMetrics, unacted: false) == VoiceRouteDecision.Brake &&
              router.Route("别发", farFieldMetrics, unacted: false).Kind == VoiceRouteDecisionKind.Ignore,
            "v1.29 PR#120: standalone brake uses 0.015 soft floor and rejects far-field ghosts");

        check(router.Route("打开设置", softMetrics, unacted: false).Kind == VoiceRouteDecisionKind.Ignore &&
              router.Route("打开设置", strongMetrics, unacted: false) == VoiceRouteDecision.Steer &&
              router.Route("打开设置", strongMetrics, unacted: true) == VoiceRouteDecision.Merge,
            "v1.29 PR#120: non-brake speech enforces 0.024 active floor and splits Steer vs Merge by unacted flag");

        // Compound stop+redirect MUST NEVER be swallowed as a standalone brake!
        check(router.Route("别发，改给玉林", strongMetrics, unacted: false) == VoiceRouteDecision.Steer &&
              router.Route("不对，打开 Chrome", strongMetrics, unacted: false) == VoiceRouteDecision.Steer &&
              router.Route("cancel my meeting", strongMetrics, unacted: false) == VoiceRouteDecision.Steer &&
              router.Route("停止播放音乐", strongMetrics, unacted: false) == VoiceRouteDecision.Steer &&
              router.Route("不要太快", strongMetrics, unacted: false) == VoiceRouteDecision.Steer,
            "v1.29 PR#120: compound stop+redirect and pacing utterances route to Steer, never standalone Brake");

        check(router.ShouldBrakePartial("别发", softMetrics) &&
              !router.ShouldBrakePartial("别发", farFieldMetrics) &&
              !router.ShouldBrakePartial("别发，改给玉林", strongMetrics) &&
              !router.ShouldBrakePartial("打开 Chrome", strongMetrics),
            "v1.29 PR#120: ShouldBrakePartial admits ONLY standalone brakes above base RMS floor");
    }

    private static void TestSteeringInboxAndEffectLedger(Action<bool, string> check)
    {
        // SteeringInbox: provisional InFlight survives consecutive rollbacks and requires exact generation ACK!
        var inbox = new SteeringInbox();
        check(inbox.Enqueue(new SteeringInboxItem("u1", "改成发给玉林")) &&
              !inbox.Enqueue(new SteeringInboxItem("u1", "duplicate ignored")),
            "v1.29 PR#120: SteeringInbox deduplicates by utterance ID");

        var gen1 = inbox.Deliver(forGeneration: 10);
        check(gen1.Count == 1 && inbox.InFlightGeneration == 10 && !inbox.HasPending,
            "v1.29 PR#120: Deliver moves pending to InFlight bound to generation 10");

        // Untagged null or mismatched generation MUST NOT ack versioned InFlight!
        check(inbox.Acknowledge(forGeneration: null) is null &&
              inbox.Acknowledge(forGeneration: 9) is null &&
              inbox.InFlight.Count == 1,
            "v1.29 PR#120: untagged/mismatched generation cannot acknowledge versioned InFlight steering");

        // Rollback + second steering arrives -> both combine on generation 11!
        inbox.Enqueue(new SteeringInboxItem("u2", "再加一句晚上见"));
        var gen2 = inbox.Deliver(forGeneration: 11);
        check(gen2.Count == 2 && inbox.InFlightGeneration == 11,
            "v1.29 PR#120: rollback preserves unacknowledged u1 and merges u2 on generation 11");

        string? acked = inbox.Acknowledge(forGeneration: 11);
        check(acked == "改成发给玉林\n再加一句晚上见" && inbox.IsEmpty && inbox.HasSteered,
            "v1.29 PR#120: exact generation 11 ACK clears InFlight and preserves HasSteered");

        // EffectLedger: 4 isolated bounded buckets so 50 cancelled commands NEVER evict confirmed or unknown receipts!
        var ledger = new EffectLedger(maxEntriesPerBucket: 4);
        ledger.RecordExecuted("click(100,200)", isExternalAction: true, isVisualAction: false);
        ledger.RecordDispatchedOutcomeUnknown("press return", isExternalAction: true, isVisualAction: false);
        ledger.RecordFailed("hotkey alt+s", isExternalAction: true, isVisualAction: false);
        for (int i = 0; i < 12; i++)
            ledger.RecordCancelled($"move({i},0)", isExternalAction: false, isVisualAction: false);

        string summary = ledger.BuildSummary();
        check(ledger.ConfirmedCount == 1 &&
              ledger.ConfirmedEntries.Count == 1 &&
              ledger.UnknownOutcomeEntries.Count == 1 &&
              ledger.CancelledCount == 12 &&
              ledger.CancelledEntries.Count == 4 &&
              ledger.HasExternalSideEffect &&
              summary.Contains("Confirmed executed (1): click(100,200)", StringComparison.Ordinal) &&
              summary.Contains("Dispatched outcome unknown", StringComparison.Ordinal) &&
              summary.Contains("Cancelled/unexecuted: 12", StringComparison.Ordinal),
            "v1.29 PR#120: EffectLedger isolates 4 bounded buckets so cancelled tails never evict confirmed/unknown receipts");
    }

    private static async Task TestExecutionPermitAsync(Action<bool, string> check)
    {
        var permit = new ExecutionPermit();
        using var scope = ExecutionPermit.PushCurrent(permit);

        // Open allows both commit and non-commit
        int ran = 0;
        ExecutionPermit.Post(commit: true, () => ran++);
        permit.Hold();

        // Held blocks commit-risk with WithheldBeforeDispatchException, allows non-commit!
        bool withheldThrown = false;
        try { ExecutionPermit.Post(commit: true, () => ran++); }
        catch (WithheldBeforeDispatchException) { withheldThrown = true; }
        ExecutionPermit.Post(commit: false, () => ran++);

        // Async WaitForCommitAsync suspends while Held and wakes true upon Release()
        Task<bool> waitTask = permit.WaitForCommitAsync();
        await Task.Delay(20);
        bool suspendedWhileHeld = !waitTask.IsCompleted;
        permit.Release();
        bool resumedOpen = await waitTask.WaitAsync(TimeSpan.FromSeconds(2));

        // Revoked throws VoiceSupersededInputException even for non-commit and WaitForCommitAsync returns false
        permit.Revoke();
        bool supersededThrown = false;
        try { ExecutionPermit.Post(commit: false, () => ran++); }
        catch (VoiceSupersededInputException) { supersededThrown = true; }
        bool waitAfterRevoke = await permit.WaitForCommitAsync();

        check(ran == 2 && withheldThrown && suspendedWhileHeld && resumedOpen && supersededThrown && !waitAfterRevoke,
            "v1.29 PR#120: ExecutionPermit enforces atomic Hold/Release/Revoke with async non-blocking WaitForCommitAsync");
    }

    private static async Task TestIndependentInputBlockersAsync(Action<bool, string> check)
    {
        var permit = new ExecutionPermit();
        permit.Hold();
        permit.AddBlocker(ExecutionBlocker.PendingApproval);
        permit.AddBlocker(ExecutionBlocker.PhysicalYield);
        var navigation = permit.WaitForDispatchAsync(commit: false);
        var submit = permit.WaitForCommitAsync();
        permit.Release();
        permit.RemoveBlocker(ExecutionBlocker.PhysicalYield);
        check(!navigation.IsCompleted && !submit.IsCompleted && permit.BlocksDispatch(false),
            "Releasing voice and physical yield cannot open a pending approval");
        permit.Hold();
        permit.RemoveBlocker(ExecutionBlocker.PendingApproval);
        check(await navigation.WaitAsync(TimeSpan.FromSeconds(1)) && !submit.IsCompleted,
            "Clearing the last physical/approval blocker wakes navigation under a voice hold");
        permit.Release();
        check(await submit.WaitAsync(TimeSpan.FromSeconds(1)), "Commit waits for all three blockers");

        using (ExecutionPermit.PushCurrent(permit, permit.Revision))
        {
            permit.Hold();
            permit.Release();
            ExecutionPermit.CheckDispatch(commit: false);
            permit.AddBlocker(ExecutionBlocker.PhysicalYield);
            permit.RemoveBlocker(ExecutionBlocker.PhysicalYield);
            bool withheld = false;
            try { ExecutionPermit.PostInput(false, () => 1); }
            catch (WithheldBeforeDispatchException) { withheld = true; }
            check(withheld && !ExecutionPermit.HasPostedInput,
                "A full physical pause/resume invalidates navigation setup even though a voice-only cycle does not");
        }

        using (ExecutionPermit.PushCurrent(permit, permit.Revision))
        {
            ExecutionPermit.PostInput(false, () => 1);
            permit.AddBlocker(ExecutionBlocker.PhysicalYield);
            bool partial = false;
            try { ExecutionPermit.CheckDispatch(commit: false); }
            catch (PartiallyDispatchedOutcomeUnknownException) { partial = true; }
            check(partial, "A preflight check after a posted prefix cannot request a whole-command retry");
        }
        using var cancel = new CancellationTokenSource();
        var cancelled = permit.WaitForDispatchAsync(false, cancel.Token);
        var yielding = permit.WaitForDispatchAsync(false);
        cancel.Cancel();
        permit.YieldPlan();
        permit.RemoveBlocker(ExecutionBlocker.PhysicalYield);
        check(!await cancelled && !await yielding && permit.IsYielding && !permit.IsOpen,
            "Cancellation and steering close blocked waits without resurrecting the old plan");
    }

    private static void TestPhysicalInputScopes(Action<bool, string> check)
    {
        double now = 10;
        var periods = PhysicalQuietPeriods.FromEnvironment(key => key switch
        {
            "SKYDIVE_POINTER_QUIET_MS" => "0",
            "SKYDIVE_CLICK_QUIET_MS" => "-1",
            _ => null
        });
        var input = new PhysicalInputGate(periods, () => now);
        input.ObserveMovement(12);
        now = 11;
        input.ObserveMovement(15);
        bool ignored = input.Current is null;
        now = 11.3;
        input.ObserveMovement(1);
        var pointer = input.Current!;
        var move = new MoveAction(5, 10, false, false, false);
        check(ignored && pointer is { Scope: PhysicalInputScope.Pointer } &&
              input.Conflict(PhysicalInputGate.Classify(new HoldAction("lmb"))) is not null &&
              input.Conflict(PhysicalInputGate.Classify(move, dragging: true)) is not null &&
              input.Conflict(PhysicalInputGate.Classify(move) | CommandInputScope.Scroll | CommandInputScope.Keyboard) is null,
            "Only 16 DIPs within the sliding 300 ms window block mouse down/drag, not keyboard, hover or scroll");
        now += 0.001;
        check(input.WaitMilliseconds() == 0 && !input.TryStagePicture(pointer.Revision, null, 1) &&
              !input.TryStagePicture(pointer.Revision, double.NaN, 1) &&
              !input.TryStagePicture(pointer.Revision, pointer.PictureRequiredAfter, 1) &&
              !input.TryStagePicture(pointer.Revision, now + 10, 1) &&
              input.IsFreshPicture(pointer.Revision, now) && input.Current == pointer &&
              input.TryStagePicture(pointer.Revision, now, 1) && !input.FinishPicture(2, committed: true) &&
              input.Conflict(CommandInputScope.MouseButton, beforePost: true) is not null &&
              input.FinishPicture(1, committed: true) && input.Current is null,
            "Zero quiet time still requires a strictly newer picture and a matching generation commit before HID is allowed");

        input.ObserveKey(0xa2, true, modifier: true);
        input.ObserveKey(0xa2, false, modifier: true);
        bool bareShortcut = input.Current is null;
        input.ObserveKey(0xa2, true, modifier: true);
        var modifier = input.Conflict(CommandInputScope.Keyboard)!;
        now += 1;
        bool blocked = !input.TryStagePicture(modifier.Revision, now, 2);
        input.ObserveKey(0xa2, false, modifier: true);
        var keyboard = input.Current!;
        check(bareShortcut && blocked && keyboard.Conflicts(CommandInputScope.MouseButton) &&
              !keyboard.Conflicts(CommandInputScope.Pointer | CommandInputScope.Scroll) &&
              keyboard.Revision > modifier.Revision && keyboard.ResumeAfter == now + 0.5,
            "A bare hotkey prefix leaves no fence, but a competing physical modifier holds execution through its UP");

        input.ObserveButton(1, down: true);
        now += 1;
        input.ObserveMovement(0.1);
        input.ObserveKey(65, true, modifier: false);
        input.ObserveKey(65, false, modifier: false);
        input.ObserveMovement(17);
        var drag = input.Current!;
        now += 2;
        bool paused = input.WaitMilliseconds() > 0 && !input.TryStagePicture(drag.Revision, now, 2);
        input.ReconcileHolds(_ => false);
        var released = input.Current!;
        double atRelease = now;
        now += 0.61;
        check(paused && released.Scope == PhysicalInputScope.Click && released.Conflicts(CommandInputScope.Scroll) &&
              released.Conflicts(CommandInputScope.Keyboard) && !released.Conflicts(PhysicalInputGate.Classify(new ReleaseAction())) &&
              !released.Conflicts(PhysicalInputGate.Classify(new InspectAction())) &&
              released.ResumeAfter == atRelease + 0.6 && !input.TryStagePicture(drag.Revision, now, 2) &&
              !input.TryStagePicture(released.Revision, atRelease, 2) && input.TryStagePicture(released.Revision, now, 2),
            "A paused pre-held drag outlives quiet time; lost UP reconciliation advances the widest fence, never gating release or inspection");
        now += 1;
        for (int i = 0; i < 256; ++i)
        {
            now += 0.001;
            input.ObserveMovement(0.0625);
        }
        bool newMotion = input.Current?.Scope == PhysicalInputScope.Pointer;
        input.FinishPicture(2, committed: false);
        check(newMotion && input.Current?.Scope == PhysicalInputScope.Click && input.Current.PictureRequiredAfter == now,
            "A 1 kHz pointer keeps the whole 300 ms travel window; rollback restores the wider scope and preserves newer activity");
    }

    private static async Task TestPhysicalHandoffAsync(Action<bool, string> check)
    {
        double now = 1;
        var pointer = new PhysicalInputGate(new(0, 0, 0), () => now);
        var keys = new SteeringTestDesktop { PhysicalInput = pointer };
        keys.BeforePost = _ =>
        {
            pointer.ObserveMovement(18);
            pointer.MarkClassified(++keys.InputTick);
        };
        using (var session = CreateSession(new SteeringTestModel((_, _) => Task.FromResult("press a\npress b\n")), keys))
        {
            var report = await session.SubmitTurnAsync("Two keys", false).WaitAsync(TimeSpan.FromSeconds(3));
            check(report.Completed && keys.ExecutedTools.Count == 2 && keys.HandoffCaptures == 0,
                "Classified pointer travel during a pure key stream neither stops the turn nor causes a NACK");
        }

        var input = new PhysicalInputGate(new(0, 0, 0), () => now);
        int attempts = 0;
        var desktop = new SteeringTestDesktop
        {
            PhysicalInput = input,
            BeforePost = command =>
            {
                attempts++;
                if (command.Action is not TextAction) return;
                ExecutionPermit.PostInput(false, () => 1);
                input.ObserveKey(65, true, modifier: false);
                input.ObserveKey(65, false, modifier: false);
            },
            HandoffTime = n =>
            {
                if (n == 1) throw new HandoffCaptureUnavailableException("capture target changed");
                if (n == 2) return now; // cached/equal
                double start = ++now;
                if (n == 3) input.ObserveScroll(); // overtaken while encoding
                return start;
            }
        };
        desktop.OnInspect = () =>
        {
            if (desktop.HandoffCaptures == 4)
                input.ObserveScroll(); // accepted locally but superseded before the new model call
        };
        ModelTurnRequest? handoff = null;
        var model = new SteeringTestModel(
            (_, _) => Task.FromResult("press a\ntext HELLO\npress return\nclick\n"),
            (request, _) => { handoff = request; return Task.FromResult("done\n"); });
        using (var session = CreateSession(model, desktop))
        {
            var report = await session.SubmitTurnAsync("Test partial dispatch", false).WaitAsync(TimeSpan.FromSeconds(4));
            check(report.Completed && attempts == 2 && desktop.ExecutedTools.Count == 1 && desktop.HandoffCaptures == 5 &&
                  handoff is { IsContinuation: true, Images.Count: 1 } && handoff.Images[0].Jpeg[2] == 5 &&
                  handoff.UserText.Contains("NACK user-input scope=click") &&
                  handoff.UserText.Contains("Test partial dispatch") &&
                  handoff.UserText.Contains("[EffectLedger]") &&
                  handoff.UserText.Contains("press a: succeeded") &&
                  handoff.UserText.Contains("text HELLO: interrupted") &&
                  handoff.UserText.Contains("press return: skipped") &&
                  handoff.UserText.Contains("click left: skipped") &&
                  handoff.UserText.Contains(EffectLedger.ContinuationLedgerNote) && input.Current is null,
                $"Only the last fresh image goes to a new generation with the confirmed prefix, uncertain text and cancelled tail ({report.StopReason}, captures={desktop.HandoffCaptures})");
        }

        foreach (bool fresh in new[] { false, true })
        {
            double clock = 1;
            var gate = new PhysicalInputGate(new(0, 0, 0), () => clock);
            var target = new SteeringTestDesktop
            {
                PhysicalInput = gate,
                OnExecute = cmd => { if (cmd.Action is PressKeysAction) gate.ObserveMovement(20); },
                LiveFrameTime = () => fresh ? ++clock : clock,
                HandoffTime = _ => ++clock
            };
            var script = new SteeringTestModel(
                (_, _) => Task.FromResult("press a\n"),
                (_, _) => Task.FromResult("click\n"),
                (_, _) => Task.FromResult("done\n"));
            using var session = CreateSession(script, target);
            var report = await session.SubmitTurnAsync("Continue on the next picture", false).WaitAsync(TimeSpan.FromSeconds(3));
            check(report.Completed && target.ExecutedTools.Contains("click") == fresh && target.HandoffCaptures == (fresh ? 0 : 1),
                $"A regular continuation only retires pointer activity if its selected live image is after that activity (fresh={fresh})");
        }
    }

    private static async Task TestInterruptedHandoffGenerationAsync(Action<bool, string> check)
    {
        string goal = new string('x', 350) + " Preview only; never submit.";
        var gate = new PhysicalInputGate(new(0, 0, 0));
        var desktop = new SteeringTestDesktop { PhysicalInput = gate };
        var pending = new TaskCompletionSource<ModelTurnRequest>(TaskCreationOptions.RunContinuationsAsynchronously);
        ModelTurnRequest? retried = null;
        var model = new SteeringTestModel(
            (_, _) => { gate.ObserveScroll(); return Task.FromResult("press return\n"); },
            async (request, ct) =>
            {
                pending.TrySetResult(request);
                await Task.Delay(Timeout.Infinite, ct);
                return "click\n";
            },
            (request, _) => { retried = request; return Task.FromResult("done\n"); })
        {
            AfterDelta = (gen, ct) => gen == 1 ? Task.Delay(Timeout.Infinite, ct) : Task.CompletedTask
        };
        using var session = CreateSession(model, desktop);
        var work = session.SubmitTurnAsync(goal, false);
        var first = await pending.Task.WaitAsync(TimeSpan.FromSeconds(3));
        bool provisional = gate.Current is not null && first.UserText.Contains(goal) && first.Images.Count == 1;
        session.EnqueueSteering("Inspect, then stop", "u2");
        var report = await work.WaitAsync(TimeSpan.FromSeconds(3));
        check(report.Completed && provisional && desktop.HandoffCaptures == 2 && desktop.ExecutedTools.Count == 0 &&
              retried is { Images.Count: 1 } && retried.Images[0].Jpeg[2] == 2 && retried.UserText.Contains(goal) &&
              retried.UserText.Contains("NACK user-input") && retried.UserText.Contains("Inspect, then stop") && gate.Current is null,
            "Cancelling the first stream and then its handoff retains the full request, forces another new image and never executes the stale tail");
    }

    private static async Task TestPhysicalHandoffWhileHoldingAsync(Action<bool, string> check)
    {
        var input = new PhysicalInputGate(new(0, 0, 0));
        var idle = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var paused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resumed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var desktop = new SteeringTestDesktop { PhysicalInput = input };
        desktop.OnExecute = command =>
        {
            if (command.Action is HoldAction)
                desktop.Held = ["left"];
        };
        ModelTurnRequest? next = null;
        var model = new SteeringTestModel(
            (_, _) => Task.FromResult("hold left\n"),
            async (_, ct) =>
            {
                idle.TrySetResult();
                await Task.Delay(Timeout.Infinite, ct);
                return "click\n";
            },
            async (request, ct) =>
            {
                next = request;
                resumed.TrySetResult();
                await finish.Task.WaitAsync(ct);
                return "done\n";
            });
        using var session = CreateSession(model, desktop, voiceHoldEnabled: true);
        session.OnVoiceSessionStarted();
        session.SnapshotChanged += snapshot =>
        {
            if (snapshot.StatusText == "Paused · Waiting for you" && snapshot.VoiceActive)
                paused.TrySetResult();
        };
        var work = session.SubmitTurnAsync("Hold and wait", true);
        await idle.Task.WaitAsync(TimeSpan.FromSeconds(3));
        long epoch = session.TurnEpoch;
        var oldPermit = session.ActiveExecutionPermitForTesting!;
        input.ObserveKey(0xa2, true, modifier: true);
        await paused.Task.WaitAsync(TimeSpan.FromSeconds(3));
        bool released = desktop.HeldInputs.Count == 0 && desktop.HandoffCaptures == 0 && oldPermit.BlocksDispatch(false);
        bool accepted = session.EnqueueSteering("Now inspect only", "s1");
        session.HoldVoiceCommit("brake", 10);
        input.ObserveKey(0xa2, false, modifier: true);
        await resumed.Task.WaitAsync(TimeSpan.FromSeconds(3));
        bool stillBraking = session.ActiveExecutionPermitForTesting?.ActiveBlockers == ExecutionBlocker.VoiceCorrection;
        session.ReleaseVoiceHold("brake");
        finish.TrySetResult();
        var report = await work.WaitAsync(TimeSpan.FromSeconds(3));
        check(released && accepted && stillBraking && report.Completed && epoch == session.TurnEpoch && oldPermit.IsRevoked &&
              desktop.ExecutedTools.SequenceEqual(["hold"]) && next is { Images.Count: 1 } &&
              next.UserText.Contains("NACK user-input") && next.UserText.Contains("Update: voice_steering") &&
              next.UserText.Contains("Latest user request:") && !next.UserText.Contains("Ignore any unexecuted") &&
              next.UserText.Contains("Now inspect only") && next.UserText.Split("[EffectLedger]").Length == 2,
            "Input during an idle stream releases a held mouse immediately, preserves voice and goal, and merges steering into one fresh handoff");
    }

    private static async Task TestPhysicalHandoffStopsAsync(Action<bool, string> check)
    {
        var input = new PhysicalInputGate(new(0, 0, 0));
        var desktop = new SteeringTestDesktop { PhysicalInput = input, HandoffTime = _ => null };
        input.ObserveScroll();
        using (var session = CreateSession(new SteeringTestModel((_, _) => Task.FromResult("press return\n")), desktop))
        {
            var report = await session.SubmitTurnAsync("No fresh image", false).WaitAsync(TimeSpan.FromSeconds(4));
            check(!report.Completed && desktop.ExecutedTools.Count == 0 && desktop.HandoffCaptures == 24 && input.Current is not null,
                "An unavailable capture timestamp fails closed without submitting, retrying the action or clearing the fence");
        }

        var stop = new PhysicalInputGate(new(0, 0, 0));
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stopped = new SteeringTestDesktop { PhysicalInput = stop };
        stop.ObserveButton(1, true);
        using (var session = CreateSession(new SteeringTestModel((_, _) => Task.FromResult("press return\n")), stopped))
        {
            session.SnapshotChanged += snapshot =>
            {
                if (snapshot.StatusText == "Paused · Waiting for you")
                    waiting.TrySetResult();
            };
            var work = session.SubmitTurnAsync("Wait for release", false);
            await waiting.Task.WaitAsync(TimeSpan.FromSeconds(3));
            stop.RequestStop();
            var result = await work.WaitAsync(TimeSpan.FromSeconds(3));
            check(result.Interrupted && stopped.HandoffCaptures == 0 && stopped.ExecutedTools.Count == 0,
                "Double-Escape overrides a pending physical handoff without waiting for the held button");
        }

        var reviewInput = new PhysicalInputGate(new(0, 0, 0));
        var host = new ReviewHost();
        var reviewed = new SteeringTestDesktop { PhysicalInput = reviewInput, ReviewHost = host };
        using var pending = CreateSession(new SteeringTestModel((_, _) => Task.FromResult("hotkey alt+s\npress return\n")), reviewed, guardrail: true);
        var task = pending.SubmitTurnAsync("Review the send", false);
        var prompt = await WaitForReviewAsync(pending);
        reviewInput.ObserveScroll();
        var interrupted = await task.WaitAsync(TimeSpan.FromSeconds(3));
        host.Respond!(prompt.Id, true);
        check(interrupted.Interrupted && reviewed.ExecutedTools.Count == 0 && reviewed.HandoffCaptures == 0 && host.Hides == 1,
            "External activity cancels live approval; neither an old HUD callback nor a new picture can authorize the original send");

        foreach (bool beforeApproval in new[] { true, false })
        {
            var movement = new PhysicalInputGate(new(0, 0, 0));
            var pill = new ReviewHost { HideBarrier = new(TaskCreationOptions.RunContinuationsAsynchronously) };
            var target = new SteeringTestDesktop { PhysicalInput = movement, ReviewHost = pill };
            using var session = CreateSession(new SteeringTestModel((_, _) => Task.FromResult("click\n")), target, guardrail: true);
            var work = session.SubmitTurnAsync("One reviewed click", false);
            var approval = await WaitForReviewAsync(session);
            if (beforeApproval)
                movement.ObserveMovement(20);
            pill.Respond!(approval.Id, true);
            await pill.Closing.Task.WaitAsync(TimeSpan.FromSeconds(3));
            if (!beforeApproval)
                movement.ObserveMovement(20);
            pill.HideBarrier.TrySetResult();
            var report = await work.WaitAsync(TimeSpan.FromSeconds(3));
            check(report.Interrupted && target.ExecutedTools.Count == 0 && movement.Current is not null,
                $"A pill response cannot erase external pointer motion (before={beforeApproval}, reason={report.StopReason}, handoffs={target.HandoffCaptures})");
        }

        var afterHide = new PhysicalInputGate(new(0, 0, 0));
        var accepted = new ReviewHost();
        var after = new SteeringTestDesktop
        {
            PhysicalInput = afterHide,
            ReviewHost = accepted,
            BeforePost = _ => afterHide.ObserveScroll()
        };
        using var closing = CreateSession(new SteeringTestModel((_, _) => Task.FromResult("hotkey alt+s\n")), after, guardrail: true);
        var send = closing.SubmitTurnAsync("One send", false);
        var button = await WaitForReviewAsync(closing);
        accepted.Respond!(button.Id, true);
        var receipt = await send.WaitAsync(TimeSpan.FromSeconds(3));
        check(receipt.Interrupted && after.ExecutedTools.Count == 0 && after.HandoffCaptures == 0,
            $"Physical activity after approval but before its first post must not resume as an ordinary handoff ({receipt.StopReason}, handoffs={after.HandoffCaptures})");
    }

    private static void TestReviewLifecycle(Action<bool, string> check)
    {
        double now = 20;
        var permit = new ExecutionPermit(7, () => now);
        var focus = new LiveFocusIdentity(1, 100, 5);
        var target = new DesktopPixel(110, 70);
        ActionReview? Start(ActionReviewMode mode) => permit.BeginReview(mode, focus, target, TimeSpan.FromSeconds(1));
        permit.Hold();
        var hard = Start(ActionReviewMode.HardApproval)!;
        permit.Release();
        permit.RemoveBlocker(ExecutionBlocker.PendingApproval);
        check(Start(ActionReviewMode.SoftPacing) is null && permit.BlocksDispatch(false) &&
              !permit.TryResolveReview(hard.Id, 6, true, focus) && !permit.TryResolveReview(Guid.NewGuid(), 7, false),
            "An active review only accepts its own epoch and ID; generic release cannot approve it");
        now = hard.DeadlineSeconds;
        check(!permit.TryResolveReview(hard.Id, 7, true, focus) && permit.BlocksDispatch(false) &&
              permit.ObserveReviewForStep().Summary?.Contains("expired") == true && permit.BlocksDispatch(false),
            "Hard approval expires closed at the monotonic deadline");

        var replacement = Start(ActionReviewMode.HardApproval)!;
        check(replacement.Id != hard.Id && !permit.TryResolveReview(hard.Id, 7, false) &&
              permit.LatestReviewOutcome is { Status: ActionReviewStatus.Expired } expired && expired.Id == hard.Id,
            "Expiry does not wedge a fresh request and stale cancel preserves the original outcome");
        check(!permit.TryResolveReview(replacement.Id, 7, true, focus with { WindowHandle = 101 }) &&
              !permit.TryResolveReview(replacement.Id, 7, true, focus) && permit.TryResolveReview(replacement.Id, 7, false) &&
              permit.LatestReviewOutcome?.Status == ActionReviewStatus.Invalidated,
            "Focus drift permanently invalidates an approval even when the original HWND returns");

        var soft = Start(ActionReviewMode.SoftPacing)!;
        ulong stale = permit.Revision;
        now = soft.DeadlineSeconds;
        var observation = permit.ObserveReviewForStep();
        check(observation.Summary?.Contains("elapsed") == true && permit.IsOpen &&
              permit.RequiresFreshReviewObservation(stale) && !permit.RequiresFreshReviewObservation(observation.Revision) &&
              !permit.TryResolveReview(soft.Id, 7, true, focus) && permit.LatestReviewOutcome?.Status == ActionReviewStatus.Elapsed,
            "Elapsed pacing needs a new observation and is not an approval");
        var approved = Start(ActionReviewMode.HardApproval)!;
        permit.AddBlocker(ExecutionBlocker.PhysicalYield);
        check(permit.TryResolveReview(approved.Id, 7, true, focus) && !permit.TryResolveReview(approved.Id, 7, true, focus) &&
              permit.ActiveBlockers == ExecutionBlocker.PhysicalYield && permit.RequiresFreshReviewObservation(observation.Revision) &&
              permit.ObserveReviewForStep().Summary?.Contains("no action executed") == true && permit.ObserveReviewForStep().Summary is null,
            "Explicit approval is single-use, cannot resume a queued action, and cannot clear physical yield");
        permit.RemoveBlocker(ExecutionBlocker.PhysicalYield);
        var cancelled = Start(ActionReviewMode.HardApproval)!;
        check(permit.TryResolveReview(cancelled.Id, 7, false) && permit.ObserveReviewForStep().Summary == "cancelled" &&
              permit.ObserveReviewForStep().Summary is null, "Review cancellation is reported exactly once");
        var redirected = Start(ActionReviewMode.HardApproval)!;
        permit.YieldPlan();
        check(!permit.TryResolveReview(redirected.Id, 7, true, focus) && permit.EvaluateReview() is null &&
              permit.LatestReviewOutcome?.Status == ActionReviewStatus.Invalidated && permit.IsYielding,
            "Steering invalidates pending reviews before the turn gets its replacement permit");
    }

    private static async Task TestDispatchFencesAsync(Action<bool, string> check)
    {
        var unobserved = new SteeringTestDesktop { ObserverReady = false };
        var unobservedModel = new SteeringTestModel((_, _) => Task.FromResult("release\npress return\npress a\n"));
        using (var session = CreateSession(unobservedModel, unobserved))
        {
            await session.SubmitTurnAsync("Observe before dispatch", false).WaitAsync(TimeSpan.FromSeconds(3));
            check(unobserved.ExecutedTools.SequenceEqual(["release"]),
                "Failed native observer installation refuses keyboard input and its tail without gating release");
        }

        var desktop = new SteeringTestDesktop();
        var pending = new TaskCompletionSource<ExecutionPermit>(TaskCreationOptions.RunContinuationsAsynchronously);
        desktop.BeforePost = _ =>
        {
            var permit = ExecutionPermit.Current!;
            permit.AddBlocker(ExecutionBlocker.PhysicalYield);
            desktop.BeforePost = null;
            pending.SetResult(permit);
        };
        using (var session = CreateSession(new SteeringTestModel((_, _) => Task.FromResult("move 12,30\n")), desktop))
        {
            var turn = session.SubmitTurnAsync("Navigate", fromVoice: false);
            var permit = await pending.Task.WaitAsync(TimeSpan.FromSeconds(2));
            desktop.CurrentFocus = desktop.CurrentFocus with { WindowHandle = 202 };
            permit.RemoveBlocker(ExecutionBlocker.PhysicalYield);
            var report = await turn.WaitAsync(TimeSpan.FromSeconds(3));
            check(report.Interrupted && desktop.ExecutedTools.Count == 0,
                "A non-commit command blocked during setup rechecks the HWND before any retry");
        }

        foreach (bool search in new[] { false, true })
        {
            var d = new SteeringTestDesktop { SearchFocused = search };
            string command = search ? "hotkey search" : "move 10,20";
            var model = new SteeringTestModel((_, _) => Task.FromResult($"{command}\npress return\n"));
            using var session = CreateSession(model, d);
            int attempts = 0;
            EffectLedger? ledger = null;
            void PauseAndResume()
            {
                var permit = ExecutionPermit.Current!;
                permit.AddBlocker(ExecutionBlocker.PendingApproval);
                permit.RemoveBlocker(ExecutionBlocker.PendingApproval);
            }
            d.BeforePost = _ =>
            {
                attempts++;
                ledger = session.ActiveEffectLedgerForTesting;
                if (!search && attempts == 1)
                {
                    ExecutionPermit.PostInput(false, () => 1);
                    PauseAndResume();
                }
            };
            if (search)
                d.OnExecute = _ => PauseAndResume();
            await session.SubmitTurnAsync("Test a compound action", fromVoice: false).WaitAsync(TimeSpan.FromSeconds(3));
            check(attempts == 1 && ledger?.UnknownOutcomeEntries.Count == 1 && ledger.ConfirmedCount == 0 &&
                  ledger.CancelledCount == 1 && d.ExecutedTools.Count == (search ? 1 : 0),
                $"Paused {command} prefix is recorded unknown once, never replayed, and truncates Return");
        }

        using var cancel = new CancellationTokenSource();
        var interrupted = new SteeringTestDesktop
        {
            BeforePost = _ =>
            {
                ExecutionPermit.PostInput(false, () => 1);
                cancel.Cancel();
                cancel.Token.ThrowIfCancellationRequested();
            }
        };
        using var cancelled = CreateSession(new SteeringTestModel((_, _) => Task.FromResult("move 10,20\npress return\n")), interrupted);
        var stopped = await cancelled.SubmitTurnAsync("Move", false, cancel.Token).WaitAsync(TimeSpan.FromSeconds(3));
        check(stopped.Interrupted && interrupted.ExecutedTools.Count == 0 &&
              cancelled.LastInterruptedActionSummary?.Contains("unknown outcome: move") == true,
            "Direct cancellation after a pointer post preserves an unknown receipt for the next turn");
    }

    private static async Task TestReviewAndOwnInputAsync(Action<bool, string> check)
    {
        var desktop = new SteeringTestDesktop();
        var inputModel = new SteeringTestModel(
            (_, _) => { desktop.OwnTick = desktop.InputTick = 2; return Task.FromResult("press a\n"); },
            (_, _) => { desktop.InputTick = 3; return Task.FromResult("press b\n"); });
        using (var session = CreateSession(inputModel, desktop))
        {
            var report = await session.SubmitTurnAsync("Type", fromVoice: false).WaitAsync(TimeSpan.FromSeconds(3));
            check(report.Interrupted && report.StopReason == "user.interrupted" && desktop.ExecutedTools.Count == 1,
                "A delivered composer tick rebases once across both checks; the next external tick interrupts");
        }

        foreach (uint tick in new uint[] { 1, 3 })
        {
            var mixed = new SteeringTestDesktop();
            var model = new SteeringTestModel((_, _) =>
            {
                mixed.HasExternalInput = true;
                mixed.OwnTick = mixed.InputTick = tick;
                return Task.FromResult("press return\n");
            });
            using var session = CreateSession(model, mixed);
            var report = await session.SubmitTurnAsync("Submit", false).WaitAsync(TimeSpan.FromSeconds(3));
            check(report.Interrupted && mixed.ExecutedTools.Count == 0,
                $"Sticky external activity wins over a subsequent same/next-tick HUD message (tick={tick})");
        }

        var warped = new SteeringTestDesktop();
        var warpModel = new SteeringTestModel(
            (_, _) => Task.FromResult("move 10,20\npress return\n"),
            (_, _) => Task.FromResult("press tab\n"));
        int dispatches = 0;
        warped.BeforePost = _ =>
        {
            if (++dispatches != 1) return;
            var permit = ExecutionPermit.Current!;
            ExecutionPermit.PostInput(false, () => { warped.InputTick = warped.OwnTick = 17; return 1; });
            permit.Hold();
            try { ExecutionPermit.CheckDispatch(commit: true); }
            finally { permit.Release(); }
        };
        using (var session = CreateSession(warpModel, warped))
        {
            var report = await session.SubmitTurnAsync("Navigate", false).WaitAsync(TimeSpan.FromSeconds(3));
            check(report.Completed && dispatches == 2 && warped.ExecutedTools.SequenceEqual(["press"]),
                "A verified tagged warp before a blocked DOWN does not cause a false takeover on the new observation");
        }

        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        string? pendingHeader = null, nextHeader = null;
        var reviewModel = new SteeringTestModel(
            async (_, ct) => { ready.SetResult(); await resume.Task.WaitAsync(ct); return "see_screen\n"; },
            (request, _) => { pendingHeader = request.UserText; return Task.FromResult("press return\n"); },
            (request, _) => { nextHeader = request.UserText; return Task.FromResult("confirm 1,2\npress return\n"); });
        var target = new SteeringTestDesktop();
        using var reviewSession = CreateSession(reviewModel, target);
        var work = reviewSession.SubmitTurnAsync("Observe", fromVoice: false);
        await ready.Task.WaitAsync(TimeSpan.FromSeconds(2));
        var plan = reviewSession.ActiveExecutionPermitForTesting!;
        var review = plan.BeginReview(ActionReviewMode.HardApproval, target.CurrentFocus, new(1, 2), TimeSpan.FromMinutes(1))!;
        resume.SetResult();
        var interrupted = await work.WaitAsync(TimeSpan.FromSeconds(3));
        await reviewSession.SubmitTurnAsync("Start over", fromVoice: false).WaitAsync(TimeSpan.FromSeconds(3));
        check(interrupted.Interrupted && pendingHeader?.Contains("Review: awaiting explicit user approval") == true &&
              nextHeader?.Contains("Review:") == false && plan.LatestReviewOutcome?.Status == ActionReviewStatus.Invalidated &&
              !plan.TryResolveReview(review.Id, review.TurnEpoch, true, target.CurrentFocus) && target.ExecutedTools.Count == 0,
            "Pending review is reported separately, blocks input, expires with its turn, and malformed confirm never permits trailing Return");
    }

    private sealed class ReviewHost(ReviewActionKind risk = ReviewActionKind.Send) : IActionReviewHost
    {
        public ActionReviewPrompt? Prompt { get; private set; }
        public Action<Guid, bool>? Respond { get; private set; }
        public int Inspections { get; private set; }
        public int Hides { get; private set; }
        public bool TargetChanged { get; set; }
        public TaskCompletionSource? HideBarrier { get; init; }
        public TaskCompletionSource Closing { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<ActionReviewTarget?> InspectAsync(WireAction action, CapturedFrame frame,
            DesktopPixel? anchor, LiveFocusIdentity focus, CancellationToken ct)
        {
            Inspections++;
            return Task.FromResult<ActionReviewTarget?>(new(
                action is ConfirmAction ? ReviewActionKind.Pacing : risk, new(16, 20), focus, "TestApp",
                ControlIdentity: TargetChanged ? "changed" : "original"));
        }

        public Task<bool> ShowAsync(ActionReviewPrompt prompt, Action<Guid, bool> respond, CancellationToken ct)
        {
            Prompt = prompt;
            Respond = respond;
            return Task.FromResult(true);
        }

        public Task HideAsync(Guid id)
        {
            if (Prompt?.Id == id) Hides++;
            Closing.TrySetResult();
            return HideBarrier?.Task ?? Task.CompletedTask;
        }
    }

    private static async Task<ActionReviewPrompt> WaitForReviewAsync(AgentSession session)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        ActionReviewPrompt? prompt;
        while ((prompt = session.VisibleReviewForTesting) is null)
            await Task.Delay(5, timeout.Token);
        return prompt;
    }

    private static async Task TestLocalActionReviewsAsync(Action<bool, string> check)
    {
        var soft = new ReviewHost();
        var desktop = new SteeringTestDesktop { ReviewHost = soft };
        ModelTurnRequest? recheck = null;
        var model = new SteeringTestModel(
            (_, _) => Task.FromResult("confirm 40 16,20\nclick\npress return\n"),
            (request, _) => { recheck = request; return Task.FromResult("done\n"); });
        using (var session = CreateSession(model, desktop))
        {
            var report = await session.SubmitTurnAsync("Check this point", false).WaitAsync(TimeSpan.FromSeconds(3));
            check(report.Completed && soft.Hides == 1 && desktop.ExecutedTools.Count == 0 &&
                  desktop.Captures == 2 && recheck?.Images.Count > 0 && recheck.UserText.Contains("Review: pacing elapsed"),
                $"Soft expiry closes the visible pause and sends a fresh frame, not the click/Return tail ({report.StopReason}, captures={desktop.Captures})");
        }

        var standardHost = new ReviewHost();
        var standardDesktop = new SteeringTestDesktop { ReviewHost = standardHost };
        using (var session = CreateSession(new SteeringTestModel((_, _) => Task.FromResult("hotkey alt+s\n")), standardDesktop))
        {
            await session.SubmitTurnAsync("Standard", false).WaitAsync(TimeSpan.FromSeconds(3));
            check(standardHost.Inspections == 0 && standardDesktop.ExecutedTools.SequenceEqual(["hotkey"]),
                "Standard mode does not inspect or intercept shortcuts");
        }

        foreach (string action in new[] { "approve", "deny", "window", "control", "button", "permission", "expiry", "disconnect" })
        {
            double now = 100;
            var host = new ReviewHost();
            var d = new SteeringTestDesktop { ReviewHost = host };
            if (action == "control")
                d.CurrentFocus = d.CurrentFocus with { KeyboardControl = new(1011, 101, 11) };
            var scripted = new SteeringTestModel((_, _) => Task.FromResult("hotkey alt+s\npress return\n"));
            using var session = CreateSession(scripted, d, guardrail: true, clock: () => Volatile.Read(ref now));
            var work = session.SubmitTurnAsync("Send once", false);
            var request = await WaitForReviewAsync(session);
            var ledger = session.ActiveEffectLedgerForTesting!;
            var permit = session.ActiveExecutionPermitForTesting!;
            bool blocked = permit.BlocksDispatch(false) && ledger.IsEmpty && d.ExecutedTools.Count == 0;
            host.Respond!(Guid.NewGuid(), true);
            switch (action)
            {
                case "window": d.CurrentFocus = d.CurrentFocus with { WindowHandle = 202 }; break;
                case "control": d.CurrentFocus = d.CurrentFocus with { KeyboardControl = new(1012, 101, 11) }; break;
                case "button": host.TargetChanged = true; break;
                case "permission": session.DesktopControlEnabled = false; session.DesktopControlEnabled = true; break;
                case "expiry": Volatile.Write(ref now, 116); break;
                case "disconnect": session.InvalidateVoiceSessionGeneration(markSessionInactive: true); break;
            }
            if (action != "expiry")
            {
                host.Respond(request.Id, action != "deny");
                host.Respond(request.Id, true);
            }
            var result = await work.WaitAsync(TimeSpan.FromSeconds(3));
            bool allowed = action == "approve";
            check(blocked && request.TurnEpoch == session.TurnEpoch && request.ResponseGeneration.HasValue &&
                  host.Hides == 1 && permit.IsRevoked && session.VisibleReviewForTesting is null &&
                  d.ExecutedTools.Count == (allowed ? 1 : 0) && ledger.ConfirmedCount == (allowed ? 1 : 0) &&
                  (allowed ? result.Completed && d.ExecutedTools.Single() == "hotkey" : result.Interrupted),
                $"Action review {action}: single approval belongs only to the original live target; no Return tail ({result.StopReason})");
        }

        var cancelled = new ReviewHost();
        var noActions = new SteeringTestDesktop { ReviewHost = cancelled };
        using var cancelSession = CreateSession(new SteeringTestModel(
            (_, _) => Task.FromResult("confirm 8000 1,2\nconfirm.cancel\npress return\n")), noActions, guardrail: true);
        await cancelSession.SubmitTurnAsync("Cancel review", false).WaitAsync(TimeSpan.FromSeconds(3));
        check(cancelled.Prompt is null && noActions.ExecutedTools.Count == 0, "Model cancellation closes the response and cannot authorize trailing input");
    }

    private static async Task TestReviewVoiceAsync(Action<bool, string> check)
    {
        var near = new SpeechUtteranceMetrics(0.09, 0.04, 500, 25);
        foreach (string scenario in new[] { "send", "negated", "payment", "far", "wrong-intent", "stale", "generic", "repaired" })
        {
            var host = new ReviewHost(scenario == "payment" ? ReviewActionKind.Payment : ReviewActionKind.Send);
            var desktop = new SteeringTestDesktop { ReviewHost = host };
            using var session = CreateSession(new SteeringTestModel((_, _) => Task.FromResult("hotkey ctrl+enter\n")), desktop, guardrail: true);
            session.OnVoiceSessionStarted();
            var work = session.SubmitTurnAsync("Review", false);
            var prompt = await WaitForReviewAsync(session);
            if (scenario != "stale")
                session.OnVoiceSpeechStarted("approval");
            session.OnVoicePartialTranscript("确认发送", "approval", near);
            bool pending = desktop.ExecutedTools.Count == 0 && session.VisibleReviewForTesting?.Id == prompt.Id;
            string phrase = scenario switch
            {
                "negated" => "确认先不要发送",
                "wrong-intent" => "确认删除",
                "generic" => "go ahead",
                "payment" => "确认执行",
                _ => "确认发送"
            };
            var metrics = scenario switch
            {
                "far" => near with { PeakRms = .003 },
                "repaired" => near with { TranscriptRepaired = true },
                _ => near
            };
            await session.HandleVoiceFinalTranscriptAsync(phrase, metrics, "approval");
            if (scenario is not ("send" or "negated"))
                host.Respond!(prompt.Id, false);
            var result = await work.WaitAsync(TimeSpan.FromSeconds(3));
            check(pending && desktop.ExecutedTools.Count == (scenario == "send" ? 1 : 0) &&
                  (scenario == "send" ? result.Completed : result.Interrupted),
                $"Voice review {scenario}: only a near-field compatible Final bound at onset may approve ({result.StopReason})");
        }

        var hide = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var racing = new ReviewHost { HideBarrier = hide };
        var target = new SteeringTestDesktop { ReviewHost = racing };
        using var active = CreateSession(new SteeringTestModel((_, _) => Task.FromResult("hotkey alt+s\n")), target, guardrail: true);
        active.OnVoiceSessionStarted();
        var turn = active.SubmitTurnAsync("Send", false);
        var visible = await WaitForReviewAsync(active);
        active.OnVoiceSpeechStarted("correction");
        racing.Respond!(visible.Id, true);
        await racing.Closing.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await active.HandleVoiceFinalTranscriptAsync("不要发送", near, "correction");
        hide.SetResult();
        var stopped = await turn.WaitAsync(TimeSpan.FromSeconds(3));
        check(stopped.Interrupted && target.ExecutedTools.Count == 0 && active.ActiveVoiceHoldCount == 0,
            "A negative Final during HUD dismissal invalidates a physical approval before releasing its speech blocker");

        foreach (string command in new[] { "停", "别发，改给小林" })
        {
            var closing = new ReviewHost { HideBarrier = new(TaskCreationOptions.RunContinuationsAsynchronously) };
            var guarded = new SteeringTestDesktop { ReviewHost = closing };
            ModelTurnRequest? next = null;
            using var session = CreateSession(new SteeringTestModel(
                (_, _) => Task.FromResult("hotkey alt+s\n"),
                (request, _) => { next = request; return Task.FromResult("done\n"); }), guarded, guardrail: true);
            session.OnVoiceSessionStarted();
            var work = session.SubmitTurnAsync("Review draft", false);
            var pending = await WaitForReviewAsync(session);
            session.OnVoiceSpeechStarted("one");
            await session.HandleVoiceFinalTranscriptAsync("然后帮我", near, "one");
            await closing.Closing.Task.WaitAsync(TimeSpan.FromSeconds(2));
            session.OnVoiceSpeechStarted("two");
            await session.HandleVoiceFinalTranscriptAsync(command, near, "two");
            closing.Respond!(pending.Id, true);
            closing.HideBarrier.SetResult();
            var result = await work.WaitAsync(TimeSpan.FromSeconds(3));
            check(guarded.ExecutedTools.Count == 0 && session.ActiveVoiceHoldCount == 0 &&
                  (command == "停" ? result.Interrupted && next is null :
                      result.Completed && next?.UserText.EndsWith(command, StringComparison.Ordinal) == true &&
                      !next.UserText.Contains("然后帮我")),
                $"A closing approval cannot swallow '{command}' or revive its yielded plan");
        }
    }

    private static async Task TestPushToTalkAsync(Action<bool, string> check)
    {
        var near = new SpeechUtteranceMetrics(0.04, 0.025, 500, 25);
        var timeout = TimeSpan.FromSeconds(3);
        var prompts = new ConcurrentQueue<string>();
        Task<string> Capture(ModelTurnRequest request, CancellationToken _)
        {
            prompts.Enqueue(request.UserText);
            return Task.FromResult("done\n");
        }

        using (var session = CreateSession(new SteeringTestModel(Capture, Capture), new SteeringTestDesktop(), ptt: true))
        {
            session.OnVoiceSessionStarted();
            bool quiet = session.OnVoiceSpeechStarted("ambient") is null &&
                session.OnVoiceSpeechStarted("ambient", pushToTalkHeld: true) is null;
            session.OnVoicePartialTranscript("bystander", "ambient", near, identityVerified: true);
            session.OnVoiceStablePartialTranscript("bystander", near, "ambient", identityVerified: true);
            session.OnVoiceSpeechStopped(near, "ambient", "bystander");
            check(quiet && session.ActiveUtteranceIdForTesting is null && !session.IsSpeechStoppedWatchdogArmedForTesting &&
                  !session.HasPendingSpeculativeTurnForTesting && session.UnactedVoiceFragmentCount == 0,
                "Unheld onset never creates a voice frame ticket, partial, watchdog or speculation; a repeated onset cannot arm it");

            long? accepted = session.OnVoiceSpeechStarted("held", pushToTalkHeld: true);
            session.OnVoiceSpeechStopped(near, "held");
            await session.HandleVoiceFinalTranscriptAsync("bystander", near, "ambient");
            await session.HandleVoiceFinalTranscriptAsync("unmapped", near, "server-id");
            await session.HandleVoiceFinalTranscriptAsync("anonymous", near);
            bool protectedOnset = session.IsSpeechStoppedWatchdogArmedForTesting && !session.HasDeferredPreemptedVoiceFragmentsForTesting;
            session.OnVoiceSpeechStarted("later", pushToTalkHeld: false);
            var admitted = await session.HandleVoiceFinalTranscriptAsync("open calendar", near, "held");
            await session.HandleVoiceFinalTranscriptAsync("duplicate", near, "held");
            await session.HandleVoiceFinalTranscriptAsync("bystander", near, "later");
            check(accepted is not null && protectedOnset && admitted is { Completed: true } && prompts.Count == 1 &&
                  prompts.Single().Contains("open calendar") && !prompts.Single().Contains("bystander"),
                "An overlapping, late, anonymous or raw server Final cannot inherit PTT; a held UID survives key-up exactly once");

            session.OnVoiceSpeechStarted("muted", true);
            session.OnVoiceMutedChanged(true);
            session.OnVoiceMutedChanged(false);
            session.OnVoiceSpeechStarted("rejected", true);
            session.OnVoiceSpeechDiscarded("rejected", SpeechDiscardReason.ShortBurst);
            session.OnVoiceSpeechStarted("stale", true);
            session.OnVoiceDisconnected("disconnected");
            session.OnVoiceSessionStarted();
            foreach (string uid in new[] { "muted", "rejected", "stale" })
                await session.HandleVoiceFinalTranscriptAsync("do not resubmit", near, uid);
            check(prompts.Count == 1 && session.ActiveVoiceHoldCount == 0,
                "Mute, discard and voice-session replacement retire PTT bindings");
        }

        var review = new ReviewHost();
        var desktop = new SteeringTestDesktop { ReviewHost = review };
        using (var session = CreateSession(new SteeringTestModel((_, _) => Task.FromResult("hotkey alt+s\n")),
                   desktop, guardrail: true, ptt: true))
        {
            session.OnVoiceSessionStarted();
            var work = session.SubmitTurnAsync("Send draft", false);
            var claim = await WaitForReviewAsync(session);
            session.OnVoiceSpeechStarted("blocked");
            session.OnVoiceSpeechStopped(near, "blocked");
            await session.HandleVoiceFinalTranscriptAsync("确认发送", near, "blocked");
            bool pending = session.ActiveVoiceHoldCount == 0 && session.VisibleReviewForTesting?.Id == claim.Id &&
                           desktop.ExecutedTools.Count == 0;
            session.OnVoiceSpeechStarted("owner", true);
            await session.HandleVoiceFinalTranscriptAsync("确认发送", near, "owner");
            var result = await work.WaitAsync(timeout);
            check(pending && result.Completed && desktop.ExecutedTools.SequenceEqual(["hotkey"]),
                "Only an onset-held approval bound to the visible review releases its one action");
        }

        var oldEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var replacement = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var turns = new SteeringTestModel(
            async (_, ct) => { oldEntered.SetResult(); await Task.Delay(Timeout.Infinite, ct); return "done\n"; },
            async (_, ct) => { replacement.SetResult(); await finish.Task.WaitAsync(ct); return "done\n"; });
        using (var session = CreateSession(turns, new SteeringTestDesktop(), ptt: true))
        {
            session.OnVoiceSessionStarted();
            var prior = session.SubmitTurnAsync("first draft", false);
            await oldEntered.Task.WaitAsync(timeout);
            session.OnVoiceSpeechStarted("prior-held", true);
            var current = session.SubmitTurnAsync("second draft", false);
            await replacement.Task.WaitAsync(timeout);
            bool retired = !session.IsVoiceCommandAdmitted("prior-held") && session.ActiveVoiceHoldCount == 0;
            session.OnVoicePartialTranscript("停", "prior-held", near, identityVerified: true);
            await session.HandleVoiceFinalTranscriptAsync("别发", near, "prior-held");
            finish.SetResult();
            check(retired && (await prior.WaitAsync(timeout)).Interrupted && (await current.WaitAsync(timeout)).Completed,
                "An onset held on the previous task cannot brake or steer a replacement task");
        }

        foreach (bool partial in new[] { false, true })
        {
            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var target = new SteeringTestDesktop();
            var model = new SteeringTestModel(async (_, ct) =>
            {
                ready.SetResult();
                await Task.Delay(Timeout.Infinite, ct);
                return "press return\n";
            }, Capture);
            using var session = CreateSession(model, target, ptt: true);
            session.OnVoiceSessionStarted();
            var work = session.SubmitTurnAsync("Prepare", false);
            await ready.Task.WaitAsync(timeout);
            session.OnVoiceSpeechStarted("normal");
            await session.HandleVoiceFinalTranscriptAsync("change the recipient", near, "normal");
            bool untouched = session.ActiveVoiceHoldCount == 0 && session.ActiveSteeringInboxForTesting?.HasSteered == false;
            session.OnVoiceSpeechStarted("brake");
            if (partial)
            {
                session.OnVoicePartialTranscript("别发", "brake", near, identityVerified: true);
                await work.WaitAsync(timeout);
            }
            await session.HandleVoiceFinalTranscriptAsync("别发，改给小林", near, "brake");
            var report = await work.WaitAsync(timeout);
            check(untouched && report.Interrupted && target.ExecutedTools.Count == 0 &&
                  session.ActiveVoiceHoldCount == 0 && prompts.Count == 1 && !session.HasDeferredPreemptedVoiceFragmentsForTesting,
                $"Unheld speech cannot steer; an urgent brake cancels without executing its replacement (partial={partial})");
        }
    }

    private static async Task TestPersistentVoiceClientTypedDiscardAndPartialMetricsAsync(Action<bool, string> check)
    {
        var discards = new List<(string? Uid, SpeechDiscardReason Reason)>();
        SpeechUtteranceMetrics? deltaMetricsObserved = null;
        double now = 10.0;

        // 1. Direct mode: short burst -> ShortBurst (AllowsCommitRelease == true), far-field -> FarField (true),
        //    ClearAudioBuffer -> Cleared (true), server transcription.failed -> ServerError (false)
        using var client = new PersistentVoiceClient(
            vadConfiguration: new HybridVadConfiguration
            {
                SpeechStartThreshold = 0.015,
                MinOnsetFrames = 1,
                MinSpeechMs = 240,
                MinUtterancePeakRms = 0.030,
                SilenceDurationMs = 120,
                EarlySmartTurnMinSilenceMs = 0
            },
            turnDetectionMode: AzureTurnDetectionMode.ClientEnergyVad,
            outboundSenderOverride: _ => { },
            nowProvider: () => now);
        await client.ConnectDirectAsync();
        client.HandleServerEventJson("""{"type":"session.updated"}""");
        client.SpeechDiscarded += (uid, reason) => discards.Add((uid, reason));
        client.DeltaWithMetricsReceived += (_, _, metrics) => deltaMetricsObserved = metrics;

        // Feed 1 loud frame (20ms < 240ms minSpeechMs) then 200ms silence -> ShortBurst
        byte[] loudFrame = BuildPcm16Sine(amplitude: 3000, durationMs: 20);
        byte[] quietFrame = new byte[960]; // 20ms silence at 24kHz PCM16
        await client.AppendAudioPcm16Async(loudFrame);
        now += 0.02;
        for (int i = 0; i < 8; i++)
        {
            await client.AppendAudioPcm16Async(quietFrame);
            now += 0.02;
        }

        // Feed 15 moderate frames (300ms >= 240ms, RMS ~0.022 >= 0.015 start threshold & < 0.030 far-field floor) then silence -> FarField
        byte[] farFrame = BuildPcm16Sine(amplitude: 1020, durationMs: 20);
        for (int i = 0; i < 15; i++)
        {
            await client.AppendAudioPcm16Async(farFrame);
            now += 0.02;
        }
        for (int i = 0; i < 8; i++)
        {
            await client.AppendAudioPcm16Async(quietFrame);
            now += 0.02;
        }

        // Feed speaking utterance, receive delta (verifying live RMS metrics attached!), then ClearAudioBuffer -> Cleared
        for (int i = 0; i < 5; i++)
        {
            await client.AppendAudioPcm16Async(loudFrame);
            now += 0.02;
        }
        client.HandleServerEventJson("""{"type":"conversation.item.input_audio_transcription.delta","item_id":"item_live","delta":"停"}""");
        await client.ClearAudioBufferAsync();

        // Feed valid speech -> commit -> server transcription.failed -> ServerError (AllowsCommitRelease == false!)
        for (int i = 0; i < 15; i++)
        {
            await client.AppendAudioPcm16Async(loudFrame);
            now += 0.02;
        }
        for (int i = 0; i < 8; i++)
        {
            await client.AppendAudioPcm16Async(quietFrame);
            now += 0.02;
        }
        client.HandleServerEventJson("""{"type":"input_audio_buffer.committed","item_id":"item_err"}""");
        client.HandleServerEventJson("""{"type":"conversation.item.input_audio_transcription.failed","item_id":"item_err","error":{"code":"asr_error","message":"boom"}}""");

        bool reasonsMatch =
            discards.Count == 4 &&
            discards[0].Reason == SpeechDiscardReason.ShortBurst && discards[0].Reason.AllowsCommitRelease() &&
            discards[1].Reason == SpeechDiscardReason.FarField && discards[1].Reason.AllowsCommitRelease() &&
            discards[2].Reason == SpeechDiscardReason.Cleared && discards[2].Reason.AllowsCommitRelease() &&
            discards[3].Reason == SpeechDiscardReason.ServerError && !discards[3].Reason.AllowsCommitRelease();
        bool deltaHadMetrics = deltaMetricsObserved is { PeakRms: > 0.04 };

        check(reasonsMatch && deltaHadMetrics,
            $"v1.29 PR#120: PersistentVoiceClient emits typed SpeechDiscardReason (ShortBurst/FarField/Cleared vs ServerError) and propagates live partial RMS metrics (discards={string.Join(',', discards.Select(d => d.Reason))}, deltaPeak={deltaMetricsObserved?.PeakRms:0.000})");
    }

    private static async Task TestG1HoldAndBenignShortBurstReleaseAsync(Action<bool, string> check)
    {
        var enterReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var modelRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var desktop = new SteeringTestDesktop();
        var model = new SteeringTestModel(
            async (_, ct) =>
            {
                enterReady.TrySetResult();
                await modelRelease.Task.WaitAsync(ct);
                return "press return\n";
            },
            (_, _) => Task.FromResult("say \"Sent\"\ndone\n"));

        using var session = CreateSession(model, desktop, voiceHoldEnabled: true);
        session.OnVoiceSessionStarted();

        Task<AgentTurnReport> turnTask = session.SubmitTurnAsync("Submit form", fromVoice: false);
        await enterReady.Task.WaitAsync(TimeSpan.FromSeconds(2));

        // Speech onset while active turn is running holds the commit barrier!
        session.OnVoiceSpeechStarted("u101");
        modelRelease.TrySetResult();
        await Task.Delay(60);
        bool heldBeforeDiscard = desktop.ExecutedTools.Count == 0 && session.ActiveVoiceHoldCount == 1;

        // Benign ShortBurst discard releases hold -> press return executes cleanly!
        session.OnVoiceSpeechDiscarded("u101", SpeechDiscardReason.ShortBurst);
        var report = await turnTask.WaitAsync(TimeSpan.FromSeconds(3));
        check(heldBeforeDiscard && report.Completed && desktop.ExecutedTools.Contains("press"),
            $"v1.29 PR#120 G1: SpeechStarted holds commit-risk Return and benign ShortBurst discard releases it cleanly (held={heldBeforeDiscard}, tools={string.Join(',', desktop.ExecutedTools)})");
    }

    private static async Task TestOverlappingSpeechAfterTurnCompletionAsync(Action<bool, string> check)
    {
        foreach (string scenario in new[] { "click", "independent", "focus", "noise", "reverse" })
        {
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var requested = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            var desktop = new SteeringTestDesktop();
            var model = new SteeringTestModel(
                async (_, ct) =>
                {
                    entered.SetResult();
                    await finish.Task.WaitAsync(ct);
                    return "done\n";
                },
                (req, _) =>
                {
                    requested.SetResult(req.UserText);
                    return Task.FromResult(scenario == "click" ? "move 100,100\nclick\n" : "press return\n");
                });
            using var session = CreateSession(model, desktop, captureOnStart: true, voiceHoldEnabled: true);
            session.OnVoiceSessionStarted();
            var timeout = TimeSpan.FromSeconds(3);
            var old = session.SubmitTurnAsync("Previous task", fromVoice: false);
            await entered.Task.WaitAsync(timeout);
            bool independent = scenario is "independent" or "focus";
            if (independent)
                session.OnVoiceSpeechStarted("other");
            session.OnVoiceSpeechStarted("a");
            finish.SetResult();
            var prior = await old.WaitAsync(timeout);
            session.OnVoiceSpeechStopped(itemId: "a");
            session.OnVoiceSpeechStarted("b");
            bool held = prior.Completed && session.ActiveVoiceHoldCount == (independent ? 2 : 1);
            if (scenario != "reverse")
                await session.HandleVoiceFinalTranscriptAsync(scenario == "noise" ? "..." : "Choose the item", itemId: "a");
            bool noEarlyAction = !requested.Task.IsCompleted && desktop.ExecutedTools.Count == 0;
            session.OnVoiceSpeechStopped(itemId: "b");
            using var deadline = new CancellationTokenSource(timeout);
            var next = session.HandleVoiceFinalTranscriptAsync("Confirm selection", itemId: "b", ct: deadline.Token);
            if (scenario == "reverse")
                await session.HandleVoiceFinalTranscriptAsync("Choose the item", itemId: "a", ct: deadline.Token);
            string prompt = await requested.Task.WaitAsync(timeout);
            int remaining = session.ActiveVoiceHoldCount;
            bool scoped = remaining == (independent ? 1 : 0);
            if (independent)
            {
                scoped &= session.ActiveExecutionPermitForTesting?.BlocksDispatch(commit: true) == true &&
                          desktop.ExecutedTools.Count == 0;
                if (scenario == "focus")
                    desktop.CurrentFocus = new LiveFocusIdentity(202, 2002, 1);
                session.OnVoiceSpeechDiscarded("other", SpeechDiscardReason.ShortBurst);
            }
            var report = await next.WaitAsync(timeout + timeout);
            bool correctAction = scenario == "focus"
                ? report is { Completed: false } && desktop.ExecutedTools.Count == 0
                : report is { Completed: true } && desktop.ExecutedTools.Count(t => t is "press" or "click") == 1;
            check(held && noEarlyAction && scoped && correctAction && session.ActiveVoiceHoldCount == 0 &&
                  prompt.Contains("Confirm selection") && prompt.Contains("Choose the item") == (scenario is not ("noise" or "reverse")),
                $"A Final spanning turn completion cannot wedge a successor or release another UID ({scenario}, holds={remaining}, tools={string.Join(',', desktop.ExecutedTools)})");
        }
    }

    private static async Task TestG2FailClosedOnServerErrorAndCommitFailedAsync(Action<bool, string> check)
    {
        var enterReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var modelRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var desktop = new SteeringTestDesktop();
        var model = new SteeringTestModel(
            async (_, ct) =>
            {
                enterReady.TrySetResult();
                await modelRelease.Task.WaitAsync(ct);
                return "press return\n";
            });

        using var session = CreateSession(model, desktop, voiceHoldEnabled: true);
        session.OnVoiceSessionStarted();

        Task<AgentTurnReport> turnTask = session.SubmitTurnAsync("Submit form", fromVoice: false);
        await enterReady.Task.WaitAsync(TimeSpan.FromSeconds(2));

        session.OnVoiceSpeechStarted("u201");
        modelRelease.TrySetResult();
        await Task.Delay(60);
        bool heldBeforeError = desktop.ExecutedTools.Count == 0;

        // ASR failure discard MUST fail closed and NEVER release queued press return!
        session.OnVoiceSpeechDiscarded("u201", SpeechDiscardReason.ServerError);
        var report = await turnTask.WaitAsync(TimeSpan.FromSeconds(3));
        check(heldBeforeError && !report.Completed && desktop.ExecutedTools.Count == 0,
            $"v1.29 PR#120 G2: SpeechDiscardReason.ServerError fails closed without executing held Return (tools={desktop.ExecutedTools.Count})");
    }

    private static async Task TestG3CooperativeSteeringYieldAndEffectLedgerAsync(Action<bool, string> check)
    {
        var firstActed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var step2Entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var observedPrompts = new ConcurrentQueue<string>();
        var desktop = new SteeringTestDesktop
        {
            OnExecute = cmd =>
            {
                if (cmd.Action is MoveAction)
                    firstActed.TrySetResult();
            }
        };
        var model = new SteeringTestModel(
            (_, _) => Task.FromResult("move 100,100\nclick\n"),
            async (req, ct) =>
            {
                observedPrompts.Enqueue(req.UserText);
                step2Entered.TrySetResult();
                await Task.Delay(5000, ct); // Suspended in step 2; steering cancels ONLY stepCts!
                return "press return\n";
            },
            (req, _) =>
            {
                observedPrompts.Enqueue(req.UserText);
                return Task.FromResult("say \"Redirected to Yulin\"\ndone\n");
            });

        using var session = CreateSession(model, desktop);
        session.OnVoiceSessionStarted();

        Task<AgentTurnReport> turnTask = session.SubmitTurnAsync("Send email to Bob", fromVoice: false);
        await step2Entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
        long epochBeforeSteer = session.TurnEpoch;

        // Spoken non-brake cooperative steering arrives while step 2 is in flight -> yields step 2, preserves epoch & EffectLedger!
        // (Compound "别发..." brakes now synchronously hard-revoke ExecutionPermit before admission per PR #190 P0, covered in V178.)
        session.OnVoiceSpeechStarted("u301");
        session.OnVoiceSpeechStopped(itemId: "u301");
        var steerMetrics = new SpeechUtteranceMetrics(0.035, 0.020, 500, 25);
        var steerRes = await session.HandleVoiceFinalTranscriptAsync("改成发给玉林", steerMetrics, "u301");
        var report = await turnTask.WaitAsync(TimeSpan.FromSeconds(3));

        var prompts = observedPrompts.ToArray();
        string steeringPrompt = prompts.Length >= 2 ? prompts[1] : string.Empty;
        check(steerRes is null &&
              report.Completed &&
              session.TurnEpoch == epochBeforeSteer &&
              steeringPrompt.Contains("[EffectLedger]", StringComparison.Ordinal) &&
              steeringPrompt.Contains("Update: voice_steering", StringComparison.Ordinal) &&
              steeringPrompt.Contains("Latest user request:", StringComparison.Ordinal) &&
              !steeringPrompt.Contains("Ignore any unexecuted", StringComparison.Ordinal) &&
              steeringPrompt.Contains("改成发给玉林", StringComparison.Ordinal) &&
              !desktop.ExecutedTools.Contains("press"),
            $"v1.29 PR#120 G3: cooperative steering yields stepCts inside same turn/epoch, injects [EffectLedger]+Update: voice_steering, and skips old plan tail");
    }

    private static async Task TestBoundedSteeringInboxAsync(Action<bool, string> check)
    {
        var inbox = new SteeringInbox();
        bool Add(string uid, string text, double now) =>
            inbox.Enqueue(new(uid, text), VoiceRouter.ClassifySteering(text), now, () => true);

        Add("old", "Keep a copy", 1);
        var previous = inbox.Deliver(1);
        Add("a", "change the recipient and then", 10);
        var window = inbox.Window!;
        Add("b", "send to", 10.649);
        bool waiting = !window.Ready.Task.IsCompleted && !Add("a", "duplicate", 10.649);
        var atDeadline = window.WaitAsync(10.650, CancellationToken.None);
        bool expired = atDeadline.IsCompletedSuccessfully;
        await atDeadline;
        var delivered = inbox.Deliver(2);
        check(waiting && expired && inbox.Window is null && previous.Count == 1 &&
              delivered.SequenceEqual([previous[0], new("b", "change the recipient and then send to")]) &&
              inbox.Acknowledge(1) is null && inbox.Acknowledge(2) == "Keep a copy\nchange the recipient and then send to",
            "A second connector at 649ms cannot extend the first deadline or replace unacknowledged steering");

        Add("c", "请帮我", 11);
        Add("d", "把收件人改成", 11.1);
        Add("e", "再给", 11.2);
        bool capped = inbox.Window!.Ready.Task.IsCompleted;
        Add("f", "向右", 11.3);
        check(capped && inbox.Deliver(3).SequenceEqual([new SteeringInboxItem("e", "请帮我把收件人改成再给"), new("f", "向右")]),
            "The third incomplete fragment seals the group; a later instruction stays separate");
        inbox.Acknowledge(3);
        Add("g", "请帮我", 12);
        Add("h", "打开", 12.1);
        bool needsObject = !inbox.Window!.Ready.Task.IsCompleted;
        Add("i", "日历", 12.2);
        check(needsObject && inbox.Deliver(4).SequenceEqual([new SteeringInboxItem("i", "请帮我打开日历")]) &&
              VoiceRouter.ClassifySteering("帮我打开") == SteeringFragment.Incomplete &&
              VoiceRouter.ClassifySteering("and open") == SteeringFragment.Incomplete &&
              VoiceRouter.ClassifySteering("please send") == SteeringFragment.Incomplete &&
              VoiceRouter.ClassifySteering("发送邀请") == SteeringFragment.Complete &&
              VoiceRouter.ClassifySteering("click Send") == SteeringFragment.Complete,
            "A connector plus a dangling verb still waits for its object, without delaying a named button");
        check(VoiceRouter.ClassifySteering("please don't send, change it to") == SteeringFragment.Redirect &&
              VoiceRouter.ClassifySteering("先别发，改成") == SteeringFragment.Redirect &&
              VoiceRouter.ClassifySteering("cancel my meeting") == SteeringFragment.Complete &&
              VoiceRouter.ClassifySteering("停止播放音乐") == SteeringFragment.Complete &&
              VoiceRouter.ClassifySteering("快点") == SteeringFragment.Complete &&
              VoiceRouter.ClassifySteering("right") == SteeringFragment.Complete &&
              VoiceRouter.ClassifySteering("open the photo") == SteeringFragment.Complete &&
              VoiceRouter.ClassifySteering("OPEN.") == SteeringFragment.Incomplete &&
              VoiceRouter.ClassifySteering("改一下收件人…") == SteeringFragment.Incomplete,
            "Brake-and-redirect bypasses a dangling suffix; objects, directions and whole-word verbs remain distinct");
    }

    private static async Task TestSteeringFragmentsAsync(Action<bool, string> check)
    {
        var near = new SpeechUtteranceMetrics(0.035, 0.020, 500, 25);
        var timeout = TimeSpan.FromSeconds(3);
        foreach (string scenario in new[] { "join", "late", "redirect", "mute", "disconnect", "permission", "brake", "handoff", "timeout", "shadow", "off" })
        {
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var requests = new ConcurrentQueue<ModelTurnRequest>();
            var input = scenario == "handoff" ? new PhysicalInputGate(new(0, 0, 0)) : null;
            var elapsed = new System.Diagnostics.Stopwatch();
            long? pictureMs = null;
            var desktop = new SteeringTestDesktop
            {
                PhysicalInput = input,
                LiveFrameTime = () =>
                {
                    if (elapsed.IsRunning)
                        pictureMs ??= elapsed.ElapsedMilliseconds;
                    return StreamThumbnailBuffer.MonotonicNowSeconds();
                }
            };
            var model = new SteeringTestModel(
                (_, _) => Task.FromResult("move 100,100\n"),
                async (_, ct) =>
                {
                    entered.SetResult();
                    // A response can finish normally even after its cancellation has been requested.
                    if (scenario == "timeout")
                        await Task.Delay(Timeout.Infinite, ct);
                    else
                        await finish.Task.WaitAsync(timeout);
                    return "press return\ndone\n";
                },
                (request, _) =>
                {
                    requests.Enqueue(request);
                    return Task.FromResult("done\n");
                });
            var telemetry = new SteeringTestTelemetry();
            var mode = SkydiveEnvConfig.ResolveJevMode(_ => scenario is "shadow" or "off" ? scenario : null);
            double now = 12;
            using var session = CreateSession(model, desktop, clock: scenario == "late" ? () => now : null,
                mode: mode, telemetry: telemetry);
            session.OnVoiceSessionStarted();
            var work = session.SubmitTurnAsync("Draft a message", fromVoice: true);
            await entered.Task.WaitAsync(timeout);
            var old = session.ActiveExecutionPermitForTesting!;
            long epoch = session.TurnEpoch;
            async Task Final(string uid, string text)
            {
                session.OnVoiceSpeechStarted(uid);
                session.OnVoiceSpeechStopped(near, uid);
                await session.HandleVoiceFinalTranscriptAsync(text, near, uid);
            }

            elapsed.Start();
            await Final("s1", "然后帮我");
            bool yielded = old.BlocksDispatch(commit: true) && session.ActiveVoiceHoldCount == 0;
            bool deferred = session.ActiveSteeringInboxForTesting?.Window is not null;
            switch (scenario)
            {
                case "join":
                    await session.HandleVoiceFinalTranscriptAsync("duplicate", near, "s1");
                    await session.HandleVoiceFinalTranscriptAsync("别发", near with { PeakRms = 0.002 }, "far");
                    await Final("s2", "发给 Yulin 说晚上见");
                    break;
                case "late":
                    now += 0.651;
                    await Final("s2", "检查草稿");
                    break;
                case "redirect":
                    await Final("s2", "麻烦别发，改给玉林");
                    break;
                case "mute":
                    session.OnVoiceMutedChanged(true);
                    session.OnVoiceMutedChanged(false);
                    break;
                case "disconnect":
                    session.OnVoiceDisconnected("closed");
                    session.OnVoiceSessionStarted();
                    break;
                case "permission":
                    session.ScreenAccessEnabled = false;
                    session.ScreenAccessEnabled = true;
                    break;
                case "brake":
                    await Final("s2", "请别发");
                    break;
                case "handoff":
                    input!.ObserveScroll();
                    await Final("s2", "检查草稿");
                    break;
            }
            finish.SetResult();
            var report = await work.WaitAsync(timeout);
            var request = requests.SingleOrDefault();
            bool correct = scenario switch
            {
                "join" => request?.UserText.EndsWith("然后帮我发给 Yulin 说晚上见", StringComparison.Ordinal) == true,
                "late" => request?.UserText.EndsWith("然后帮我\n检查草稿", StringComparison.Ordinal) == true,
                "redirect" => request?.UserText.EndsWith("麻烦别发，改给玉林", StringComparison.Ordinal) == true &&
                              !request.UserText.Contains("然后帮我"),
                "mute" or "disconnect" or "permission" or "brake" => report.Interrupted && request is null,
                "handoff" => desktop.HandoffCaptures == 1 && input!.Current is null &&
                             request is { Images.Count: 1 } && request.Images[0].Jpeg[2] == 1 &&
                             request.UserText.Contains("NACK user-input") && request.UserText.Contains("然后帮我检查草稿"),
                "timeout" => pictureMs >= 600 && request is { Images.Count: 1 } && request.UserText.Contains("然后帮我"),
                "off" => !deferred && telemetry.LastDecision is null && request?.UserText.Contains("然后帮我") == true,
                "shadow" => !deferred && request?.UserText.Contains("然后帮我") == true &&
                            telemetry.LastDecision is { } fields && fields["would_hold"] is true &&
                            !fields.Values.Contains("然后帮我"),
                _ => false
            };
            check(yielded && old.IsRevoked && !desktop.ExecutedTools.Contains("press") && correct &&
                  (request is null || report.Completed && session.TurnEpoch == epoch),
                $"Steering {scenario}: one admitted intent, no old Return, no replay after a voice or turn boundary");
        }
    }

    private static async Task TestG4PartialBrakeAndCompoundFinalPromotionAsync(Action<bool, string> check)
    {
        var turnEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var observedPrompts = new ConcurrentQueue<string>();
        var desktop = new SteeringTestDesktop();
        var model = new SteeringTestModel(
            async (req, ct) =>
            {
                observedPrompts.Enqueue(req.UserText);
                turnEntered.TrySetResult();
                await Task.Delay(5000, ct);
                return "press return\n";
            },
            (req, _) =>
            {
                observedPrompts.Enqueue(req.UserText);
                return Task.FromResult("say \"Opening Chrome\"\ndone\n");
            });

        using var session = CreateSession(model, desktop);
        session.OnVoiceSessionStarted();

        Task<AgentTurnReport> turn1 = session.SubmitTurnAsync("Send message", fromVoice: false);
        await turnEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));

        // Partial brake "不对" revokes immediately at soft floor (0.018), then revised Final grows into compound redirect!
        var softMetrics = new SpeechUtteranceMetrics(0.018, 0.010, 220, 11);
        var strongMetrics = new SpeechUtteranceMetrics(0.032, 0.018, 600, 30);
        session.OnVoiceSpeechStarted("u401");
        session.OnVoicePartialTranscript("不对", itemId: "u401", utteranceMetrics: softMetrics);
        var t1Report = await turn1.WaitAsync(TimeSpan.FromSeconds(3));

        // Revised Final promotes cleanly into a replacement turn without reviving old plan!
        var promotedReport = await session.HandleVoiceFinalTranscriptAsync("不对，打开 Chrome", strongMetrics, "u401");
        var prompts = observedPrompts.ToArray();
        check(!t1Report.Completed &&
              desktop.ExecutedTools.Count == 0 &&
              promotedReport is { Completed: true } &&
              prompts.Length == 2 &&
              prompts[1].Contains("不对，打开 Chrome", StringComparison.Ordinal),
            "v1.29 PR#120 G4: partial brake revokes active turn immediately and revised compound Final promotes cleanly");
    }

    private static async Task TestG5ScopedSurvivingHoldsAndMuteFocusDriftAsync(Action<bool, string> check)
    {
        // Part A: Older utterance uA times out while younger utterance uB is still speaking ->
        // uA fails closed via InterruptInternal(discardSpeechHolds: false), keeping uB's hold alive for replacement turn!
        var turnEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var desktop = new SteeringTestDesktop();
        var model = new SteeringTestModel(
            async (_, ct) =>
            {
                turnEntered.TrySetResult();
                await Task.Delay(5000, ct);
                return "done\n";
            },
            (_, _) => Task.FromResult("done\n"));

        using var session = CreateSession(model, desktop, voiceHoldEnabled: true);
        session.OnVoiceSessionStarted();

        Task<AgentTurnReport> turn1 = session.SubmitTurnAsync("Working task", fromVoice: false);
        await turnEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));

        session.OnVoiceSpeechStarted("uA");
        session.OnVoiceSpeechStarted("uB");
        bool twoHolds = session.ActiveVoiceHoldCount == 2;

        // Timeout uA -> interrupts turn1 while preserving uB's hold intact!
        session.OnVoiceAsrCommitTimedOut("uA");
        var t1Report = await turn1.WaitAsync(TimeSpan.FromSeconds(3));
        await Task.Delay(30);
        bool uBSurvived = session.ActiveVoiceHoldCount == 1;

        // Clean up uB hold, then verify Part B: mute after focus drift during active turn preserves _focusDriftedDuringVoiceHold!
        session.OnVoiceSpeechDiscarded("uB", SpeechDiscardReason.ShortBurst);
        bool zeroAfterRelease = session.ActiveVoiceHoldCount == 0;

        var turn2Entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var turn2Release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var model2 = new SteeringTestModel(
            async (_, ct) =>
            {
                turn2Entered.TrySetResult();
                await turn2Release.Task.WaitAsync(ct);
                return "press return\n";
            });
        var desktop2 = new SteeringTestDesktop { CurrentFocus = new LiveFocusIdentity(100, 1001, 1) };
        using var session2 = CreateSession(model2, desktop2, voiceHoldEnabled: true);
        session2.OnVoiceSessionStarted();

        Task<AgentTurnReport> turn2 = session2.SubmitTurnAsync("Send after hold", fromVoice: false);
        await turn2Entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
        session2.OnVoiceSpeechStarted("uC");
        // Focus drifts to another window BEFORE user clicks mute!
        desktop2.CurrentFocus = new LiveFocusIdentity(200, 2002, 1);
        session2.OnVoiceMutedChanged(true);
        bool driftPreservedOnMute = session2.FocusDriftedDuringVoiceHoldForTesting;

        // Now release model -> queued Return MUST abort because focus drifted during hold even though mute released the hold!
        turn2Release.TrySetResult();
        var t2Report = await turn2.WaitAsync(TimeSpan.FromSeconds(3));
        check(twoHolds && !t1Report.Completed && uBSurvived && zeroAfterRelease &&
              driftPreservedOnMute && !t2Report.Completed && desktop2.ExecutedTools.Count == 0,
            $"v1.29 PR#120 G5: older ASR timeout preserves surviving younger hold uB, and mute during active turn preserves focus-drift block");
    }

    private static async Task TestTypedTargetContinuityAsync(Action<bool, string> check)
    {
        var switched = new SteeringTestDesktop { ObserverReady = true, CurrentFocus = new(101, 2002, 1) };
        var switchedModel = new SteeringTestModel((_, _) => Task.FromResult("text Original document\npress return\n"),
            (_, _) => Task.FromResult("done\n"));
        using (var session = CreateSession(switchedModel, switched, captureOnStart: true))
        {
            await session.SubmitTurnAsync("Fill the visible document", false);
            check(switched.Captures >= 1 && switched.ExecutedTools.Count == 0,
                "A window switch after the screenshot blocks the first text chunk and Return");
        }

        var popup = new SteeringTestDesktop { ObserverReady = true };
        popup.OnExecute = cmd =>
        {
            if (cmd.Action is HotkeyAction)
                popup.CurrentFocus = popup.CurrentFocus with { WindowHandle = 2002 };
        };
        var location = new SteeringTestModel((_, _) => Task.FromResult("hotkey ctrl+l\ntext Report\npress return\n"),
            (_, _) => Task.FromResult("done\n"));
        using (var session = CreateSession(location, popup, captureOnStart: true))
        {
            await session.SubmitTurnAsync("Use the location bar", false);
            check(popup.ExecutedTools.SequenceEqual(["hotkey"]),
                "A local shortcut cannot retarget the following text and submit to a different window");
        }

        foreach (string target in new[] { "click", "focus_window \"Editor\"" })
        {
            var changed = new SteeringTestDesktop { ObserverReady = true };
            changed.OnExecute = cmd =>
            {
                if (cmd.Action is ClickAction or FocusWindowAction)
                    changed.CurrentFocus = new(201, 2010, 1);
                else if (cmd.Action is HotkeyAction)
                    changed.CurrentFocus = new(201, 2011, 1);
            };
            var afterTarget = new SteeringTestModel(
                (_, _) => Task.FromResult($"{target}\nhotkey ctrl+l\ntext Report\npress return\n"),
                (_, _) => Task.FromResult("done\n"));
            using var session = CreateSession(afterTarget, changed, captureOnStart: true);
            await session.SubmitTurnAsync("Type into the selected window", false);
            check(changed.ExecutedTools.Count == 2 && changed.ExecutedTools[^1] == "hotkey",
                $"An explicit {target} must pin its new destination before a later popup steals focus");
        }

        foreach (bool verified in new[] { true, false })
        {
            var selected = new SteeringTestDesktop { ObserverReady = true, ReportKeyboardTarget = verified };
            selected.OnExecute = cmd =>
            {
                if (cmd.Action is ClickAction)
                    selected.CurrentFocus = new(202, 2020, 1);
            };
            var selection = new SteeringTestModel((_, _) => Task.FromResult("click\ntext Notes\npress return\n"),
                (_, _) => Task.FromResult("done\n"));
            using var session = CreateSession(selection, selected, captureOnStart: true);
            await session.SubmitTurnAsync("Type in the selected window", false);
            check(selected.ExecutedTools.SequenceEqual(verified ? ["click", "text", "press"] : ["click"]),
                $"Following text requires an acknowledged click destination (verified={verified})");
        }

        foreach (bool drift in new[] { true, false })
        {
            var desktop = new SteeringTestDesktop();
            var original = desktop.CurrentFocus;
            var targets = new List<LiveFocusIdentity?>();
            desktop.OnExecute = cmd =>
            {
                targets.Add(ExecutionPermit.CurrentGuardedFocus);
                if (drift && cmd.Action is TextAction)
                    desktop.CurrentFocus = original with { WindowHandle = 2002 };
            };
            ModelTurnRequest? continuation = null;
            var model = new SteeringTestModel(
                (_, _) => Task.FromResult("text Report\npress return\n"),
                (request, _) => { continuation = request; return Task.FromResult("done\n"); });
            using var session = CreateSession(model, desktop);
            await session.SubmitTurnAsync("Type and submit", false);
            check(targets.Count == (drift ? 1 : 2) && targets.All(t => t == original) &&
                  (!drift || (desktop.ExecutedTools.SequenceEqual(["text"]) && continuation is { Images.Count: 1 } &&
                              continuation.UserText.Contains("input.keyboard_target_changed", StringComparison.Ordinal))),
                $"The text destination stays pinned through Return; a same-process window change requires a new observation (drift={drift})");
        }

        foreach (string followUp in new[] { "press return", "hotkey ctrl+enter", "text More", "hotkey ctrl+a" })
        {
            var desktop = new SteeringTestDesktop { ObserverReady = true };
            desktop.CurrentFocus = desktop.CurrentFocus with { KeyboardControl = new(1081, 101, 8) };
            desktop.OnExecute = cmd =>
            {
                if (cmd.Action is TextAction)
                    desktop.CurrentFocus = desktop.CurrentFocus with { KeyboardControl = new(1082, 101, 8) };
            };
            ModelTurnRequest? retryFrame = null;
            var model = new SteeringTestModel((_, _) => Task.FromResult($"text Original\n{followUp}\npress return\n"),
                (request, _) => { retryFrame = request; return Task.FromResult("done\n"); });
            using var session = CreateSession(model, desktop, captureOnStart: true);
            await session.SubmitTurnAsync("Use the original field", false);
            check(desktop.ExecutedTools.SequenceEqual(["text"]) && retryFrame is { Images.Count: 1 } &&
                  retryFrame.UserText.Contains("input.keyboard_target_changed", StringComparison.Ordinal),
                $"Same-window field drift after typing blocks {followUp} and its tail before a fresh observation");
        }

        foreach (string navigation in new[] { "press tab", "hotkey shift+tab", "hotkey ctrl+l" })
        {
            var desktop = new SteeringTestDesktop { ObserverReady = true };
            desktop.CurrentFocus = desktop.CurrentFocus with { KeyboardControl = new(1081, 101, 8) };
            var pinned = new List<nint?>();
            desktop.OnExecute = cmd =>
            {
                pinned.Add(ExecutionPermit.CurrentGuardedFocus?.KeyboardControl?.Handle);
                if (cmd.RawLine == navigation)
                    desktop.CurrentFocus = desktop.CurrentFocus with { KeyboardControl = new(1082, 101, 8) };
            };
            var model = new SteeringTestModel((_, _) => Task.FromResult($"text First\n{navigation}\ntext Next\npress return\n"),
                (_, _) => Task.FromResult("done\n"));
            using var session = CreateSession(model, desktop, captureOnStart: true);
            await session.SubmitTurnAsync("Navigate inside this window", false);
            check(pinned.SequenceEqual([1081, 1081, 1082, 1082]),
                $"{navigation} may intentionally rebind within the original window; the next text and submit share the new field");
        }

        foreach (string navigation in new[] { "press tab 2", "hotkey ctrl+l", "hotkey rctrl+l", "hotkey roption+d", "hotkey tab" })
        {
            var desktop = new SteeringTestDesktop { ObserverReady = true };
            var initial = new KeyboardControlIdentity(1081, 101, 8);
            desktop.CurrentFocus = desktop.CurrentFocus with { KeyboardControl = initial };
            KeyboardControlIdentity? pinned = null;
            desktop.OnExecute = cmd =>
            {
                if (cmd.RawLine != navigation) return;
                pinned = ExecutionPermit.CurrentGuardedFocus?.KeyboardControl;
                desktop.CurrentFocus = desktop.CurrentFocus with { KeyboardControl = new(1091, 202, 9) };
            };
            var model = new SteeringTestModel((_, _) => Task.FromResult($"{navigation}\ntext Next\npress return\n"),
                (_, _) => Task.FromResult("done\n"));
            using var session = CreateSession(model, desktop, captureOnStart: true);
            await session.SubmitTurnAsync("Navigate before typing", false);
            check(pinned == initial && desktop.ExecutedTools.Count == 1,
                $"Batch-leading {navigation} binds the initial control and cannot authorize another hosted process");
        }

        foreach (var (modifier, key, otherHost, allowed) in new[]
        {
            ("shift", "press tab", true, false),
            ("rshift", "press tab", false, true),
            ("rctrl", "hotkey l", false, true),
            ("ctrl", "press tab", false, false)
        })
        {
            var desktop = new SteeringTestDesktop { ObserverReady = true };
            desktop.CurrentFocus = desktop.CurrentFocus with { KeyboardControl = new(1081, 101, 8) };
            var targets = new List<nint?>();
            desktop.OnExecute = cmd =>
            {
                targets.Add(ExecutionPermit.CurrentGuardedFocus?.KeyboardControl?.Handle);
                if (cmd.Action is HoldAction hold)
                    desktop.Held = [hold.Target];
                else if (cmd.Action is ReleaseAction)
                    desktop.Held = [];
                else if (cmd.RawLine == key)
                    desktop.CurrentFocus = desktop.CurrentFocus with { KeyboardControl = new(1082, otherHost ? 202 : 101, 9) };
            };
            var model = new SteeringTestModel((_, _) => Task.FromResult($"hold {modifier}\n{key}\nrelease\ntext Next\npress return\n"));
            using var session = CreateSession(model, desktop, captureOnStart: true);
            await session.SubmitTurnAsync("Navigate with a held modifier", false);
            check(targets.SequenceEqual(allowed ? [1081, 1081, null, 1082, 1082] : [1081, 1081, null]) &&
                  desktop.ExecutedTools[2] == "release" && desktop.HeldInputs.Count == 0,
                $"Split {modifier} + {key} always releases and rebinds only for local field navigation (otherHost={otherHost}, posted={string.Join(',', desktop.ExecutedTools)})");
        }

        foreach (var (key, split) in new[] { ("shift", false), ("shift", true), ("arrowleft", true), ("arrowright", true) })
        {
            var desktop = new SteeringTestDesktop { ObserverReady = true };
            desktop.CurrentFocus = desktop.CurrentFocus with { KeyboardControl = new(1081, 101, 8) };
            desktop.OnExecute = cmd =>
            {
                if (cmd.Action is ReleaseAction)
                    desktop.Held = [];
                if (cmd.Action is not HoldAction hold) return;
                desktop.Held = [hold.Target];
                if (!split)
                    desktop.CurrentFocus = desktop.CurrentFocus with { KeyboardControl = new(1082, 101, 8) };
            };
            string tail = (key == "shift" ? "press tab\n" : "") + "release\ntext Next\npress return\n";
            var model = new SteeringTestModel(
                (_, _) => Task.FromResult($"hold {key}\n" + (split ? "" : tail)),
                (_, _) =>
                {
                    desktop.CurrentFocus = desktop.CurrentFocus with { KeyboardControl = new(1082, 202, 9) };
                    return Task.FromResult(split ? tail : "done\n");
                });
            using var session = CreateSession(model, desktop, captureOnStart: true);
            await session.SubmitTurnAsync("Navigate in the original field", false);
            check(desktop.ExecutedTools.SequenceEqual(key == "shift" ? ["hold"] : ["hold", "release"]) && desktop.HeldInputs.Count == 0,
                $"A focus change after {key} down allows only release (split={split}, posted={string.Join(',', desktop.ExecutedTools)})");
        }

        foreach (string boundary in new[] { "press tab", "press return", "click" })
        foreach (bool drift in new[] { false, true })
        {
            var desktop = new SteeringTestDesktop { ObserverReady = true };
            desktop.CurrentFocus = desktop.CurrentFocus with { KeyboardControl = new(1081, 101, 8) };
            var typed = new List<nint?>();
            desktop.OnExecute = cmd =>
            {
                if (cmd.Action is HoldAction hold)
                    desktop.Held = [hold.Target];
                else if (cmd.RawLine == "press tab" || cmd.Action is ClickAction)
                    desktop.CurrentFocus = desktop.CurrentFocus with
                    {
                        KeyboardControl = new(1082, drift && cmd.Action is ClickAction ? 202 : 101, 8)
                    };
                else if (cmd.Action is ReleaseAction)
                    desktop.Held = [];
                else if (cmd.Action is TextAction)
                    typed.Add(ExecutionPermit.CurrentGuardedFocus?.KeyboardControl?.Handle);
            };
            var model = new SteeringTestModel(
                (_, _) => Task.FromResult($"hold shift\n{boundary}\n"),
                (_, _) =>
                {
                    if (drift && boundary != "click")
                        desktop.CurrentFocus = desktop.CurrentFocus with { KeyboardControl = new(1083, 101, 8) };
                    return Task.FromResult("release\ntext Next\n");
                },
                (_, _) =>
                {
                    desktop.CurrentFocus = desktop.CurrentFocus with { KeyboardControl = new(1084, 202, 9) };
                    return Task.FromResult("text Fresh\n");
                },
                (_, _) =>
                {
                    desktop.CurrentFocus = desktop.CurrentFocus with { KeyboardControl = new(1084, 202, 9) };
                    return Task.FromResult("click\ntext Recovered\ndone\n");
                });
            using var session = CreateSession(model, desktop, captureOnStart: true);
            await session.SubmitTurnAsync("Continue typing after navigation", false);
            nint lastField = boundary == "press return" ? 1081 : 1082;
            // PR #165: drift revokes focus across responses so Round 3 bare `text Fresh` (at 1084) is blocked until Round 4 left-click (selecting 1082) recovers!
            // When drift=false, Round 2 (lastField) & Round 3 (1084) succeed directly and Round 4 clicks (1082) + types `Recovered`.
            nint?[] expectedTyped = drift ? [1082] : [lastField, 1084, 1082];
            check(desktop.ExecutedTools.Take(3).SequenceEqual(["hold", boundary == "click" ? "click" : "press", "release"]) &&
                  typed.SequenceEqual(expectedTyped),
                $"A held chord carries its verified field through {boundary} and release, and drift enforces cross-response recovery (drift={drift}, typed={string.Join(',', typed)})");
        }

        foreach (bool split in new[] { false, true })
        foreach (bool drift in new[] { false, true })
        {
            var desktop = new SteeringTestDesktop { ObserverReady = true, SearchFocused = true };
            desktop.CurrentFocus = desktop.CurrentFocus with { KeyboardControl = new(1081, 101, 8) };
            var lines = new List<string>();
            desktop.OnExecute = cmd =>
            {
                lines.Add(cmd.RawLine);
                if (drift && cmd.RawLine == "press backspace")
                    desktop.CurrentFocus = desktop.CurrentFocus with { KeyboardControl = new(1082, 101, 8) };
            };
            const string query = "text Notes\npress return\n";
            var model = new SteeringTestModel(
                (_, _) => Task.FromResult("hotkey search\n" + (split ? "" : query)),
                (_, _) => Task.FromResult(split ? query : "done\n"),
                (_, _) => Task.FromResult("done\n"));
            using var session = CreateSession(model, desktop, captureOnStart: true);
            await session.SubmitTurnAsync("Use the open search field", false);
            check(lines.SequenceEqual(drift ? ["hotkey ctrl+a", "press backspace"] :
                ["hotkey ctrl+a", "press backspace", "text Notes", "press return"]),
                $"Reused Search keeps the same native query field beyond Backspace (split={split}, drift={drift}, posted={string.Join(',', lines)})");
        }

        int prefixPosts = 0;
        var interrupted = new SteeringTestDesktop
        {
            BeforePost = command =>
            {
                if (command.Action is not TextAction) return;
                ExecutionPermit.PostInput(false, () => { prefixPosts++; return 1; });
                throw new PartiallyDispatchedOutcomeUnknownException("Text target changed after first chunk.");
            }
        };
        ModelTurnRequest? retry = null;
        var script = new SteeringTestModel(
            (_, _) => Task.FromResult("text Long input\npress return\n"),
            (request, _) => { retry = request; return Task.FromResult("done\n"); });
        using var task = CreateSession(script, interrupted);
        await task.SubmitTurnAsync("Type this once", false);
        check(prefixPosts == 1 && interrupted.ExecutedTools.Count == 0 && retry is { Images.Count: 1 } &&
              retry.UserText.Contains("input.partially_dispatched_outcome_unknown", StringComparison.Ordinal),
            "A partial text receipt cancels coupled Return and re-observes without replaying the prefix");
    }

    private static async Task TestG6FocusDriftDuringVoiceHoldAbortsCommitAsync(Action<bool, string> check)
    {
        var enterReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var modelRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var desktop = new SteeringTestDesktop { CurrentFocus = new LiveFocusIdentity(500, 5001, 1) };
        var model = new SteeringTestModel(
            async (_, ct) =>
            {
                enterReady.TrySetResult();
                await modelRelease.Task.WaitAsync(ct);
                return "press return\n";
            });

        using var session = CreateSession(model, desktop, voiceHoldEnabled: true);
        session.OnVoiceSessionStarted();

        Task<AgentTurnReport> turnTask = session.SubmitTurnAsync("Confirm send", fromVoice: false);
        await enterReady.Task.WaitAsync(TimeSpan.FromSeconds(2));

        session.OnVoiceSpeechStarted("u601");
        modelRelease.TrySetResult();
        await Task.Delay(50);

        // Foreground window changes to a different app while held, then benign ShortBurst releases hold!
        desktop.CurrentFocus = new LiveFocusIdentity(999, 9001, 1);
        session.OnVoiceSpeechDiscarded("u601", SpeechDiscardReason.ShortBurst);

        var report = await turnTask.WaitAsync(TimeSpan.FromSeconds(3));
        check(!report.Completed && desktop.ExecutedTools.Count == 0,
            "v1.29 PR#120 G6: focus drift during voice hold aborts commit-risk Return even after benign ShortBurst release");
    }

    private static async Task TestV156KeyboardFocusLeaseAndQuitSealingAsync(Action<bool, string> check)
    {
        // 1. Classifier covers text, Return/Enter, Ctrl+V, split Ctrl+V, Shift+Insert, and Quit (Alt+F4 / Ctrl+Q, incl. split & repeat rejection).
        bool classifierOk =
            SessionCaptureCoordinator.RequiresKeyboardFocus(new TextAction("hi"), []) &&
            SessionCaptureCoordinator.RequiresKeyboardFocus(new PressKeysAction("return"), []) &&
            SessionCaptureCoordinator.RequiresKeyboardFocus(new HotkeyAction("ctrl+v"), []) &&
            SessionCaptureCoordinator.RequiresKeyboardFocus(new PressKeysAction("v"), ["lctrl"]) &&
            SessionCaptureCoordinator.RequiresKeyboardFocus(new HotkeyAction("shift+insert"), []) &&
            SessionCaptureCoordinator.RequiresKeyboardFocus(new PressKeysAction("insert"), ["rshift"]) &&
            !SessionCaptureCoordinator.RequiresKeyboardFocus(new PressKeysAction("escape"), []) &&
            SessionCaptureCoordinator.IsQuitShortcut(new HotkeyAction("alt+f4"), [], out bool rep1) && !rep1 &&
            SessionCaptureCoordinator.IsQuitShortcut(new PressKeysAction("f4"), ["lalt"], out bool rep2) && !rep2 &&
            SessionCaptureCoordinator.IsQuitShortcut(new HotkeyAction("ctrl+q"), [], out bool rep3) && !rep3 &&
            SessionCaptureCoordinator.IsQuitShortcut(new PressKeysAction("f4", Repeat: 2), ["lalt"], out bool rep4) && rep4;
        check(classifierOk,
            "v1.56 #165: keyboard focus, paste, and quit classifiers handle chords, split held modifiers, and repeated quit detection");

        // 2. Cross-response KeyboardFocusLoss blocks text, Return, Ctrl+V, and right-click non-recovery, then recovers on left-click!
        {
            var desktop = new SteeringTestDesktop { ObserverReady = true };
            desktop.CurrentFocus = new LiveFocusIdentity(101, 1001, 1) with { KeyboardControl = new(2001, 101, 8) };
            var model = new SteeringTestModel(
                (_, _) =>
                {
                    // Drift window before Round 1 text so Round 1 loses focus!
                    desktop.CurrentFocus = new LiveFocusIdentity(202, 2002, 1) with { KeyboardControl = new(3001, 202, 9) };
                    return Task.FromResult("text Lost1\n");
                },
                (_, _) => Task.FromResult("hotkey ctrl+v\n"),
                (_, _) => Task.FromResult("press return\n"),
                (_, _) => Task.FromResult("click right\ntext StillBlocked\n"),
                (_, _) => Task.FromResult("click\ntext RecoveredAfterLeftClick\ndone\n"));
            using var session = CreateSession(model, desktop, captureOnStart: true);
            var report = await session.SubmitTurnAsync("Type safely after drift", false);
            bool blockedUntilLeftClick =
                report.Completed &&
                desktop.ExecutedTools.SequenceEqual(["click", "click", "text"]) &&
                !desktop.ExecutedTools.Contains("hotkey") &&
                !desktop.ExecutedTools.Contains("press");
            check(blockedUntilLeftClick,
                $"v1.56 #165: lost keyboard focus persists across responses blocking paste/Return/right-click until explicit left-click recovery (tools={string.Join(',', desktop.ExecutedTools)})");
        }

        // 3. Cross-response split `text` (Round 1) -> `press return` (Round 2): succeeds on same control, blocks on control drift!
        foreach (bool driftBetweenRounds in new[] { false, true })
        {
            var desktop = new SteeringTestDesktop { ObserverReady = true };
            desktop.CurrentFocus = new LiveFocusIdentity(101, 1001, 1) with { KeyboardControl = new(4001, 101, 8) };
            var model = new SteeringTestModel(
                (_, _) => Task.FromResult("text Query\n"),
                (_, _) =>
                {
                    if (driftBetweenRounds)
                        desktop.CurrentFocus = desktop.CurrentFocus with { KeyboardControl = new(4002, 101, 8) };
                    return Task.FromResult("press return\ndone\n");
                },
                (_, _) => Task.FromResult("done\n"));
            using var session = CreateSession(model, desktop, captureOnStart: true);
            await session.SubmitTurnAsync("Split text and return", false);
            bool splitOk = driftBetweenRounds
                ? desktop.ExecutedTools.SequenceEqual(["text"])
                : desktop.ExecutedTools.SequenceEqual(["text", "press"]);
            check(splitOk,
                $"v1.56 #165: split text->Return across responses enforces original control identity (drift={driftBetweenRounds}, tools={string.Join(',', desktop.ExecutedTools)})");
        }

        // 4. Dual-stage Quit sealing: `hotkey alt+f4` seals trailing `text`/`done`, forces fresh observation, and rejects repeated quit!
        {
            var desktop = new SteeringTestDesktop { ObserverReady = true };
            bool round2HadFreshFrame = false;
            var model = new SteeringTestModel(
                (_, _) => Task.FromResult("hotkey alt+f4\ntext ShouldNeverRun\ndone\n"),
                (req, _) =>
                {
                    round2HadFreshFrame = req.Images.Count == 1;
                    return Task.FromResult("done\n");
                });
            using var session = CreateSession(model, desktop, captureOnStart: true);
            var report = await session.SubmitTurnAsync("Close window", false);
            bool quitSealedOk = report.Completed &&
                                report.StepsExecuted == 2 &&
                                desktop.ExecutedTools.SequenceEqual(["hotkey"]) &&
                                round2HadFreshFrame;

            var desktop2 = new SteeringTestDesktop { ObserverReady = true };
            desktop2.OnExecute = cmd => { if (cmd.Action is HoldAction h) desktop2.Held = [h.Target]; };
            var model2 = new SteeringTestModel(
                (_, _) => Task.FromResult("hold alt\npress f4 2\n"),
                (_, _) => Task.FromResult("done\n"));
            using var session2 = CreateSession(model2, desktop2, captureOnStart: true);
            await session2.SubmitTurnAsync("Reject repeated quit", false);
            bool repeatQuitRejected = !desktop2.ExecutedTools.Contains("press");

            check(quitSealedOk && repeatQuitRejected,
                $"v1.56 #165: Alt+F4 seals trailing commands/done, forces fresh post-quit screenshot, and rejects repeated quit (steps={report.StepsExecuted}, tools={string.Join(',', desktop.ExecutedTools)}, repBlocked={repeatQuitRejected})");
        }

        // 5. Round-1 P0 + P1 regressions:
        // (a) Sequential DOWN chord prefixes (`ctrl+v+alt`, `alt+f4+shift`, `ctrl+a+v`) never bypass focus/quit classifiers.
        bool prefixChordsOk =
            SessionCaptureCoordinator.RequiresKeyboardFocus(new HotkeyAction("ctrl+v+alt"), []) &&
            SessionCaptureCoordinator.RequiresKeyboardFocus(new HotkeyAction("ctrl+a+v"), []) &&
            SessionCaptureCoordinator.IsSubmitAction(new HotkeyAction("ctrl+enter"), []) &&
            SessionCaptureCoordinator.IsSubmitAction(new HoldAction("return"), []) &&
            SessionCaptureCoordinator.IsQuitShortcut(new HotkeyAction("alt+f4+shift"), [], out bool rep5) && !rep5 &&
            SessionCaptureCoordinator.IsQuitShortcut(new HotkeyAction("alt+f4+a"), [], out bool rep6) && rep6;

        // (b) Cross-response split `text` -> `hotkey ctrl+enter` & split `hold ctrl` + `press enter` catch control drift!
        bool splitChordBlocked;
        {
            var desktop = new SteeringTestDesktop { ObserverReady = true };
            desktop.CurrentFocus = new LiveFocusIdentity(101, 1001, 1) with { KeyboardControl = new(5001, 101, 8) };
            desktop.OnExecute = cmd => { if (cmd.Action is HoldAction h) desktop.Held = [h.Target]; else if (cmd.Action is ReleaseAction) desktop.Held = []; };
            var model = new SteeringTestModel(
                (_, _) => Task.FromResult("text Draft\n"),
                (_, _) =>
                {
                    desktop.CurrentFocus = desktop.CurrentFocus with { KeyboardControl = new(5002, 101, 8) };
                    return Task.FromResult("hold ctrl\npress enter\n");
                },
                (_, _) => Task.FromResult("done\n"));
            using var session = CreateSession(model, desktop, captureOnStart: true);
            await session.SubmitTurnAsync("Split hold ctrl + enter drift", false);
            splitChordBlocked = !desktop.ExecutedTools.Contains("press");
        }

        // (c) P0: Disabling ScreenAccessEnabled right after focus loss/Quit NEVER performs fallback capture!
        bool noCaptureWhenRevoked;
        {
            var desktop = new SteeringTestDesktop { ObserverReady = true };
            int postQuitCaptures = 0;
            AgentSession? sessionRef = null;
            desktop.OnExecute = cmd =>
            {
                if (cmd.Action is HotkeyAction)
                    sessionRef!.ScreenAccessEnabled = false;
            };
            var model = new SteeringTestModel(
                (_, _) => Task.FromResult("hotkey alt+f4\n"),
                (req, _) => { postQuitCaptures += req.Images.Count; return Task.FromResult("done\n"); });
            using var session = CreateSession(model, desktop, captureOnStart: true);
            sessionRef = session;
            var rep = await session.SubmitTurnAsync("Quit then revoke screen", false);
            noCaptureWhenRevoked = !rep.Completed && rep.StopReason == "capture_permission_revoked" && postQuitCaptures == 0;
        }

        // (d) Unverified `focus_window` (null KeyboardTarget when another window stole focus) NEVER clears KeyboardFocusLoss!
        bool focusWindowFailClosed;
        {
            var desktop = new SteeringTestDesktop { ObserverReady = true, ReportKeyboardTarget = false };
            desktop.CurrentFocus = new LiveFocusIdentity(101, 1001, 1) with { KeyboardControl = new(6001, 101, 8) };
            var model = new SteeringTestModel(
                (_, _) =>
                {
                    desktop.CurrentFocus = new LiveFocusIdentity(202, 2002, 1) with { KeyboardControl = new(6002, 202, 9) };
                    return Task.FromResult("text Drift\n");
                },
                (_, _) => Task.FromResult("focus_window WindowA\ntext ShouldStayBlocked\n"),
                (_, _) => Task.FromResult("done\n"));
            using var session = CreateSession(model, desktop, captureOnStart: true);
            await session.SubmitTurnAsync("Focus window stolen", false);
            focusWindowFailClosed = !desktop.ExecutedTools.Contains("text");
        }

        // (e) Standalone `hotkey alt+f4` binds observedWindow so window drift A->B before dispatch blocks closing B!
        bool quitBoundToObservedWindow;
        {
            var desktop = new SteeringTestDesktop { ObserverReady = true };
            desktop.CurrentFocus = new LiveFocusIdentity(101, 1001, 1) with { KeyboardControl = new(7001, 101, 8) };
            var model = new SteeringTestModel(
                (_, _) =>
                {
                    desktop.CurrentFocus = new LiveFocusIdentity(202, 2002, 1) with { KeyboardControl = new(7002, 202, 9) };
                    return Task.FromResult("hotkey alt+f4\n");
                },
                (_, _) => Task.FromResult("done\n"));
            using var session = CreateSession(model, desktop, captureOnStart: true);
            await session.SubmitTurnAsync("Close only observed window", false);
            quitBoundToObservedWindow = !desktop.ExecutedTools.Contains("hotkey");
        }

        // (f) Non-steering voice-hold focus drift (released by ShortBurst) blocks ordinary `text`!
        bool voiceDriftBlocksText;
        {
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var desktop = new SteeringTestDesktop { ObserverReady = true };
            desktop.CurrentFocus = new LiveFocusIdentity(101, 1001, 1) with { KeyboardControl = new(8001, 101, 8) };
            var model = new SteeringTestModel(
                async (_, ct) => { entered.TrySetResult(); await release.Task.WaitAsync(ct); return "text AfterVoiceDrift\n"; },
                (_, _) => Task.FromResult("done\n"));
            using var session = CreateSession(model, desktop, captureOnStart: true);
            session.OnVoiceSessionStarted();
            var task = session.SubmitTurnAsync("Type after speech drift", false);
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
            session.OnVoiceSpeechStarted("uDriftText");
            desktop.CurrentFocus = new LiveFocusIdentity(202, 2002, 1) with { KeyboardControl = new(8002, 202, 9) };
            session.OnVoiceSpeechDiscarded("uDriftText", SpeechDiscardReason.ShortBurst);
            release.TrySetResult();
            await task.WaitAsync(TimeSpan.FromSeconds(3));
            voiceDriftBlocksText = !desktop.ExecutedTools.Contains("text");
        }

        check(prefixChordsOk && splitChordBlocked && noCaptureWhenRevoked && focusWindowFailClosed &&
              quitBoundToObservedWindow && voiceDriftBlocksText,
            $"v1.56 R1 P0/P1s: sequential chord prefixes, split ctrl+enter, revoked screen-access zero-capture, fail-closed focus_window, observedWindow-bound Alt+F4, and voice-drift text block (prefix={prefixChordsOk}, split={splitChordBlocked}, noCap={noCaptureWhenRevoked}, fw={focusWindowFailClosed}, quitWin={quitBoundToObservedWindow}, vDrift={voiceDriftBlocksText})");

        // 6. Round-2 P0 + P1 regressions:
        // (a) P0: Revoking ScreenAccessEnabled during CaptureAfterInputAsync (even toggled false->true) NEVER archives or sends the frame;
        //     revoking right before StreamTurnAsync (during OnInspect) also stops before sending the outbound image!
        bool midCaptureRevokeClean;
        {
            var desktop = new SteeringTestDesktop { ObserverReady = true };
            var archive = new SteeringTestArchive();
            int round2Calls = 0;
            AgentSession? sessionRef = null;
            desktop.OnCaptureAfterInput = () =>
            {
                sessionRef!.ScreenAccessEnabled = false;
                sessionRef!.ScreenAccessEnabled = true;
            };
            var model = new SteeringTestModel(
                (_, _) => Task.FromResult("hotkey alt+f4\n"),
                (_, _) => { round2Calls++; return Task.FromResult("done\n"); });
            using var session = CreateSession(model, desktop, captureOnStart: true, archive: archive);
            sessionRef = session;
            var rep = await session.SubmitTurnAsync("Revoke mid CaptureAfterInput", false);
            midCaptureRevokeClean = !rep.Completed && rep.StopReason == "capture_permission_revoked" &&
                                    archive.RecordedCount == 1 && round2Calls == 0;
        }
        bool preSendRevokeClean;
        {
            var desktop = new SteeringTestDesktop { ObserverReady = true };
            int inspectCount = 0;
            int round2Calls = 0;
            AgentSession? sessionRef = null;
            desktop.OnInspect = () =>
            {
                if (++inspectCount == 2)
                    sessionRef!.ScreenAccessEnabled = false;
            };
            var model = new SteeringTestModel(
                (_, _) => Task.FromResult("hotkey alt+f4\n"),
                (_, _) => { round2Calls++; return Task.FromResult("done\n"); });
            using var session = CreateSession(model, desktop, captureOnStart: true);
            sessionRef = session;
            var rep = await session.SubmitTurnAsync("Revoke right before model send", false);
            preSendRevokeClean = !rep.Completed && rep.StopReason == "capture_permission_revoked" && round2Calls == 0;
        }

        // (b) P1: Same-window control drift during voice hold + ShortBurst release invalidates in-flight non-commit text permit!
        bool sameWindowVoiceControlDriftBlocked;
        {
            var desktop = new SteeringTestDesktop { ObserverReady = true };
            desktop.CurrentFocus = new LiveFocusIdentity(101, 1001, 1) with { KeyboardControl = new(9001, 101, 8) };
            AgentSession? sessionRef = null;
            bool injected = false;
            desktop.BeforePost = cmd =>
            {
                if (!injected && cmd.Action is TextAction)
                {
                    injected = true;
                    sessionRef!.OnVoiceSpeechStarted("uSameWinCtrl");
                    desktop.CurrentFocus = desktop.CurrentFocus with { KeyboardControl = new(9002, 101, 8) };
                    sessionRef!.OnVoiceSpeechDiscarded("uSameWinCtrl", SpeechDiscardReason.ShortBurst);
                    desktop.CurrentFocus = desktop.CurrentFocus with { KeyboardControl = new(9001, 101, 8) };
                }
            };
            var model = new SteeringTestModel(
                (_, _) => Task.FromResult("text ShouldBeWithheld\n"),
                (_, _) => Task.FromResult("done\n"));
            using var session = CreateSession(model, desktop, captureOnStart: true, voiceHoldEnabled: true);
            sessionRef = session;
            session.OnVoiceSessionStarted();
            await session.SubmitTurnAsync("Mid-setup same-window control drift", false);
            sameWindowVoiceControlDriftBlocked = injected && !desktop.ExecutedTools.Contains("text");
        }

        // (c) P1: First `hold return` preserves keyboardTarget so same-batch subsequent input cannot land in another control!
        bool holdReturnPinsControl;
        {
            var desktop = new SteeringTestDesktop { ObserverReady = true };
            desktop.CurrentFocus = new LiveFocusIdentity(101, 1001, 1) with { KeyboardControl = new(9101, 101, 8) };
            desktop.OnExecute = cmd =>
            {
                if (cmd.Action is HoldAction h)
                {
                    desktop.Held = [h.Target];
                    desktop.CurrentFocus = desktop.CurrentFocus with { KeyboardControl = new(9102, 101, 8) };
                }
                else if (cmd.Action is ReleaseAction)
                {
                    desktop.Held = [];
                }
            };
            var model = new SteeringTestModel(
                (_, _) => Task.FromResult("hold return\ntext WrongControlAfterHoldReturn\n"),
                (_, _) => Task.FromResult("done\n"));
            using var session = CreateSession(model, desktop, captureOnStart: true);
            await session.SubmitTurnAsync("Hold return pins control", false);
            holdReturnPinsControl = desktop.ExecutedTools.SequenceEqual(["hold"]);
        }

        // (d) P1: Immediate voice steering right after `hotkey alt+f4` still forces CaptureAfterInputAsync (never stale CaptureScreenAsync)!
        bool steeringAfterQuitForcesFresh;
        {
            var desktop = new SteeringTestDesktop { ObserverReady = true };
            int round2Images = 0;
            AgentSession? sessionRef = null;
            desktop.OnExecute = cmd =>
            {
                if (cmd.Action is HotkeyAction)
                    _ = sessionRef!.HandleVoiceFinalTranscriptAsync("改打开设置", new SpeechUtteranceMetrics(0.020, 0.012, 300, 15), "uSteerAfterQuit");
            };
            var model = new SteeringTestModel(
                (_, _) => Task.FromResult("hotkey alt+f4\n"),
                (req, _) => { round2Images = req.Images.Count; return Task.FromResult("done\n"); });
            using var session = CreateSession(model, desktop, captureOnStart: true);
            sessionRef = session;
            session.OnVoiceSessionStarted();
            var rep = await session.SubmitTurnAsync("Quit then immediate steering", false);
            steeringAfterQuitForcesFresh = rep.Completed && desktop.HandoffCaptures >= 1 && round2Images == 1;
        }

        check(midCaptureRevokeClean && preSendRevokeClean && sameWindowVoiceControlDriftBlocked &&
              holdReturnPinsControl && steeringAfterQuitForcesFresh,
            $"v1.56 R2 P0/P1s: mid-capture & pre-send screen-revoke guards, same-window voice control-drift permit invalidation, hold-return target pinning, and steering post-quit CaptureAfterInputAsync (midCap={midCaptureRevokeClean}, preSend={preSendRevokeClean}, ctrlDrift={sameWindowVoiceControlDriftBlocked}, holdRet={holdReturnPinsControl}, steerFresh={steeringAfterQuitForcesFresh})");

        // 7. Round-3 P0 + P1 regressions:
        // (a) P0: Soft sleep WaitForEarlyExitAsync (no thumbnail) checks screen-access revision before/after wait!
        bool earlyExitSleepRevokeClean;
        {
            var desktop = new SteeringTestDesktop { ObserverReady = true };
            var archive = new SteeringTestArchive();
            int round2Images = -1;
            AgentSession? sessionRef = null;
            desktop.OnWaitForEarlyExit = () =>
            {
                sessionRef!.ScreenAccessEnabled = false;
                sessionRef!.ScreenAccessEnabled = true;
            };
            var model = new SteeringTestModel(
                (_, _) => Task.FromResult("sleep 100\n"),
                (req, _) => { round2Images = req.Images.Count; return Task.FromResult("done\n"); });
            using var session = CreateSession(model, desktop, captureOnStart: true, archive: archive);
            sessionRef = session;
            var rep = await session.SubmitTurnAsync("Soft sleep revoke toggle", false);
            earlyExitSleepRevokeClean = rep.Completed && archive.RecordedCount == 1 && round2Images == 0;
        }

        // (b) P0: Budget-exhausted summary request checks screen-access revision before sending outbound nextImages!
        bool budgetSummaryRevokeClean;
        {
            var desktop = new SteeringTestDesktop { ObserverReady = true };
            int modelCalls = 0;
            AgentSession? sessionRef = null;
            var model = new SteeringTestModel(
                (_, _) => { modelCalls++; return Task.FromResult("hold lctrl\n"); },
                (_, _) => { modelCalls++; return Task.FromResult("say should_never_run\ndone\n"); });
            using var session = CreateSession(model, desktop, captureOnStart: true, maxSteps: 1);
            sessionRef = session;
            desktop.OnExecute = cmd => { if (cmd.Action is HoldAction h) desktop.Held = [h.Target]; };
            desktop.OnReleaseAllHeldInputs = () => sessionRef!.ScreenAccessEnabled = false;
            var rep = await session.SubmitTurnAsync("Budget summary revoke", false);
            budgetSummaryRevokeClean = !rep.Completed && rep.StopReason == "capture_permission_revoked" && modelCalls == 1;
        }

        // (c) P1: Revoking (even false->true) during initial turn-start capture immediately aborts with capture_permission_revoked!
        bool initCaptureRevokeAborts;
        {
            var desktop = new SteeringTestDesktop { ObserverReady = true };
            var archive = new SteeringTestArchive();
            int modelCalls = 0;
            AgentSession? sessionRef = null;
            desktop.OnCaptureScreen = () =>
            {
                sessionRef!.ScreenAccessEnabled = false;
                sessionRef!.ScreenAccessEnabled = true;
            };
            var model = new SteeringTestModel(
                (_, _) => { modelCalls++; return Task.FromResult("hotkey alt+f4\n"); });
            using var session = CreateSession(model, desktop, captureOnStart: true, archive: archive);
            sessionRef = session;
            var rep = await session.SubmitTurnAsync("Init capture revoke toggle", false);
            initCaptureRevokeAborts = !rep.Completed && rep.StopReason == "capture_permission_revoked" &&
                                      archive.RecordedCount == 0 && modelCalls == 0 && desktop.ExecutedTools.Count == 0;
        }

        // (d) P1: Active voice hold (BEFORE ShortBurst release!) blocks plain `text` on same-window control drift A->B!
        bool activeVoiceHoldControlDriftBlocked;
        {
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var desktop = new SteeringTestDesktop { ObserverReady = true };
            desktop.CurrentFocus = new LiveFocusIdentity(101, 1001, 1) with { KeyboardControl = new(9201, 101, 8) };
            var model = new SteeringTestModel(
                async (_, ct) => { entered.TrySetResult(); await release.Task.WaitAsync(ct); return "text DuringActiveVoiceHold\n"; },
                (_, _) => Task.FromResult("done\n"));
            using var session = CreateSession(model, desktop, captureOnStart: true, voiceHoldEnabled: true);
            session.OnVoiceSessionStarted();
            var task = session.SubmitTurnAsync("Active voice hold same-window drift", false);
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
            session.OnVoiceSpeechStarted("uActiveHoldDrift");
            desktop.CurrentFocus = desktop.CurrentFocus with { KeyboardControl = new(9202, 101, 8) };
            release.TrySetResult();
            await task.WaitAsync(TimeSpan.FromSeconds(3));
            session.OnVoiceSpeechDiscarded("uActiveHoldDrift", SpeechDiscardReason.ShortBurst);
            activeVoiceHoldControlDriftBlocked = !desktop.ExecutedTools.Contains("text");
        }

        check(earlyExitSleepRevokeClean && budgetSummaryRevokeClean && initCaptureRevokeAborts && activeVoiceHoldControlDriftBlocked,
            $"v1.56 R3 P0/P1s: WaitForEarlyExitAsync revoke guard, budget-summary revoke guard, initial-capture revoke fail-closed, and active-voice-hold same-window control-drift text block (sleep={earlyExitSleepRevokeClean}, budget={budgetSummaryRevokeClean}, init={initCaptureRevokeAborts}, activeHold={activeVoiceHoldControlDriftBlocked})");

        // 8. Round-4 P0 + P1 regressions:
        // (a) P0: Handoff post-stage / post-telemetry ScreenAccess revocation immediately before StreamTurnAsync blocks send!
        bool handoffPreSendRevokeClean;
        {
            var gate = new PhysicalInputGate(new(0, 0, 0));
            var desktop = new SteeringTestDesktop { ObserverReady = true, PhysicalInput = gate };
            var telemetry = new SteeringTestTelemetry();
            int round2Calls = 0;
            AgentSession? sessionRef = null;
            bool yielded = false;
            desktop.BeforePost = cmd =>
            {
                if (!yielded && cmd.Action is TextAction)
                {
                    yielded = true;
                    gate.ObserveScroll();
                }
            };
            telemetry.OnEvent = (ev, fields) =>
            {
                if (ev == "continuation.input" && fields?.GetValueOrDefault("trigger") as string == "physical_yield_nack")
                    sessionRef!.ScreenAccessEnabled = false;
            };
            var model = new SteeringTestModel(
                (_, _) => Task.FromResult("text TriggerHandoff\n"),
                (_, _) => { round2Calls++; return Task.FromResult("done\n"); });
            using var session = CreateSession(model, desktop, captureOnStart: true, telemetry: telemetry);
            sessionRef = session;
            var rep = await session.SubmitTurnAsync("Handoff revoke right before StreamTurnAsync", false);
            handoffPreSendRevokeClean = yielded && !rep.Completed && rep.StopReason == "capture_permission_revoked" && round2Calls == 0;
        }

        // (b) P0: recall_screen frames bound to original read-time revision NEVER get re-authorized after false->true toggle!
        bool recallNoReauth;
        {
            var desktop = new SteeringTestDesktop { ObserverReady = true };
            var archive = new SteeringTestArchive
            {
                RecallResult = [new FrameAttachment([0xff, 0xd8, 0x09, 0xff, 0xd9], 1000, 500, "recalled_old")]
            };
            int round2Images = -1;
            AgentSession? sessionRef = null;
            desktop.OnWaitForEarlyExit = () =>
            {
                sessionRef!.ScreenAccessEnabled = false;
                sessionRef!.ScreenAccessEnabled = true;
            };
            var model = new SteeringTestModel(
                (_, _) => Task.FromResult("recall_screen seq 1\nsleep 100\n"),
                (req, _) => { round2Images = req.Images.Count; return Task.FromResult("done\n"); });
            using var session = CreateSession(model, desktop, captureOnStart: true, archive: archive);
            sessionRef = session;
            var rep = await session.SubmitTurnAsync("Recall revoke toggle", false);
            recallNoReauth = rep.Completed && round2Images == 0;
        }

        // (c) + (d) P1: Promoted speculative frame retains original capture-time revision (catching false->true toggle)
        //     AND early capture_permission_revoked cancels the unconsumed promoted speculative response before CompleteTurn!
        bool promotedSpecRevokeCancels;
        {
            var desktop = new SteeringTestDesktop { ObserverReady = true };
            var archive = new SteeringTestArchive();
            var telemetry = new SteeringTestTelemetry();
            var model = new SteeringTestModel((_, _) => Task.FromResult("text FallbackShouldNotRun\ndone\n"))
            {
                EnableSpeculative = true
            };
            AgentSession? sessionRef = null;
            telemetry.OnEvent = (ev, _) =>
            {
                if (ev == "turn.start")
                {
                    sessionRef!.ScreenAccessEnabled = false;
                    sessionRef!.ScreenAccessEnabled = true;
                }
            };
            using var session = CreateSession(model, desktop, captureOnStart: true, telemetry: telemetry, archive: archive, enableSpeculative: true);
            sessionRef = session;
            session.OnVoiceSessionStarted();
            session.OnVoiceSpeechStarted("uSpecRevoke");
            session.OnVoicePartialTranscript("打开记事本", "uSpecRevoke");
            session.OnVoiceSpeechStopped(new SpeechUtteranceMetrics(0.025, 0.015, 350, 18), "uSpecRevoke", "打开记事本");
            await model.SpeculativeStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
            var rep = await session.HandleVoiceFinalTranscriptAsync("打开记事本", new SpeechUtteranceMetrics(0.025, 0.015, 350, 18), "uSpecRevoke");
            promotedSpecRevokeCancels = rep is not null && !rep.Completed &&
                                        rep.StopReason == "capture_permission_revoked" &&
                                        archive.RecordedCount == 0 &&
                                        model.CancelledPromotedIds.Count >= 1 &&
                                        desktop.ExecutedTools.Count == 0;
        }

        check(handoffPreSendRevokeClean && recallNoReauth && promotedSpecRevokeCancels,
            $"v1.56 R4 P0/P1s: handoff pre-StreamTurnAsync revoke guard, recall_screen original-revision binding, and promoted speculative original-revision + cancel-before-CompleteTurn (handoff={handoffPreSendRevokeClean}, recall={recallNoReauth}, spec={promotedSpecRevokeCancels})");

        // 9. Round-5 P1 regression: Revoking ScreenAccessEnabled (even toggled false->true) WHILE awaiting an in-flight
        //    promoted speculative stream cancels the promoted stream by ID, drops late deltas, and NEVER executes stale commands!
        bool inFlightPromotedSpecRevokeBlocked;
        {
            var desktop = new SteeringTestDesktop { ObserverReady = true };
            var awaitEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var awaitRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var model = new SteeringTestModel((_, _) => Task.FromResult("done\n"))
            {
                EnableSpeculative = true,
                OnAwaitPromoted = async (onDelta, ct) =>
                {
                    awaitEntered.TrySetResult();
                    await awaitRelease.Task.WaitAsync(ct);
                    onDelta("text LateStaleAfterToggle\ndone\n");
                    return "text LateStaleAfterToggle\ndone\n";
                }
            };
            using var session = CreateSession(model, desktop, captureOnStart: true, enableSpeculative: true);
            session.OnVoiceSessionStarted();
            session.OnVoiceSpeechStarted("uSpecInFlightRevoke");
            session.OnVoicePartialTranscript("打开记事本", "uSpecInFlightRevoke");
            session.OnVoiceSpeechStopped(new SpeechUtteranceMetrics(0.025, 0.015, 350, 18), "uSpecInFlightRevoke", "打开记事本");
            await model.SpeculativeStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
            var turnTask = session.HandleVoiceFinalTranscriptAsync("打开记事本", new SpeechUtteranceMetrics(0.025, 0.015, 350, 18), "uSpecInFlightRevoke");
            await awaitEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));
            session.ScreenAccessEnabled = false;
            session.ScreenAccessEnabled = true;
            awaitRelease.TrySetResult();
            var rep = await turnTask.WaitAsync(TimeSpan.FromSeconds(3));
            inFlightPromotedSpecRevokeBlocked = rep is not null && !rep.Completed &&
                                                rep.StopReason == "capture_permission_revoked" &&
                                                model.CancelledPromotedIds.Count >= 1 &&
                                                desktop.ExecutedTools.Count == 0;
        }
        check(inFlightPromotedSpecRevokeBlocked,
            $"v1.56 R5 P1: revoking ScreenAccessEnabled (even false->true) during AwaitPromotedSpeculativeResponseAsync cancels the promoted stream and blocks late stale commands (ok={inFlightPromotedSpecRevokeBlocked})");

        // 10. Round-6 P1 regressions:
        // (a) Revoking ScreenAccessEnabled right before AwaitPromotedSpeculativeResponseAsync (where Terra removed the ID and throws AssistantException)
        //     terminates cleanly with capture_permission_revoked without tripping outer error handling or extra epoch advances!
        bool preAwaitMissingIdHandledCleanly;
        {
            var desktop = new SteeringTestDesktop { ObserverReady = true };
            var telemetry = new SteeringTestTelemetry();
            AgentSession? sessionRef = null;
            var model = new SteeringTestModel((_, _) => Task.FromResult("done\n"))
            {
                EnableSpeculative = true,
                OnAwaitPromoted = (_, _) => throw new AssistantException("Promoted speculative stream was not found.")
            };
            telemetry.OnEvent = (ev, fields) =>
            {
                if (ev == "protocol.timing" && fields?.GetValueOrDefault("stage") as string == "first_token")
                    sessionRef!.ScreenAccessEnabled = false;
            };
            using var session = CreateSession(model, desktop, captureOnStart: true, telemetry: telemetry, enableSpeculative: true);
            sessionRef = session;
            long epochBefore = session.TurnEpoch;
            session.OnVoiceSessionStarted();
            session.OnVoiceSpeechStarted("uSpecPreAwait");
            session.OnVoicePartialTranscript("打开记事本", "uSpecPreAwait");
            session.OnVoiceSpeechStopped(new SpeechUtteranceMetrics(0.025, 0.015, 350, 18), "uSpecPreAwait", "打开记事本");
            await model.SpeculativeStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
            var rep = await session.HandleVoiceFinalTranscriptAsync("打开记事本", new SpeechUtteranceMetrics(0.025, 0.015, 350, 18), "uSpecPreAwait");
            preAwaitMissingIdHandledCleanly = rep is not null && !rep.Completed &&
                                              rep.StopReason == "capture_permission_revoked" &&
                                              session.TurnEpoch == epochBefore + 1 &&
                                              desktop.ExecutedTools.Count == 0;
        }

        // (b) Toggling ScreenAccessEnabled false->true during `model.turn` telemetry right before command batch execution
        //     still blocks every stale promoted speculative command!
        bool postModelTurnTelemetryRevokeBlocked;
        {
            var desktop = new SteeringTestDesktop { ObserverReady = true };
            var telemetry = new SteeringTestTelemetry();
            AgentSession? sessionRef = null;
            var model = new SteeringTestModel((_, _) => Task.FromResult("done\n"))
            {
                EnableSpeculative = true
            };
            telemetry.OnEvent = (ev, _) =>
            {
                if (ev == "model.turn")
                {
                    sessionRef!.ScreenAccessEnabled = false;
                    sessionRef!.ScreenAccessEnabled = true;
                }
            };
            using var session = CreateSession(model, desktop, captureOnStart: true, telemetry: telemetry, enableSpeculative: true);
            sessionRef = session;
            session.OnVoiceSessionStarted();
            session.OnVoiceSpeechStarted("uSpecModelTurnRevoke");
            session.OnVoicePartialTranscript("打开记事本", "uSpecModelTurnRevoke");
            session.OnVoiceSpeechStopped(new SpeechUtteranceMetrics(0.025, 0.015, 350, 18), "uSpecModelTurnRevoke", "打开记事本");
            await model.SpeculativeStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
            var rep = await session.HandleVoiceFinalTranscriptAsync("打开记事本", new SpeechUtteranceMetrics(0.025, 0.015, 350, 18), "uSpecModelTurnRevoke");
            postModelTurnTelemetryRevokeBlocked = rep is not null && !rep.Completed &&
                                                  rep.StopReason == "capture_permission_revoked" &&
                                                  desktop.ExecutedTools.Count == 0;
        }

        check(preAwaitMissingIdHandledCleanly && postModelTurnTelemetryRevokeBlocked,
            $"v1.56 R6 P1s: pre-await promoted revoke missing-ID handled cleanly without extra epoch advance, and model.turn-telemetry toggle blocks stale promoted batch (preAwait={preAwaitMissingIdHandledCleanly}, postTel={postModelTurnTelemetryRevokeBlocked})");

        // 11. Round-7 P1 regressions:
        // (a) Streamed overlay cancelled by promoted screen-access revoke returns capture_permission_revoked without advancing extra epoch!
        bool streamedOverlayRevokeClean;
        {
            var desktop = new SteeringTestDesktop { ObserverReady = true };
            var overlayGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var overlayStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var overlay = new SteeringTestOverlay
            {
                OnApplyOverlay = async (cmd, ct) =>
                {
                    overlayStarted.TrySetResult();
                    await overlayGate.Task.WaitAsync(ct);
                }
            };
            var model = new SteeringTestModel((_, _) => Task.FromResult("done\n"))
            {
                EnableSpeculative = true,
                PromotedBufferedDeltas = ["pen 100,100 200,200\npen 300,300 400,400\ndone\n"],
                PromotedIsCompleted = true
            };
            using var session = CreateSession(model, desktop, captureOnStart: true, overlay: overlay, enableSpeculative: true);
            long epochBefore = session.TurnEpoch;
            session.OnVoiceSessionStarted();
            session.OnVoiceSpeechStarted("uOverlayRevoke");
            session.OnVoicePartialTranscript("画一条线", "uOverlayRevoke");
            session.OnVoiceSpeechStopped(new SpeechUtteranceMetrics(0.025, 0.015, 350, 18), "uOverlayRevoke", "画一条线");
            await model.SpeculativeStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
            var turnTask = session.HandleVoiceFinalTranscriptAsync("画一条线", new SpeechUtteranceMetrics(0.025, 0.015, 350, 18), "uOverlayRevoke");
            await overlayStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
            // Revoke & re-enable while overlay #1 is running so queued overlay #2 cancels via !IsPromotedStepScreenAccessValid()!
            session.ScreenAccessEnabled = false;
            session.ScreenAccessEnabled = true;
            overlayGate.TrySetResult();
            var rep = await turnTask.WaitAsync(TimeSpan.FromSeconds(3));
            streamedOverlayRevokeClean = rep is not null && !rep.Completed &&
                                         rep.StopReason == "capture_permission_revoked" &&
                                         session.TurnEpoch == epochBefore + 1;
        }
        check(streamedOverlayRevokeClean,
            $"v1.56 R7 P1: streamed overlay cancelled by promoted screen-access revoke exits cleanly without extra epoch advance (ok={streamedOverlayRevokeClean})");
    }

    private static async Task TestV158AdaptiveSleepAndContinuationSpeechHoldAsync(Action<bool, string> check)
    {
        // 1. EnvConfig SKYDIVE_CONTINUATION_SPEECH_HOLD_MS (#170 + #173 net default 2800ms, clamp [0, 5000], 0 disables)
        bool envOk =
            Math.Abs(SkydiveEnvConfig.ParseContinuationSpeechHoldMs(null) - 2800.0) < 1e-6 &&
            Math.Abs(SkydiveEnvConfig.ParseContinuationSpeechHoldMs("") - 2800.0) < 1e-6 &&
            Math.Abs(SkydiveEnvConfig.ParseContinuationSpeechHoldMs("not-a-number") - 2800.0) < 1e-6 &&
            Math.Abs(SkydiveEnvConfig.ParseContinuationSpeechHoldMs("NaN") - 2800.0) < 1e-6 &&
            Math.Abs(SkydiveEnvConfig.ParseContinuationSpeechHoldMs("0") - 0.0) < 1e-6 &&
            Math.Abs(SkydiveEnvConfig.ParseContinuationSpeechHoldMs("-10") - 0.0) < 1e-6 &&
            Math.Abs(SkydiveEnvConfig.ParseContinuationSpeechHoldMs("1800") - 1800.0) < 1e-6 &&
            Math.Abs(SkydiveEnvConfig.ParseContinuationSpeechHoldMs("9999") - 5000.0) < 1e-6;
        check(envOk,
            "v1.58 #170+#173: SKYDIVE_CONTINUATION_SPEECH_HOLD_MS defaults to 2800ms, clamps to [0, 5000], supports 0 disable");

        // Helper: 32x20 luma thumbnail with optional single 4x4 tile delta at top-left block (rows 0..3, cols 0..3).
        static byte[] MakeThumb(byte baseVal, byte tile00Val)
        {
            var buf = new byte[32 * 20];
            Array.Fill(buf, baseVal);
            for (int r = 0; r < 4; r++)
                for (int c = 0; c < 4; c++)
                    buf[r * 32 + c] = tile00Val;
            return buf;
        }

        // 2. EarlyExitWaitDetector: localized 4x4 block max-MAD jump + pre-latch fade-in guard + spinner/zero-change rejection + sequence duplicate protection + SeedStartState
        {
            byte[] baseThumb = MakeThumb(100, 100);
            byte[] jumpedThumb = MakeThumb(100, 120); // Global MAD = (16*20)/640 = 0.5 (<8.0), tile max-MAD = 20.0 (>=6.0)
            var dLocal = new EarlyExitWaitDetector(baselinePid: 100, baselineThumb: baseThumb, initialSequence: 1, initialDisplayHandle: 1);
            bool p1 = dLocal.Observe(88, 100, jumpedThumb, sequence: 2, displayHandle: 1);   // latches local jump; quiet=0
            bool p2 = dLocal.Observe(176, 100, jumpedThumb, sequence: 3, displayHandle: 1);  // quiet=1 (<240ms)
            bool p3 = dLocal.Observe(264, 100, jumpedThumb, sequence: 4, displayHandle: 1);  // quiet=2 (>=240ms) -> EXIT!
            bool localJumpOk = !p1 && !p2 && p3 && dLocal.LastExitTrigger == "local_jump";

            // Pre-latch slow fade-in (+2/frame): latches at 264ms (+6), MUST NOT exit at 264ms or 352ms, exits only at 440ms after 2 quiet frames!
            var dFade = new EarlyExitWaitDetector(100, baseThumb, initialSequence: 1, initialDisplayHandle: 1);
            bool f1 = dFade.Observe(88, 100, MakeThumb(100, 102), sequence: 2, displayHandle: 1);
            bool f2 = dFade.Observe(176, 100, MakeThumb(100, 104), sequence: 3, displayHandle: 1);
            bool f3 = dFade.Observe(264, 100, MakeThumb(100, 106), sequence: 4, displayHandle: 1); // latches -> quiet reset to 0!
            bool f4 = dFade.Observe(352, 100, MakeThumb(100, 106), sequence: 5, displayHandle: 1); // quiet=1
            bool f5 = dFade.Observe(440, 100, MakeThumb(100, 106), sequence: 6, displayHandle: 1); // quiet=2 -> EXIT!
            bool preLatchGuardOk = !f1 && !f2 && !f3 && !f4 && f5 && dFade.LastExitTrigger == "local_jump";

            // Ongoing local spinner (tile alternates 110 / 122) MUST NEVER exit early!
            var dSpin = new EarlyExitWaitDetector(100, baseThumb, initialSequence: 1, initialDisplayHandle: 1);
            bool spinExited = false;
            for (int k = 1; k <= 10; k++)
                spinExited |= dSpin.Observe(k * 88.0, 100, MakeThumb(100, k % 2 == 0 ? (byte)110 : (byte)122), sequence: k + 1, displayHandle: 1);

            // Zero change MUST NEVER exit early!
            var dZero = new EarlyExitWaitDetector(100, baseThumb, initialSequence: 1, initialDisplayHandle: 1);
            bool zeroExited = false;
            for (int k = 1; k <= 10; k++)
                zeroExited |= dZero.Observe(k * 88.0, 100, baseThumb, sequence: k + 1, displayHandle: 1);

            // Duplicate sequence within < 84ms does NOT advance quiet count, while >= 84ms idle heartbeat DOES!
            var dSeq = new EarlyExitWaitDetector(100, baseThumb, initialSequence: 1, initialDisplayHandle: 1);
            dSeq.SeedStartState(100, jumpedThumb, sequence: 2, displayHandle: 1); // seeded at t=0, quiet=0
            bool sFast1 = dSeq.Observe(40, 100, jumpedThumb, sequence: 2, displayHandle: 1);   // <84ms dup -> ignored
            bool sFast2 = dSeq.Observe(70, 100, jumpedThumb, sequence: 2, displayHandle: 1);   // <84ms dup -> ignored
            bool sIdle1 = dSeq.Observe(160, 100, jumpedThumb, sequence: 2, displayHandle: 1);  // >=84ms -> quiet=1 (<240ms)
            bool sIdle2 = dSeq.Observe(250, 100, jumpedThumb, sequence: 2, displayHandle: 1);  // >=84ms -> quiet=2 (>=240ms) -> EXIT!
            bool seqSeedOk = !sFast1 && !sFast2 && !sIdle1 && sIdle2 && dSeq.LastExitTrigger == "local_jump";

            // Display switch & dimension mismatch MUST rebuild baseline and clear visual latches (NO stale pre-switch exit on later quiet frames!)
            var dDisp = new EarlyExitWaitDetector(100, baseThumb, initialSequence: 1, initialDisplayHandle: 1);
            dDisp.SeedStartState(100, jumpedThumb, sequence: 2, displayHandle: 1);
            _ = dDisp.Observe(100, 100, jumpedThumb, sequence: 3, displayHandle: 1); // quiet=1
            bool dispSw1 = dDisp.Observe(260, 100, jumpedThumb, sequence: 3, displayHandle: 2); // display switched -> re-baseline & clear latches!
            bool dispSw2 = dDisp.Observe(348, 100, jumpedThumb, sequence: 4, displayHandle: 2); // quiet on new display with NO jump on new display
            bool dispSw3 = dDisp.Observe(436, 100, jumpedThumb, sequence: 5, displayHandle: 2); // STILL must NOT early exit!
            bool dispResetNoExit = !dispSw1 && !dispSw2 && !dispSw3;

            var dSize = new EarlyExitWaitDetector(100, baseThumb, initialSequence: 1, initialDisplayHandle: 1);
            dSize.SeedStartState(100, jumpedThumb, sequence: 2, displayHandle: 1);
            byte[] halfThumb = new byte[16 * 10];
            Array.Fill(halfThumb, (byte)140);
            bool sz1 = dSize.Observe(260, 100, halfThumb, sequence: 3, displayHandle: 1);
            bool sz2 = dSize.Observe(348, 100, halfThumb, sequence: 4, displayHandle: 1);
            bool sz3 = dSize.Observe(436, 100, halfThumb, sequence: 5, displayHandle: 1);
            bool sizeResetNoExit = !sz1 && !sz2 && !sz3;

            check(localJumpOk && preLatchGuardOk && !spinExited && !zeroExited && seqSeedOk && dispResetNoExit && sizeResetNoExit,
                $"v1.58 #170: EarlyExitWaitDetector 4x4 local_jump, pre-latch fade-in guard, spinner/zero rejection, 84ms sequence dedup, SeedStartState, and display/size re-baseline (local={localJumpOk}, fade={preLatchGuardOk}, spin={!spinExited}, zero={!zeroExited}, seq={seqSeedOk}, disp={dispResetNoExit}, size={sizeResetNoExit})");
        }

        // 3. Pure eligibility gate IsEligibleForSpeechCoalesceContinuationHold (positive & negative controls)
        {
            var wire = SkydiveWireProtocol.Default;
            var clickCmd = new WireCommand(0, "click", "click", new ClickAction("left"));
            var searchCmd = new WireCommand(0, "hotkey search", "hotkey", new HotkeyAction("search"));
            var rapidRight = new WireCommand(0, "press right", "press", new PressKeysAction("right", 1));

            bool eligOk =
                AdaptiveWaitController.IsEligibleForSpeechCoalesceContinuationHold(1, [clickCmd], wire, [], false, false, false) &&
                !AdaptiveWaitController.IsEligibleForSpeechCoalesceContinuationHold(2, [clickCmd], wire, [], false, false, false) &&
                AdaptiveWaitController.IsEligibleForSpeechCoalesceContinuationHold(2, [clickCmd], wire, [], foregroundAppSwitched: true, false, false) &&
                AdaptiveWaitController.IsEligibleForSpeechCoalesceContinuationHold(3, [searchCmd], wire, [], false, false, false) &&
                !AdaptiveWaitController.IsEligibleForSpeechCoalesceContinuationHold(1, [clickCmd, clickCmd, clickCmd, clickCmd, clickCmd], wire, [], false, false, false) &&
                !AdaptiveWaitController.IsEligibleForSpeechCoalesceContinuationHold(1, [clickCmd], wire, heldInputs: ["left"], foregroundAppSwitched: true, false, false) &&
                !AdaptiveWaitController.IsEligibleForSpeechCoalesceContinuationHold(1, [clickCmd], wire, [], foregroundAppSwitched: true, abortedBatchOnError: true, false) &&
                !AdaptiveWaitController.IsEligibleForSpeechCoalesceContinuationHold(1, [clickCmd], wire, [], foregroundAppSwitched: true, false, hasErrorDiagnostics: true) &&
                !AdaptiveWaitController.IsEligibleForSpeechCoalesceContinuationHold(1, [rapidRight, rapidRight], wire, [], foregroundAppSwitched: true, false, false);
            check(eligOk,
                "v1.58 #170: IsEligibleForSpeechCoalesceContinuationHold admits switch/search/short-round-1 and excludes held inputs, errors, >4 actions, and rapid keyboard bursts");
        }

        // 4. End-to-end continuation speech coalescing: follow-up Final coalesces into ONE steering round with ONE fresh screenshot!
        {
            var desktop = new SteeringTestDesktop { ObserverReady = true };
            var telemetry = new SteeringTestTelemetry();
            var holdStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            string? holdEndOutcome = null;
            int modelCalls = 0;
            bool round2SawSteerText = false;
            AgentSession? sessionRef = null;

            telemetry.OnEvent = (ev, fields) =>
            {
                if (ev == "continuation.speech_coalesce_hold_started")
                    holdStarted.TrySetResult();
                else if (ev == "continuation.speech_coalesce_hold_ended")
                    holdEndOutcome = fields?.GetValueOrDefault("outcome") as string;
            };
            desktop.OnExecute = cmd =>
            {
                if (cmd.Action is HotkeyAction)
                    sessionRef!.OnVoiceSpeechStarted("uFollowCoalesce");
            };
            var model = new SteeringTestModel(
                (_, _) => { modelCalls++; return Task.FromResult("hotkey search\n"); },
                (req, _) =>
                {
                    modelCalls++;
                    round2SawSteerText = req.UserText.Contains("open calculator", StringComparison.OrdinalIgnoreCase) && req.Images.Count == 1;
                    return Task.FromResult("done\n");
                });
            using var session = CreateSession(model, desktop, captureOnStart: true, telemetry: telemetry);
            sessionRef = session;
            session.ContinuationSpeechHoldTimeoutMsForTesting = 1500.0;
            session.OnVoiceSessionStarted();

            var turnTask = session.SubmitTurnAsync("Open search", fromVoice: true);
            await holdStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
            await session.HandleVoiceFinalTranscriptAsync("open calculator", new SpeechUtteranceMetrics(0.030, 0.018, 300, 15), "uFollowCoalesce");
            var rep = await turnTask.WaitAsync(TimeSpan.FromSeconds(3));

            // Captures: 1 initial + 1 steering fresh = 2 (NO wasted post-action settle capture before steering!)
            bool coalescedOk = rep.Completed && modelCalls == 2 && round2SawSteerText &&
                               holdEndOutcome == "coalesced_into_steering" && desktop.Captures == 2;
            check(coalescedOk,
                $"v1.58 #170: active follow-up speech holds continuation before settle and coalesces into ONE steering round with ONE fresh screenshot (calls={modelCalls}, caps={desktop.Captures}, outcome={holdEndOutcome}, steer={round2SawSteerText})");
        }

        // 5. Immediate wake on ShortBurst discard, bounded single-shot timeout (no repeat hold for same UID), held-input & unadmitted PTT exclusions
        {
            // (a) ShortBurst discard wakes hold immediately
            var desktopA = new SteeringTestDesktop { ObserverReady = true };
            var telA = new SteeringTestTelemetry();
            var startedA = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            string? outcomeA = null;
            AgentSession? sRefA = null;
            telA.OnEvent = (ev, f) =>
            {
                if (ev == "continuation.speech_coalesce_hold_started") startedA.TrySetResult();
                else if (ev == "continuation.speech_coalesce_hold_ended") outcomeA = f?.GetValueOrDefault("outcome") as string;
            };
            desktopA.OnExecute = cmd => { if (cmd.Action is HotkeyAction) sRefA!.OnVoiceSpeechStarted("uShort"); };
            var modelA = new SteeringTestModel(
                (_, _) => Task.FromResult("hotkey search\n"),
                (_, _) => Task.FromResult("done\n"));
            using var sessionA = CreateSession(modelA, desktopA, captureOnStart: true, telemetry: telA);
            sRefA = sessionA;
            sessionA.ContinuationSpeechHoldTimeoutMsForTesting = 2000.0;
            sessionA.OnVoiceSessionStarted();
            var taskA = sessionA.SubmitTurnAsync("Search", true);
            await startedA.Task.WaitAsync(TimeSpan.FromSeconds(2));
            sessionA.OnVoiceSpeechDiscarded("uShort", SpeechDiscardReason.ShortBurst);
            var repA = await taskA.WaitAsync(TimeSpan.FromSeconds(2));
            bool discardWakeOk = repA.Completed && outcomeA == "resolved_without_steering";

            // (b) Timeout once & never repeat hold on Round 2 for the same timed-out UID
            var desktopB = new SteeringTestDesktop { ObserverReady = true };
            var telB = new SteeringTestTelemetry();
            int holdStartsB = 0;
            string? outcomeB = null;
            AgentSession? sRefB = null;
            telB.OnEvent = (ev, f) =>
            {
                if (ev == "continuation.speech_coalesce_hold_started") holdStartsB++;
                else if (ev == "continuation.speech_coalesce_hold_ended") outcomeB = f?.GetValueOrDefault("outcome") as string;
            };
            desktopB.OnExecute = cmd => { if (cmd.Action is HotkeyAction && holdStartsB == 0) sRefB!.OnVoiceSpeechStarted("uSlow"); };
            var modelB = new SteeringTestModel(
                (_, _) => Task.FromResult("hotkey search\n"),
                (_, _) => Task.FromResult("hotkey search\n"),
                (_, _) => Task.FromResult("done\n"));
            using var sessionB = CreateSession(modelB, desktopB, captureOnStart: true, telemetry: telB);
            sRefB = sessionB;
            sessionB.ContinuationSpeechHoldTimeoutMsForTesting = 60.0;
            sessionB.OnVoiceSessionStarted();
            var repB = await sessionB.SubmitTurnAsync("Timeout once", true).WaitAsync(TimeSpan.FromSeconds(3));
            sessionB.OnVoiceSpeechDiscarded("uSlow", SpeechDiscardReason.ShortBurst);
            bool timeoutOnceOk = repB.Completed && holdStartsB == 1 && outcomeB == "timeout";

            // (c) Held inputs & unadmitted PTT ambient speech NEVER hold continuation
            var desktopC = new SteeringTestDesktop { ObserverReady = true };
            var telC = new SteeringTestTelemetry();
            int holdStartsC = 0;
            AgentSession? sRefC = null;
            telC.OnEvent = (ev, _) => { if (ev == "continuation.speech_coalesce_hold_started") holdStartsC++; };
            desktopC.OnExecute = cmd =>
            {
                if (cmd.Action is HoldAction h)
                {
                    desktopC.Held = [h.Target];
                    sRefC!.OnVoiceSpeechStarted("uDuringDrag");
                }
            };
            var modelC = new SteeringTestModel(
                (_, _) => Task.FromResult("hold left\n"),
                (_, _) => Task.FromResult("release\ndone\n"));
            using var sessionC = CreateSession(modelC, desktopC, captureOnStart: true, telemetry: telC);
            sRefC = sessionC;
            sessionC.ContinuationSpeechHoldTimeoutMsForTesting = 1500.0;
            sessionC.OnVoiceSessionStarted();
            var repC = await sessionC.SubmitTurnAsync("Drag item", true).WaitAsync(TimeSpan.FromSeconds(2));
            sessionC.OnVoiceSpeechDiscarded("uDuringDrag", SpeechDiscardReason.ShortBurst);

            var desktopPtt = new SteeringTestDesktop { ObserverReady = true };
            var telPtt = new SteeringTestTelemetry();
            int holdStartsPtt = 0;
            AgentSession? sRefPtt = null;
            telPtt.OnEvent = (ev, _) => { if (ev == "continuation.speech_coalesce_hold_started") holdStartsPtt++; };
            desktopPtt.OnExecute = cmd => { if (cmd.Action is HotkeyAction) sRefPtt!.OnVoiceSpeechStarted("uAmbientPtt", pushToTalkHeld: false); };
            var modelPtt = new SteeringTestModel(
                (_, _) => Task.FromResult("hotkey search\n"),
                (_, _) => Task.FromResult("done\n"));
            using var sessionPtt = CreateSession(modelPtt, desktopPtt, captureOnStart: true, telemetry: telPtt, ptt: true);
            sRefPtt = sessionPtt;
            sessionPtt.ContinuationSpeechHoldTimeoutMsForTesting = 1500.0;
            sessionPtt.OnVoiceSessionStarted();
            var repPtt = await sessionPtt.SubmitTurnAsync("PTT search", true).WaitAsync(TimeSpan.FromSeconds(2));
            bool exclusionsOk = repC.Completed && holdStartsC == 0 && repPtt.Completed && holdStartsPtt == 0;

            check(discardWakeOk && timeoutOnceOk && exclusionsOk,
                $"v1.58 #170: ShortBurst wakes immediately, timeout occurs once per UID, and held-input/unadmitted-PTT skip hold (discard={discardWakeOk}, timeoutOnce={timeoutOnceOk}, excl={exclusionsOk})");
        }

        // 6. One-shot PreActionSleepBaseline + local_jump early exit in PerformAdaptiveSleepAsync vs hard sleep literal wait
        {
            var desktop = new SteeringTestDesktop { ObserverReady = true };
            byte[] t0 = MakeThumb(100, 100);
            byte[] t1 = MakeThumb(100, 125); // local jump happened DURING click before sleep!
            long seq = 1;
            desktop.StreamThumbSample = new StreamThumbnailSample(seq, 1, 0.0, t0);
            desktop.OnExecute = cmd =>
            {
                if (cmd.Action is ClickAction)
                    desktop.StreamThumbSample = new StreamThumbnailSample(++seq, 1, 0.1, t1);
            };
            var tel = new SteeringTestTelemetry();
            var sleepEvents = new List<IReadOnlyDictionary<string, object?>>();
            tel.OnEvent = (ev, f) => { if (ev == "sleep.executed" && f is not null) sleepEvents.Add(f); };
            var model = new SteeringTestModel(
                (_, _) => Task.FromResult("click\nsleep 1200\nsleep 1000\n"),
                (_, _) => Task.FromResult("done\n"));
            using var session = CreateSession(model, desktop, captureOnStart: true, telemetry: tel);
            var rep = await session.SubmitTurnAsync("Click then two sleeps", false).WaitAsync(TimeSpan.FromSeconds(5));
            bool firstEarlyLocal = sleepEvents.Count == 2 &&
                                   sleepEvents[0].GetValueOrDefault("early_exited") is true &&
                                   sleepEvents[0].GetValueOrDefault("exit_trigger") as string == "local_jump";
            bool secondNotSeeded = sleepEvents.Count == 2 &&
                                   sleepEvents[1].GetValueOrDefault("early_exited") is false &&
                                   !sleepEvents[1].ContainsKey("exit_trigger");
            check(rep.Completed && firstEarlyLocal && secondNotSeeded,
                $"v1.58 #170: one-shot PreActionSleepBaseline triggers local_jump early exit on first sleep and is consumed before second standalone sleep (count={sleepEvents.Count}, first={firstEarlyLocal}, second={secondNotSeeded})");
        }

        // 7. Round-1 P1/P2 Hardening:
        //    (a) Screen-access revoke mid-sleep stops SampleMotionThumbnailAsync immediately & toggle OFF->ON discards stale baseline
        //    (b) Double-callback discard + anonymous OnVoiceUtteranceRejected for utterance B never clears utterance A's active continuation hold
        //    (c) Physical click during passive continuation hold wakes hold immediately (outcome="physical_input")
        //    (d) Three virtual move+click pairs (6 commands, 3 external OS actions) remain eligible for round-1 continuation hold
        {
            // (a) Revoke mid-sleep + OFF->ON revision mismatch
            var desktopRev = new SteeringTestDesktop { ObserverReady = true };
            byte[] t0 = MakeThumb(100, 100);
            byte[] t1 = MakeThumb(100, 130);
            desktopRev.StreamThumbSample = new StreamThumbnailSample(1, 1, 0.0, t0);
            AgentSession? sRevRef = null;
            int samplesAtRevoke = -1;
            var sleepEventsRev = new List<IReadOnlyDictionary<string, object?>>();
            var telRev = new SteeringTestTelemetry
            {
                OnEvent = (ev, f) => { if (ev == "sleep.executed" && f is not null) sleepEventsRev.Add(f); }
            };
            desktopRev.OnExecute = cmd =>
            {
                if (cmd.Action is ClickAction)
                    desktopRev.StreamThumbSample = new StreamThumbnailSample(2, 1, 0.1, t1);
            };
            desktopRev.OnSampleMotionThumbnail = n =>
            {
                // Sample #1 is pre-action baseline; sample #2 is start of sleep -> revoke right on sample #2!
                if (n == 2)
                {
                    sRevRef!.ScreenAccessEnabled = false;
                    samplesAtRevoke = Volatile.Read(ref desktopRev.MotionSamples);
                }
            };
            var modelRev = new SteeringTestModel(
                (_, _) => Task.FromResult("click\nsleep 550\n"),
                (_, _) => Task.FromResult("done\n"));
            using var sessionRev = CreateSession(modelRev, desktopRev, captureOnStart: true, telemetry: telRev);
            sRevRef = sessionRev;
            _ = await sessionRev.SubmitTurnAsync("Revoke during sleep", false).WaitAsync(TimeSpan.FromSeconds(4));
            bool stoppedSamplingAfterRevoke = samplesAtRevoke == 2 &&
                                              Volatile.Read(ref desktopRev.MotionSamples) == 2 &&
                                              sleepEventsRev.Count == 1 &&
                                              sleepEventsRev[0].GetValueOrDefault("early_exited") is false;

            // Toggle OFF -> ON between action and sleep MUST discard pre-revocation PreActionSleepBaseline
            var desktopToggle = new SteeringTestDesktop { ObserverReady = true };
            desktopToggle.StreamThumbSample = new StreamThumbnailSample(1, 1, 0.0, t0);
            AgentSession? sTogRef = null;
            var sleepEventsTog = new List<IReadOnlyDictionary<string, object?>>();
            var telTog = new SteeringTestTelemetry
            {
                OnEvent = (ev, f) => { if (ev == "sleep.executed" && f is not null) sleepEventsTog.Add(f); }
            };
            desktopToggle.OnExecute = cmd =>
            {
                if (cmd.Action is ClickAction)
                {
                    desktopToggle.StreamThumbSample = new StreamThumbnailSample(2, 1, 0.1, t1);
                    sTogRef!.ScreenAccessEnabled = false;
                    sTogRef!.ScreenAccessEnabled = true;
                }
            };
            var modelTog = new SteeringTestModel(
                (_, _) => Task.FromResult("click\nsleep 550\n"),
                (_, _) => Task.FromResult("done\n"));
            using var sessionTog = CreateSession(modelTog, desktopToggle, captureOnStart: true, telemetry: telTog);
            sTogRef = sessionTog;
            _ = await sessionTog.SubmitTurnAsync("Toggle screen access", false).WaitAsync(TimeSpan.FromSeconds(4));
            bool staleBaselineDiscarded = sleepEventsTog.Count == 1 && sleepEventsTog[0].GetValueOrDefault("early_exited") is false;

            // (b) Double-callback discard(B) + anonymous OnVoiceUtteranceRejected() must NOT wake/clear utterance A!
            var desktopDbl = new SteeringTestDesktop { ObserverReady = true };
            var telDbl = new SteeringTestTelemetry();
            var startedDbl = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            string? outcomeDbl = null;
            AgentSession? sDblRef = null;
            telDbl.OnEvent = (ev, f) =>
            {
                if (ev == "continuation.speech_coalesce_hold_started") startedDbl.TrySetResult();
                else if (ev == "continuation.speech_coalesce_hold_ended") outcomeDbl = f?.GetValueOrDefault("outcome") as string;
            };
            desktopDbl.OnExecute = cmd =>
            {
                if (cmd.Action is HotkeyAction)
                {
                    sDblRef!.OnVoiceSpeechStarted("uRealA");
                    sDblRef!.OnVoiceSpeechStarted("uNoiseB");
                }
            };
            var modelDbl = new SteeringTestModel(
                (_, _) => Task.FromResult("hotkey search\n"),
                (_, _) => Task.FromResult("done\n"));
            using var sessionDbl = CreateSession(modelDbl, desktopDbl, captureOnStart: true, telemetry: telDbl);
            sDblRef = sessionDbl;
            sessionDbl.ContinuationSpeechHoldTimeoutMsForTesting = 1500.0;
            sessionDbl.OnVoiceSessionStarted();
            var taskDbl = sessionDbl.SubmitTurnAsync("Search with noise B", true);
            await startedDbl.Task.WaitAsync(TimeSpan.FromSeconds(2));
            // Simulate PersistentVoiceClient double-fire for noise B:
            sessionDbl.OnVoiceSpeechDiscarded("uNoiseB", SpeechDiscardReason.ShortBurst);
            sessionDbl.OnVoiceUtteranceRejected("short_burst");
            await Task.Delay(50);
            bool stillHoldingForA = sessionDbl.IsHoldingContinuationForActiveSpeechForTesting;
            await sessionDbl.HandleVoiceFinalTranscriptAsync("open notepad", new SpeechUtteranceMetrics(0.030, 0.018, 300, 15), "uRealA");
            var repDbl = await taskDbl.WaitAsync(TimeSpan.FromSeconds(2));
            bool doubleRejectSafe = repDbl.Completed && stillHoldingForA && outcomeDbl == "coalesced_into_steering";

            // (c) Physical click during continuation hold wakes hold immediately (outcome="physical_input")
            var gatePhys = new PhysicalInputGate(null, () => 1.0);
            var desktopPhys = new SteeringTestDesktop { ObserverReady = true, PhysicalInput = gatePhys };
            var telPhys = new SteeringTestTelemetry();
            var startedPhys = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            string? outcomePhys = null;
            AgentSession? sPhysRef = null;
            telPhys.OnEvent = (ev, f) =>
            {
                if (ev == "continuation.speech_coalesce_hold_started") startedPhys.TrySetResult();
                else if (ev == "continuation.speech_coalesce_hold_ended") outcomePhys = f?.GetValueOrDefault("outcome") as string;
            };
            desktopPhys.OnExecute = cmd => { if (cmd.Action is HotkeyAction) sPhysRef!.OnVoiceSpeechStarted("uHoldPhys"); };
            var modelPhys = new SteeringTestModel(
                (_, _) => Task.FromResult("hotkey search\n"),
                (_, _) => Task.FromResult("done\n"));
            using var sessionPhys = CreateSession(modelPhys, desktopPhys, captureOnStart: true, telemetry: telPhys);
            sPhysRef = sessionPhys;
            sessionPhys.ContinuationSpeechHoldTimeoutMsForTesting = 2500.0;
            sessionPhys.OnVoiceSessionStarted();
            var taskPhys = sessionPhys.SubmitTurnAsync("Search then click", true);
            await startedPhys.Task.WaitAsync(TimeSpan.FromSeconds(2));
            gatePhys.ObserveButton(1, down: true);
            gatePhys.ObserveButton(1, down: false);
            var repPhys = await taskPhys.WaitAsync(TimeSpan.FromSeconds(2));
            sessionPhys.OnVoiceSpeechDiscarded("uHoldPhys", SpeechDiscardReason.ShortBurst);
            bool physWakeOk = repPhys.Completed && outcomePhys == "physical_input";

            // (d) 3 pairs of virtual move + click (6 commands, 3 external OS actions) remain eligible for round-1 hold
            var moveCmd = new WireCommand(0, "move 100 100", "move", new MoveAction(100, 100, false, false, false, null));
            var clkCmd = new WireCommand(0, "click", "click", new ClickAction("left"));
            bool virtualMoveCountOk = AdaptiveWaitController.IsEligibleForSpeechCoalesceContinuationHold(
                completedModelTurns: 1,
                executedCommands: [moveCmd, clkCmd, moveCmd, clkCmd, moveCmd, clkCmd],
                wire: SkydiveWireProtocol.Default,
                heldInputs: [],
                foregroundAppSwitched: false,
                abortedBatchOnError: false,
                hasErrorDiagnostics: false,
                executedExternalOsActionCount: 3);

            // (e) PTT unheld onset during an active turn keeps safety commit hold without triggering continuation speech hold
            var desktopPttHold = new SteeringTestDesktop { ObserverReady = true };
            var telPttHold = new SteeringTestTelemetry();
            int holdStartsPttHold = 0;
            AgentSession? sPttHoldRef = null;
            telPttHold.OnEvent = (ev, _) => { if (ev == "continuation.speech_coalesce_hold_started") holdStartsPttHold++; };
            desktopPttHold.OnExecute = cmd =>
            {
                if (cmd.Action is HotkeyAction)
                {
                    sPttHoldRef!.OnVoiceSpeechStarted("uUnheldPtt", pushToTalkHeld: false);
                    sPttHoldRef!.OnVoiceSpeechStopped(itemId: "uUnheldPtt");
                }
            };
            var modelPttHold = new SteeringTestModel(
                (_, _) => Task.FromResult("hotkey search\n"),
                (_, _) => Task.FromResult("done\n"));
            using var sessionPttHold = CreateSession(modelPttHold, desktopPttHold, captureOnStart: true, telemetry: telPttHold, ptt: true);
            sPttHoldRef = sessionPttHold;
            sessionPttHold.ContinuationSpeechHoldTimeoutMsForTesting = 1500.0;
            sessionPttHold.OnVoiceSessionStarted();
            var repPttHold = await sessionPttHold.SubmitTurnAsync("PTT unheld stop", true).WaitAsync(TimeSpan.FromSeconds(2));
            sessionPttHold.OnVoiceSpeechDiscarded("uUnheldPtt", SpeechDiscardReason.ShortBurst);
            bool pttUnheldStopSafe = repPttHold.Completed && holdStartsPttHold == 0;

            check(stoppedSamplingAfterRevoke && staleBaselineDiscarded && doubleRejectSafe && physWakeOk && virtualMoveCountOk && pttUnheldStopSafe,
                $"v1.58 R1 P1/P2 hardening: revoke stops sampling, OFF->ON discards baseline, anonymous reject preserves A, physical click wakes hold, virtual moves don't inflate count, and PTT unheld stop never holds continuation (rev={stoppedSamplingAfterRevoke}, tog={staleBaselineDiscarded}, dbl={doubleRejectSafe}, phys={physWakeOk}, virt={virtualMoveCountOk}, pttUnheld={pttUnheldStopSafe})");
        }

        // 8. Round-2 P1/P2 Hardening:
        //    (a) Desktop control revoked during async pre-action SampleMotionThumbnailAsync blocks OS dispatch!
        //    (b) Steering arriving during async pre-action SampleMotionThumbnailAsync yields cleanly (zero turn.error)!
        //    (c) Fallback WaitForEarlyExitAsync (no stream thumbnail) is cancelled immediately on ScreenAccessEnabled = false and waits literally!
        //    (d) Stale HoldVoiceCommit with mismatched expectedTurnEpoch or expectedVoiceGeneration never pollutes newer turn!
        //    (e) OFF->ON screen-access toggle between action and sleep drops preActionBaselinePid too (no stale pid_switch early exit)!
        {
            // (a) Revoke DesktopControlEnabled during async pre-action sample -> OS command MUST NOT dispatch!
            var desktopCtl = new SteeringTestDesktop { ObserverReady = true };
            int executedCtl = 0;
            AgentSession? sCtlRef = null;
            desktopCtl.OnExecute = _ => executedCtl++;
            desktopCtl.CustomSampleMotionThumbnail = async ct =>
            {
                await Task.Delay(10, ct);
                sCtlRef!.DesktopControlEnabled = false;
                return new StreamThumbnailSample(1, 1, 0.0, MakeThumb(100, 100));
            };
            var modelCtl = new SteeringTestModel(
                (_, _) => Task.FromResult("press a\n"),
                (_, _) => Task.FromResult("done\n"));
            using var sessionCtl = CreateSession(modelCtl, desktopCtl, captureOnStart: true);
            sCtlRef = sessionCtl;
            _ = await sessionCtl.SubmitTurnAsync("Press a while control revoked", false).WaitAsync(TimeSpan.FromSeconds(3));
            bool blockedAfterPreSampleRevoke = executedCtl == 0;

            // (b) Steering during async pre-action sample yields cleanly without turn.error!
            var desktopSt = new SteeringTestDesktop { ObserverReady = true };
            var sampleEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            int turnErrors = 0;
            bool round2ReceivedSteer = false;
            int executedSt = 0;
            var telSt = new SteeringTestTelemetry
            {
                OnEvent = (ev, _) => { if (ev == "turn.error") turnErrors++; }
            };
            desktopSt.OnExecute = _ => executedSt++;
            desktopSt.CustomSampleMotionThumbnail = async ct =>
            {
                sampleEntered.TrySetResult();
                await Task.Delay(3000, ct);
                return new StreamThumbnailSample(1, 1, 0.0, MakeThumb(100, 100));
            };
            var modelSt = new SteeringTestModel(
                (_, _) => Task.FromResult("click\n"),
                (req, _) =>
                {
                    round2ReceivedSteer = req.UserText.Contains("instead press escape", StringComparison.OrdinalIgnoreCase);
                    return Task.FromResult("done\n");
                });
            using var sessionSt = CreateSession(modelSt, desktopSt, captureOnStart: true, telemetry: telSt);
            sessionSt.OnVoiceSessionStarted();
            var taskSt = sessionSt.SubmitTurnAsync("Click button", true);
            await sampleEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));
            await sessionSt.HandleVoiceFinalTranscriptAsync("instead press escape", new SpeechUtteranceMetrics(0.030, 0.018, 300, 15), "uSteerPreSample");
            var repSt = await taskSt.WaitAsync(TimeSpan.FromSeconds(3));
            bool preSampleSteerClean = repSt.Completed && turnErrors == 0 && executedSt == 0 && round2ReceivedSteer;

            // (c) Fallback WaitForEarlyExitAsync cancelled immediately on ScreenAccessEnabled = false
            var desktopFb = new SteeringTestDesktop { ObserverReady = true, StreamThumbSample = null };
            bool waitTokenCancelled = false;
            var fbEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var sleepEventsFb = new List<IReadOnlyDictionary<string, object?>>();
            var telFb = new SteeringTestTelemetry
            {
                OnEvent = (ev, f) => { if (ev == "sleep.executed" && f is not null) sleepEventsFb.Add(f); }
            };
            desktopFb.CustomWaitForEarlyExit = async (waitMs, ct) =>
            {
                fbEntered.TrySetResult();
                try
                {
                    await Task.Delay(waitMs, ct);
                    return (new CapturedFrame(1, DateTimeOffset.UtcNow, [0xFF, 0xD8, 0xFF, 0xD9], 1000, 500, new PixelRect(0, 0, 1000, 500), 1, 1001, "TestApp", "TestWin"), true, true);
                }
                catch (OperationCanceledException)
                {
                    waitTokenCancelled = true;
                    throw;
                }
            };
            var modelFb = new SteeringTestModel(
                (_, _) => Task.FromResult("sleep 520\n"),
                (_, _) => Task.FromResult("done\n"));
            using var sessionFb = CreateSession(modelFb, desktopFb, captureOnStart: true, telemetry: telFb);
            var taskFb = sessionFb.SubmitTurnAsync("Fallback sleep revoke", false);
            await fbEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));
            sessionFb.ScreenAccessEnabled = false;
            _ = await taskFb.WaitAsync(TimeSpan.FromSeconds(3));
            bool fallbackCancelledOnRevoke = waitTokenCancelled && sleepEventsFb.Count == 1 &&
                                             sleepEventsFb[0].GetValueOrDefault("early_exited") is false;

            // (d) Stale HoldVoiceCommit with mismatched expectedTurnEpoch does NOT pollute active turn
            var desktopEpoch = new SteeringTestDesktop { ObserverReady = true };
            var telEpoch = new SteeringTestTelemetry();
            int holdStartsEpoch = 0;
            AgentSession? sEpochRef = null;
            telEpoch.OnEvent = (ev, _) => { if (ev == "continuation.speech_coalesce_hold_started") holdStartsEpoch++; };
            desktopEpoch.OnExecute = cmd =>
            {
                if (cmd.Action is HotkeyAction)
                    sEpochRef!.HoldVoiceCommit("uStaleEpoch", 90.0, requireVoiceSessionActive: true, expectedTurnEpoch: 99999, recordFollowUpSpeech: true);
            };
            var modelEpoch = new SteeringTestModel(
                (_, _) => Task.FromResult("hotkey search\n"),
                (_, _) => Task.FromResult("done\n"));
            using var sessionEpoch = CreateSession(modelEpoch, desktopEpoch, captureOnStart: true, telemetry: telEpoch);
            sEpochRef = sessionEpoch;
            sessionEpoch.ContinuationSpeechHoldTimeoutMsForTesting = 1500.0;
            sessionEpoch.OnVoiceSessionStarted();
            var repEpoch = await sessionEpoch.SubmitTurnAsync("Stale epoch hold", true).WaitAsync(TimeSpan.FromSeconds(2));
            bool staleEpochRejected = repEpoch.Completed && holdStartsEpoch == 0 && sessionEpoch.ActiveExecutionPermitForTesting is null;

            // (e) OFF->ON screen-access toggle between action and sleep drops preActionBaselinePid too (no stale pid_switch early exit)
            var desktopPidTog = new SteeringTestDesktop { ObserverReady = true };
            desktopPidTog.StreamThumbSample = new StreamThumbnailSample(1, 1, 0.0, MakeThumb(100, 100));
            AgentSession? sPidTogRef = null;
            var sleepEventsPidTog = new List<IReadOnlyDictionary<string, object?>>();
            var telPidTog = new SteeringTestTelemetry
            {
                OnEvent = (ev, f) => { if (ev == "sleep.executed" && f is not null) sleepEventsPidTog.Add(f); }
            };
            desktopPidTog.OnExecute = cmd =>
            {
                if (cmd.Action is ClickAction)
                {
                    sPidTogRef!.ScreenAccessEnabled = false;
                    desktopPidTog.CurrentFocus = desktopPidTog.CurrentFocus with { ProcessId = 4242 };
                    sPidTogRef!.ScreenAccessEnabled = true;
                }
            };
            var modelPidTog = new SteeringTestModel(
                (_, _) => Task.FromResult("click\nsleep 550\n"),
                (_, _) => Task.FromResult("done\n"));
            using var sessionPidTog = CreateSession(modelPidTog, desktopPidTog, captureOnStart: true, telemetry: telPidTog);
            sPidTogRef = sessionPidTog;
            _ = await sessionPidTog.SubmitTurnAsync("PID switch during OFF->ON", false).WaitAsync(TimeSpan.FromSeconds(4));
            bool stalePidDropped = sleepEventsPidTog.Count == 1 && sleepEventsPidTog[0].GetValueOrDefault("early_exited") is false;

            check(blockedAfterPreSampleRevoke && preSampleSteerClean && fallbackCancelledOnRevoke && staleEpochRejected && stalePidDropped,
                $"v1.58 R2 P1/P2 hardening: pre-sample control revoke blocks dispatch, pre-sample steering yields cleanly, fallback WaitForEarlyExit cancels on revoke, stale epoch hold rejected, and OFF->ON drops stale PID baseline (ctl={blockedAfterPreSampleRevoke}, steer={preSampleSteerClean}, fb={fallbackCancelledOnRevoke}, epoch={staleEpochRejected}, pid={stalePidDropped})");

            // 9. Round-3 P1/P2 Hardening:
            //    (a) Fallback WaitForEarlyExitAsync returning normally AFTER ScreenAccessEnabled=false STILL waits remaining duration literally!
            //    (b) ScreenAccessEnabled=false inside sleep.executed telemetry callback prevents archiving/saving settledFrame!
            var desktopFbNorm = new SteeringTestDesktop { ObserverReady = true, StreamThumbSample = null };
            AgentSession? sFbNormRef = null;
            var sleepEventsFbNorm = new List<IReadOnlyDictionary<string, object?>>();
            var telFbNorm = new SteeringTestTelemetry
            {
                OnEvent = (ev, f) => { if (ev == "sleep.executed" && f is not null) sleepEventsFbNorm.Add(f); }
            };
            desktopFbNorm.CustomWaitForEarlyExit = (_, _) =>
            {
                // Revoke screen access and return early WITHOUT throwing OCE!
                sFbNormRef!.ScreenAccessEnabled = false;
                return Task.FromResult((new CapturedFrame(1, DateTimeOffset.UtcNow, [0xFF, 0xD8, 0xFF, 0xD9], 1000, 500, new PixelRect(0, 0, 1000, 500), 1, 1001, "TestApp", "TestWin"), true, true));
            };
            var modelFbNorm = new SteeringTestModel(
                (_, _) => Task.FromResult("sleep 520\n"),
                (_, _) => Task.FromResult("done\n"));
            using var sessionFbNorm = CreateSession(modelFbNorm, desktopFbNorm, captureOnStart: true, telemetry: telFbNorm);
            sFbNormRef = sessionFbNorm;
            var swFbNorm = System.Diagnostics.Stopwatch.StartNew();
            _ = await sessionFbNorm.SubmitTurnAsync("Fallback normal return after revoke", false).WaitAsync(TimeSpan.FromSeconds(3));
            swFbNorm.Stop();
            bool normalRevokeWaitedFull = swFbNorm.ElapsedMilliseconds >= 450 &&
                                          sleepEventsFbNorm.Count == 1 &&
                                          sleepEventsFbNorm[0].GetValueOrDefault("early_exited") is false;

            var desktopCbRev = new SteeringTestDesktop { ObserverReady = true, StreamThumbSample = null };
            AgentSession? sCbRevRef = null;
            int savedSleepFrames = 0;
            var telCbRev = new SteeringTestTelemetry();
            telCbRev.OnEvent = (ev, _) =>
            {
                if (ev == "sleep.executed")
                    sCbRevRef!.ScreenAccessEnabled = false;
            };
            telCbRev.OnSaveFrame = (_, label) => { if (label == "sleep") savedSleepFrames++; };
            desktopCbRev.CustomWaitForEarlyExit = (_, _) => Task.FromResult((
                new CapturedFrame(1, DateTimeOffset.UtcNow, [0xFF, 0xD8, 0xFF, 0xD9], 1000, 500, new PixelRect(0, 0, 1000, 500), 1, 1001, "TestApp", "TestWin"), true, true));
            var modelCbRev = new SteeringTestModel(
                (_, _) => Task.FromResult("sleep 520\n"),
                (_, _) => Task.FromResult("done\n"));
            using var sessionCbRev = CreateSession(modelCbRev, desktopCbRev, captureOnStart: true, telemetry: telCbRev);
            sCbRevRef = sessionCbRev;
            _ = await sessionCbRev.SubmitTurnAsync("Revoke during sleep.executed telemetry", false).WaitAsync(TimeSpan.FromSeconds(3));
            bool noArchiveAfterCallbackRevoke = savedSleepFrames == 0;

            check(normalRevokeWaitedFull && noArchiveAfterCallbackRevoke,
                $"v1.58 R3 P1/P2 hardening: fallback normal return after revoke waits remaining sleep literally ({swFbNorm.ElapsedMilliseconds}ms) and revoke during sleep.executed skips frame archive (waited={normalRevokeWaitedFull}, noArchive={noArchiveAfterCallbackRevoke})");
        }
    }

    private static async Task TestV159VisualKvWarmupAndStaticScreenshotReuseAsync(Action<bool, string> check)
    {
        static byte[] MakeThumb(byte baseVal, byte deltaTileVal)
        {
            var buf = new byte[32 * 20];
            Array.Fill(buf, baseVal);
            for (int r = 0; r < 4; r++)
                for (int c = 0; c < 4; c++)
                    buf[r * 32 + c] = deltaTileVal;
            return buf;
        }

        static CapturedFrame MakeCustomFrame(byte[] jpeg, string? pixelHash, long id = 1, nint win = 1001, nint mon = 1) =>
            new(id, DateTimeOffset.UtcNow, jpeg, 1056, 660, new PixelRect(0, 0, 1920, 1080), mon, win, "TestApp", "TestWin", PixelHash: pixelHash);

        // 1. Exact zero-damage direct reuse + breath pause / ShortBurst preservation + byte-identical instructions & uncaptioned prefix!
        {
            byte[] warmedJpeg = [0xFF, 0xD8, 0xAA, 0xBB, 0xCC, 0xFF, 0xD9];
            var desktop = new SteeringTestDesktop
            {
                ObserverReady = true,
                StreamThumbSample = new StreamThumbnailSample(42, 1, 1.0, MakeThumb(100, 100)),
                CustomCaptureScreen = _ => Task.FromResult(MakeCustomFrame(warmedJpeg, "px-hash-1"))
            };
            var tel = new SteeringTestTelemetry();
            bool? reusedFlag = null;
            tel.OnEvent = (ev, f) =>
            {
                if (ev == "capture.initial" && f is not null && f.TryGetValue("reused_warmed_screenshot", out var v) && v is bool b)
                    reusedFlag = b;
            };
            var warmupDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            string? warmedInstructions = null;
            string? realTurnInstructions = null;
            byte[]? realTurnJpeg = null;
            string? realTurnCaption = null;
            int visualWarmCalls = 0;

            var model = new SteeringTestModel(
                (req, _) =>
                {
                    realTurnInstructions = req.Instructions;
                    realTurnJpeg = req.Images.Count > 0 ? req.Images[0].Jpeg : null;
                    realTurnCaption = req.Images.Count > 0 ? req.Images[0].Caption : null;
                    return Task.FromResult("done\n");
                })
            {
                OnPrewarmVisualKv = (jpeg, _, inst, _) =>
                {
                    Interlocked.Increment(ref visualWarmCalls);
                    warmedInstructions = inst;
                    warmupDone.TrySetResult();
                    return Task.FromResult(TerraKvWarmupOutcome.Warmed);
                }
            };

            using var session = CreateSession(model, desktop, captureOnStart: true, telemetry: tel);
            session.OnVoiceSessionStarted();
            long? onset1 = session.OnVoiceSpeechStarted("u001");
            await session.PreFetchVoiceFrameAsync(CancellationToken.None, onset1);
            await warmupDone.Task.WaitAsync(TimeSpan.FromSeconds(2));
            await Task.Delay(30); // let TryPromoteInFlightVisualWarmup settle
            bool promoted1 = session.WarmedSpeechStartFrameForTesting is { IsWarmed: true, StreamSequence: 42 };

            // Benign ShortBurst double-fire (SpeechDiscarded + anonymous OnVoiceUtteranceRejected) preserves static warmed visual KV frame!
            session.OnVoiceSpeechDiscarded("u001", SpeechDiscardReason.ShortBurst);
            session.OnVoiceUtteranceRejected("short_burst");
            bool survivedDiscard = session.WarmedSpeechStartFrameForTesting is { IsWarmed: true, StreamSequence: 42 };

            // Second speech_started on identical frame preserves warmed frame without firing a 2nd visual warmup!
            long? onset2 = session.OnVoiceSpeechStarted("u002");
            await session.PreFetchVoiceFrameAsync(CancellationToken.None, onset2);
            bool dedupedOnSecondOnset = Volatile.Read(ref visualWarmCalls) == 1;

            int capturesBeforeTurn = desktop.Captures;
            var rep = await session.SubmitTurnAsync("Open settings", fromVoice: true).WaitAsync(TimeSpan.FromSeconds(2));
            bool directReuseOk = rep.Completed &&
                                 promoted1 &&
                                 survivedDiscard &&
                                 dedupedOnSecondOnset &&
                                 desktop.Captures == capturesBeforeTurn &&
                                 desktop.FreshVerifyCaptures == 0 &&
                                 reusedFlag == true &&
                                 warmedInstructions is not null &&
                                 warmedInstructions == realTurnInstructions &&
                                 realTurnCaption == string.Empty &&
                                 realTurnJpeg is not null &&
                                 realTurnJpeg.SequenceEqual(warmedJpeg);
            check(directReuseOk,
                $"v1.59 #168: direct zero-damage reuse, ShortBurst preservation, VAD dedup, exact instructions match, and uncaptioned prefix (ok={directReuseOk}, caps={desktop.Captures}/{capturesBeforeTurn}, reused={reusedFlag}, warms={visualWarmCalls})");
        }

        // 2. PR #173 1px micro-flicker warms with StreamSequence=null -> verifies via CaptureFreshVerificationFrameAsync + exact PixelHash -> substitutes exact warmed JPEG;
        //    AND small sub-MAD pixel edit (different PixelHash, identical 32x20 thumbnail) REJECTS stale warmed JPEG!
        {
            byte[] warmedJpeg = [0xFF, 0xD8, 0x10, 0x20, 0x30, 0xFF, 0xD9];
            byte[] reencodedSamePixelJpeg = [0xFF, 0xD8, 0x10, 0x20, 0x31, 0xFF, 0xD9]; // different JPEG bytes, SAME PixelHash!
            byte[] editedPixelJpeg = [0xFF, 0xD8, 0x99, 0x88, 0x77, 0xFF, 0xD9];
            int sampleCall = 0;
            var desktop = new SteeringTestDesktop
            {
                ObserverReady = true,
                CustomSampleMotionThumbnail = _ =>
                {
                    int n = Interlocked.Increment(ref sampleCall);
                    // Pre-capture seq=10, post-capture seq=11 with 1px micro-flicker (+2 in one 4x4 tile: globalMAD=0.05<=1.5, blockMAD=2.0<=4.0)
                    return ValueTask.FromResult<StreamThumbnailSample?>(n == 1
                        ? new StreamThumbnailSample(10, 1, 1.0, MakeThumb(100, 100))
                        : new StreamThumbnailSample(11, 1, 1.05, MakeThumb(100, 102)));
                },
                CustomCaptureScreen = _ => Task.FromResult(MakeCustomFrame(warmedJpeg, "exact-bgra-sha256-same")),
                CustomCaptureFreshVerification = _ => Task.FromResult(MakeCustomFrame(reencodedSamePixelJpeg, "exact-bgra-sha256-same", id: 2))
            };
            var tel = new SteeringTestTelemetry();
            bool? reusedFlicker = null;
            tel.OnEvent = (ev, f) =>
            {
                if (ev == "capture.initial" && f is not null && f.TryGetValue("reused_warmed_screenshot", out var v) && v is bool b)
                    reusedFlicker = b;
            };
            var warmDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            byte[]? sentJpeg = null;
            var model = new SteeringTestModel(
                (req, _) => { sentJpeg = req.Images[0].Jpeg; return Task.FromResult("done\n"); })
            {
                OnPrewarmVisualKv = (_, _, _, _) =>
                {
                    warmDone.TrySetResult();
                    return Task.FromResult(TerraKvWarmupOutcome.Warmed);
                }
            };
            using var session = CreateSession(model, desktop, captureOnStart: true, telemetry: tel);
            session.OnVoiceSessionStarted();
            long? onset = session.OnVoiceSpeechStarted("uFlicker");
            await session.PreFetchVoiceFrameAsync(CancellationToken.None, onset);
            await warmDone.Task.WaitAsync(TimeSpan.FromSeconds(2));
            await Task.Delay(30);
            bool microWarmedNilSeq = session.WarmedSpeechStartFrameForTesting is { IsWarmed: true, StreamSequence: null };
            var rep = await session.SubmitTurnAsync("Check micro-flicker", fromVoice: true).WaitAsync(TimeSpan.FromSeconds(2));
            bool microSubstituteOk = rep.Completed && microWarmedNilSeq &&
                                     desktop.FreshVerifyCaptures == 1 &&
                                     reusedFlicker == true &&
                                     sentJpeg is not null && sentJpeg.SequenceEqual(warmedJpeg);

            // Negative control: sub-MAD UI change (different PixelHash, same 32x20 thumbnail) MUST NOT reuse warmed JPEG!
            var desktopEdit = new SteeringTestDesktop
            {
                ObserverReady = true,
                StreamThumbSample = new StreamThumbnailSample(50, 1, 1.0, MakeThumb(100, 100)),
                CustomCaptureScreen = _ => Task.FromResult(MakeCustomFrame(warmedJpeg, "px-before")),
                CustomCaptureFreshVerification = _ => Task.FromResult(MakeCustomFrame(editedPixelJpeg, "px-after-1px-badge", id: 2))
            };
            var telEdit = new SteeringTestTelemetry();
            bool? reusedEdit = null;
            telEdit.OnEvent = (ev, f) =>
            {
                if (ev == "capture.initial" && f is not null && f.TryGetValue("reused_warmed_screenshot", out var v) && v is bool b)
                    reusedEdit = b;
            };
            var warmDoneEdit = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            byte[]? sentJpegEdit = null;
            var modelEdit = new SteeringTestModel(
                (req, _) => { sentJpegEdit = req.Images[0].Jpeg; return Task.FromResult("done\n"); })
            {
                OnPrewarmVisualKv = (_, _, _, _) =>
                {
                    warmDoneEdit.TrySetResult();
                    return Task.FromResult(TerraKvWarmupOutcome.Warmed);
                }
            };
            using var sessionEdit = CreateSession(modelEdit, desktopEdit, captureOnStart: true, telemetry: telEdit);
            sessionEdit.OnVoiceSessionStarted();
            long? onsetEdit = sessionEdit.OnVoiceSpeechStarted("uEdit");
            await sessionEdit.PreFetchVoiceFrameAsync(CancellationToken.None, onsetEdit);
            await warmDoneEdit.Task.WaitAsync(TimeSpan.FromSeconds(2));
            await Task.Delay(30);
            // Advance WGC sequence before turn.start so direct reuse falls back to CaptureFreshVerificationFrameAsync!
            desktopEdit.StreamThumbSample = new StreamThumbnailSample(51, 1, 1.1, MakeThumb(100, 100));
            var repEdit = await sessionEdit.SubmitTurnAsync("Check 1px badge edit", fromVoice: true).WaitAsync(TimeSpan.FromSeconds(2));
            bool subMadRejectedOk = repEdit.Completed &&
                                    desktopEdit.FreshVerifyCaptures == 1 &&
                                    reusedEdit == false &&
                                    sentJpegEdit is not null && sentJpegEdit.SequenceEqual(editedPixelJpeg);

            check(microSubstituteOk && subMadRejectedOk,
                $"v1.59 #168+#173: micro-flicker warms with nil sequence + substitutes exact warmed JPEG on PixelHash match, and 1px PixelHash mismatch rejects stale JPEG (micro={microSubstituteOk}, subMadReject={subMadRejectedOk})");
        }

        // 3. Hard invalidation guards: ScreenAccess OFF->ON, DesktopRevision bump, PendingOverlayPublish, and #173 P1 non-warmed prefetch strict sequence check!
        {
            byte[] warmedJpeg = [0xFF, 0xD8, 0x55, 0x66, 0xFF, 0xD9];
            byte[] freshJpeg = [0xFF, 0xD8, 0x77, 0x88, 0xFF, 0xD9];
            int capIdx = 0;
            var desktop = new SteeringTestDesktop
            {
                ObserverReady = true,
                StreamThumbSample = new StreamThumbnailSample(70, 1, 1.0, MakeThumb(100, 100)),
                CustomCaptureScreen = _ => Task.FromResult(MakeCustomFrame(Interlocked.Increment(ref capIdx) == 1 ? warmedJpeg : freshJpeg, "px-rev"))
            };
            int cancelVisualCalls = 0;
            var warmDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var model = new SteeringTestModel((_, _) => Task.FromResult("done\n"))
            {
                OnPrewarmVisualKv = (_, _, _, _) => { warmDone.TrySetResult(); return Task.FromResult(TerraKvWarmupOutcome.Warmed); },
                OnCancelVisualKv = () => Interlocked.Increment(ref cancelVisualCalls)
            };
            using var session = CreateSession(model, desktop, captureOnStart: true);
            session.OnVoiceSessionStarted();
            long? onset = session.OnVoiceSpeechStarted("uRevoke");
            await session.PreFetchVoiceFrameAsync(CancellationToken.None, onset);
            await warmDone.Task.WaitAsync(TimeSpan.FromSeconds(2));
            await Task.Delay(30);
            bool wasWarmed = session.WarmedSpeechStartFrameForTesting is { IsWarmed: true };
            session.ScreenAccessEnabled = false;
            bool clearedOnRevoke = session.WarmedSpeechStartFrameForTesting is null && Volatile.Read(ref cancelVisualCalls) >= 1;
            session.ScreenAccessEnabled = true;

            // R2 P2 #5: Disconnected discard MUST hard-clear warmed visual KV frame (unlike benign ShortBurst/FarField)!
            var warmDiscDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var desktopDisc = new SteeringTestDesktop
            {
                ObserverReady = true,
                StreamThumbSample = new StreamThumbnailSample(75, 1, 1.0, MakeThumb(100, 100)),
                CustomCaptureScreen = _ => Task.FromResult(MakeCustomFrame(warmedJpeg, "px-disc"))
            };
            var modelDisc = new SteeringTestModel((_, _) => Task.FromResult("done\n"))
            {
                OnPrewarmVisualKv = (_, _, _, _) => { warmDiscDone.TrySetResult(); return Task.FromResult(TerraKvWarmupOutcome.Warmed); }
            };
            using var sessionDisc = CreateSession(modelDisc, desktopDisc, captureOnStart: true);
            sessionDisc.OnVoiceSessionStarted();
            long? onsetDisc = sessionDisc.OnVoiceSpeechStarted("uDisc");
            await sessionDisc.PreFetchVoiceFrameAsync(CancellationToken.None, onsetDisc);
            await warmDiscDone.Task.WaitAsync(TimeSpan.FromSeconds(2));
            await Task.Delay(30);
            bool warmedBeforeDisc = sessionDisc.WarmedSpeechStartFrameForTesting is { IsWarmed: true };
            sessionDisc.OnVoiceSpeechDiscarded("uDisc", SpeechDiscardReason.Disconnected);
            bool clearedOnDisconnectDiscard = warmedBeforeDisc && sessionDisc.WarmedSpeechStartFrameForTesting is null;

            // #173 P1: Non-warmed PrefetchedFrame with live stream sample MUST reject reuse when StreamSequence advanced!
            var desktopPre = new SteeringTestDesktop
            {
                ObserverReady = true,
                StreamThumbSample = new StreamThumbnailSample(90, 1, 1.0, MakeThumb(100, 100)),
                CustomCaptureScreen = _ => Task.FromResult(MakeCustomFrame(warmedJpeg, "px-pre"))
            };
            var modelPre = new SteeringTestModel((_, _) => Task.FromResult("done\n"));
            using var sessionPre = CreateSession(modelPre, desktopPre, captureOnStart: true);
            // PreFetch without visual warmup (voice not started -> prewarmedFrame only, StreamSequence=90)
            await sessionPre.PreFetchVoiceFrameAsync();
            desktopPre.StreamThumbSample = new StreamThumbnailSample(91, 1, 1.1, MakeThumb(100, 100)); // sequence advanced despite identical 32x20 thumb!
            _ = await sessionPre.SubmitTurnAsync("Sequence advanced", fromVoice: true).WaitAsync(TimeSpan.FromSeconds(2));
            bool nonWarmedSeqStrictOk = desktopPre.Captures == 2; // forced fresh capture!

            check(wasWarmed && clearedOnRevoke && clearedOnDisconnectDiscard && nonWarmedSeqStrictOk,
                $"v1.59 #168+#173: ScreenAccess revoke & Disconnected discard clear visual warmup, and non-warmed prefetch enforces strict WGC StreamSequence equality (warmed={wasWarmed}, revClear={clearedOnRevoke}, discClear={clearedOnDisconnectDiscard}, seqStrict={nonWarmedSeqStrictOk})");
        }

        // 4. Round-1 P1/P2 Hardening:
        //    (a) Live-stream environment returning null sample (busy lock/GDI) MUST reject non-warmed PrefetchedFrame and force CaptureFreshVerificationFrameAsync
        //    (b) Foreground HWND drift during async SampleMotionThumbnailAsync probe rejects direct reuse and forces fresh capture
        //    (c) OFF->ON screen-access revocation during async SampleMotionThumbnailAsync probe returns capture_permission_revoked with 0 fresh captures
        {
            byte[] staleJpeg = [0xFF, 0xD8, 0x01, 0x02, 0xFF, 0xD9];
            byte[] freshJpeg = [0xFF, 0xD8, 0x09, 0x0A, 0xFF, 0xD9];

            // (a) SupportsLiveStream=true + null liveSample on turn start -> forced fresh verification capture!
            int nullPhase = 0;
            var desktopBusy = new SteeringTestDesktop
            {
                ObserverReady = true,
                SupportsLiveStream = true,
                CustomSampleMotionThumbnail = _ => ValueTask.FromResult<StreamThumbnailSample?>(
                    Interlocked.Increment(ref nullPhase) <= 2
                        ? new StreamThumbnailSample(12, 1, 1.0, MakeThumb(100, 100))
                        : null),
                CustomCaptureScreen = _ => Task.FromResult(MakeCustomFrame(staleJpeg, "px-old")),
                CustomCaptureFreshVerification = _ => Task.FromResult(MakeCustomFrame(freshJpeg, "px-fresh", id: 2))
            };
            byte[]? busySent = null;
            var modelBusy = new SteeringTestModel((req, _) => { busySent = req.Images[0].Jpeg; return Task.FromResult("done\n"); });
            using var sessionBusy = CreateSession(modelBusy, desktopBusy, captureOnStart: true);
            await sessionBusy.PreFetchVoiceFrameAsync();
            _ = await sessionBusy.SubmitTurnAsync("Lock busy sample", fromVoice: true).WaitAsync(TimeSpan.FromSeconds(2));
            bool busyNullForcesFresh = desktopBusy.FreshVerifyCaptures == 1 && busySent is not null && busySent.SequenceEqual(freshJpeg);

            // (b) Same-display HWND drift during async SampleMotionThumbnailAsync probe rejects direct reuse!
            int driftSampleCall = 0;
            var desktopDrift = new SteeringTestDesktop
            {
                ObserverReady = true,
                SupportsLiveStream = true,
                CustomCaptureScreen = _ => Task.FromResult(MakeCustomFrame(staleJpeg, "px-win1", win: 1001)),
                CustomCaptureFreshVerification = _ => Task.FromResult(MakeCustomFrame(freshJpeg, "px-win2", id: 2, win: 2002))
            };
            desktopDrift.CustomSampleMotionThumbnail = _ =>
            {
                int n = Interlocked.Increment(ref driftSampleCall);
                if (n == 3) // turn.start probe -> window switched mid-probe while sequence stayed 44!
                    desktopDrift.CurrentFocus = desktopDrift.CurrentFocus with { WindowHandle = 2002 };
                return ValueTask.FromResult<StreamThumbnailSample?>(new StreamThumbnailSample(44, 1, 1.0, MakeThumb(100, 100)));
            };
            var warmDriftDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            byte[]? driftSent = null;
            var modelDrift = new SteeringTestModel((req, _) => { driftSent = req.Images[0].Jpeg; return Task.FromResult("done\n"); })
            {
                OnPrewarmVisualKv = (_, _, _, _) => { warmDriftDone.TrySetResult(); return Task.FromResult(TerraKvWarmupOutcome.Warmed); }
            };
            using var sessionDrift = CreateSession(modelDrift, desktopDrift, captureOnStart: true);
            sessionDrift.OnVoiceSessionStarted();
            long? onsetDrift = sessionDrift.OnVoiceSpeechStarted("uDrift");
            await sessionDrift.PreFetchVoiceFrameAsync(CancellationToken.None, onsetDrift);
            await warmDriftDone.Task.WaitAsync(TimeSpan.FromSeconds(2));
            await Task.Delay(30);
            _ = await sessionDrift.SubmitTurnAsync("Window switched mid-probe", fromVoice: true).WaitAsync(TimeSpan.FromSeconds(2));
            bool postProbeDriftBlocked = desktopDrift.FreshVerifyCaptures == 1 && driftSent is not null && driftSent.SequenceEqual(freshJpeg);

            // (c) OFF->ON revoke during async SampleMotionThumbnailAsync probe skips full capture and ends with capture_permission_revoked!
            int revSampleCall = 0;
            AgentSession? sRevProbeRef = null;
            var desktopRevProbe = new SteeringTestDesktop
            {
                ObserverReady = true,
                SupportsLiveStream = true,
                CustomCaptureScreen = _ => Task.FromResult(MakeCustomFrame(staleJpeg, "px-rev-probe"))
            };
            desktopRevProbe.CustomSampleMotionThumbnail = _ =>
            {
                int n = Interlocked.Increment(ref revSampleCall);
                if (n == 3)
                {
                    sRevProbeRef!.ScreenAccessEnabled = false;
                    sRevProbeRef!.ScreenAccessEnabled = true;
                }
                return ValueTask.FromResult<StreamThumbnailSample?>(new StreamThumbnailSample(55, 1, 1.0, MakeThumb(100, 100)));
            };
            var modelRevProbe = new SteeringTestModel((_, _) => Task.FromResult("done\n"));
            using var sessionRevProbe = CreateSession(modelRevProbe, desktopRevProbe, captureOnStart: true);
            sRevProbeRef = sessionRevProbe;
            await sessionRevProbe.PreFetchVoiceFrameAsync();
            int capsBeforeRevProbe = desktopRevProbe.Captures;
            var repRevProbe = await sessionRevProbe.SubmitTurnAsync("Revoke during probe", fromVoice: true).WaitAsync(TimeSpan.FromSeconds(2));
            bool revokeDuringProbeClean = repRevProbe.StopReason == "capture_permission_revoked" &&
                                          desktopRevProbe.Captures == capsBeforeRevProbe &&
                                          desktopRevProbe.FreshVerifyCaptures == 0;

            check(busyNullForcesFresh && postProbeDriftBlocked && revokeDuringProbeClean,
                $"v1.59 R1 P1/P2 hardening: live-stream null sample forces fresh capture, post-probe HWND drift rejects direct reuse, and OFF->ON during probe stops without full capture (busy={busyNullForcesFresh}, drift={postProbeDriftBlocked}, revProbe={revokeDuringProbeClean})");
        }
    }

    private static async Task TestV160SearchFourStateAndPhysicalReasonAsync(Action<bool, string> check)
    {
        // 1. 4-state SearchOverlayState classification & ExternalEditableFocusDetected red line
        {
            var closed = SearchLauncherWindowSnapshot.Empty;
            var actionOnlyBare = new SearchLauncherWindowSnapshot(new HashSet<nint>(), new HashSet<nint>([9001]));
            var queryReady = new SearchLauncherWindowSnapshot(
                new HashSet<nint>(),
                new HashSet<nint>([9001]),
                QueryFocus: new SearchLauncherQueryFocus(9001),
                FullSizeSearchPanelWindowHandles: new HashSet<nint>([9001]));
            var resultReadyFull = new SearchLauncherWindowSnapshot(
                new HashSet<nint>(),
                new HashSet<nint>([9001]),
                QueryFocus: null,
                ResultReadyWindowHandle: 9001,
                FullSizeSearchPanelWindowHandles: new HashSet<nint>([9001]));
            var resultReadyTinyPill = new SearchLauncherWindowSnapshot(
                new HashSet<nint>(),
                new HashSet<nint>([9001]),
                QueryFocus: null,
                ResultReadyWindowHandle: 9001,
                FullSizeSearchPanelWindowHandles: new HashSet<nint>()); // tiny pill NOT in full-size set!
            var externalRedLineOverQuery = queryReady with { ExternalEditableFocusDetected = true };
            var externalRedLineOverResult = resultReadyFull with { ExternalEditableFocusDetected = true };
            var sameTurnFullPanel = new SearchLauncherWindowSnapshot(
                new HashSet<nint>(),
                new HashSet<nint>([9001]),
                QueryFocus: null,
                ResultReadyWindowHandle: null,
                FullSizeSearchPanelWindowHandles: new HashSet<nint>([9001]));

            bool statesOk =
                SessionCaptureCoordinator.ClassifySearchOverlay(null) == SearchOverlayState.Closed &&
                SessionCaptureCoordinator.ClassifySearchOverlay(closed) == SearchOverlayState.Closed &&
                SessionCaptureCoordinator.ClassifySearchOverlay(actionOnlyBare) == SearchOverlayState.ActionOnly &&
                // Bare OverlayWindowHandles without FullSizeSearchPanelWindowHandles MUST remain ActionOnly even with continuity!
                SessionCaptureCoordinator.ClassifySearchOverlay(actionOnlyBare, sameTurnQueryDeliveredWindowHandle: 9001) == SearchOverlayState.ActionOnly &&
                SessionCaptureCoordinator.ClassifySearchOverlay(queryReady) == SearchOverlayState.QueryReady &&
                SessionCaptureCoordinator.ClassifySearchOverlay(resultReadyFull) == SearchOverlayState.ResultReady &&
                SessionCaptureCoordinator.ResolveSearchTargetWindowHandle(resultReadyFull, SearchOverlayState.ResultReady) == 9001 &&
                SessionCaptureCoordinator.ClassifySearchOverlay(resultReadyTinyPill) == SearchOverlayState.ActionOnly &&
                SessionCaptureCoordinator.ClassifySearchOverlay(sameTurnFullPanel, sameTurnQueryDeliveredWindowHandle: 9001) == SearchOverlayState.ResultReady &&
                SessionCaptureCoordinator.ClassifySearchOverlay(externalRedLineOverQuery, sameTurnQueryDeliveredWindowHandle: 9001) == SearchOverlayState.ActionOnly &&
                SessionCaptureCoordinator.ClassifySearchOverlay(externalRedLineOverResult, sameTurnQueryDeliveredWindowHandle: 9001) == SearchOverlayState.ActionOnly &&
                SessionCaptureCoordinator.ResolveSearchTargetWindowHandle(externalRedLineOverResult, SearchOverlayState.ResultReady) == 0;
            check(statesOk,
                "v1.60 #173: 4-state SearchOverlayState enforces ExternalEditableFocusDetected red line first, full-size panel filter, and non-zero ResultReady target HWND");
        }

        // 2. Action-specific Search readiness classifier (submit/selection vs query editing vs modified/repeated rejections)
        {
            bool actionsOk =
                SessionCaptureCoordinator.IsSearchSubmitOrSelectionKey(new PressKeysAction("return", 1), []) &&
                SessionCaptureCoordinator.IsSearchSubmitOrSelectionKey(new PressKeysAction("enter", 1), []) &&
                SessionCaptureCoordinator.IsSearchSubmitOrSelectionKey(new PressKeysAction("down", 1), []) &&
                SessionCaptureCoordinator.IsSearchSubmitOrSelectionKey(new PressKeysAction("up", 1), []) &&
                SessionCaptureCoordinator.IsSearchSubmitOrSelectionKey(new PressKeysAction("tab", 1), []) &&
                SessionCaptureCoordinator.IsSearchSelectionOnlyKey(new PressKeysAction("tab", 1), []) &&
                !SessionCaptureCoordinator.IsSearchSelectionOnlyKey(new PressKeysAction("return", 1), []) &&
                !SessionCaptureCoordinator.IsSearchSubmitOrSelectionKey(new PressKeysAction("return", 2), []) &&
                !SessionCaptureCoordinator.IsSearchSubmitOrSelectionKey(new PressKeysAction("return", 1), ["ctrl"]) &&
                !SessionCaptureCoordinator.IsSearchSubmitOrSelectionKey(new HotkeyAction("ctrl+enter"), []) &&
                !SessionCaptureCoordinator.IsSearchSubmitOrSelectionKey(new HoldAction("return"), []) &&
                SessionCaptureCoordinator.IsSearchQueryEditingCommand(new TextAction("calc"), []) &&
                SessionCaptureCoordinator.IsSearchQueryEditingCommand(new PressKeysAction("backspace", 1), []) &&
                SessionCaptureCoordinator.IsSearchQueryEditingCommand(new HotkeyAction("ctrl+a"), []) &&
                SessionCaptureCoordinator.IsSearchQueryEditingCommand(new PressKeysAction("v", 1), ["ctrl"]) &&
                SessionCaptureCoordinator.IsSearchQueryEditingCommand(new HotkeyAction("shift+insert"), []) &&
                SessionCaptureCoordinator.RequiredSearchReadiness(new PressKeysAction("return", 1), []) == SearchReadinessRequirement.QueryOrResultReady &&
                SessionCaptureCoordinator.RequiredSearchReadiness(new TextAction("calc"), []) == SearchReadinessRequirement.QueryReady &&
                SessionCaptureCoordinator.RequiredSearchReadiness(new HotkeyAction("ctrl+enter"), []) == SearchReadinessRequirement.QueryReady;
            check(actionsOk,
                "v1.60 #173: Search readiness classifier separates unmodified single-repeat submit/selection keys from query-editing and modified/repeated chords");
        }

        // 3. Same-window QueryReady -> transient ActionOnly -> ResultReady (with child HWND shift inside SearchHost) + text blocked on ResultReady!
        {
            const nint searchHwnd = 9001;
            var searchFocusQuery = new LiveFocusIdentity(777, searchHwnd, 1) { KeyboardControl = new(1111, 777, 1) };
            var searchFocusList = new LiveFocusIdentity(777, searchHwnd, 1) { KeyboardControl = new(2222, 777, 1) };
            var snapEmpty = SearchLauncherWindowSnapshot.Empty;
            var snapQuery = new SearchLauncherWindowSnapshot(
                new HashSet<nint>(), new HashSet<nint>([searchHwnd]),
                QueryFocus: new SearchLauncherQueryFocus(searchHwnd),
                FullSizeSearchPanelWindowHandles: new HashSet<nint>([searchHwnd]));
            var snapActionOnly = new SearchLauncherWindowSnapshot(
                new HashSet<nint>(), new HashSet<nint>([searchHwnd]),
                QueryFocus: null, ResultReadyWindowHandle: null,
                FullSizeSearchPanelWindowHandles: new HashSet<nint>());
            var snapResult = new SearchLauncherWindowSnapshot(
                new HashSet<nint>(), new HashSet<nint>([searchHwnd]),
                QueryFocus: null, ResultReadyWindowHandle: searchHwnd,
                FullSizeSearchPanelWindowHandles: new HashSet<nint>([searchHwnd]));

            int probe = 0;
            var gate = new PhysicalInputGate(null, () => 1.0);
            var desktop = new SteeringTestDesktop
            {
                ObserverReady = true,
                PhysicalInput = gate,
                CurrentFocus = searchFocusQuery,
                FocusGen = 10
            };
            desktop.CustomSearchSnapshot = () =>
            {
                int n = Interlocked.Increment(ref probe);
                if (n == 1) return (true, snapEmpty);         // pre-hotkey search
                if (n == 2) return (true, snapQuery);         // verify before text Calculator
                if (n == 3)                                   // 1st probe before press down -> transient ActionOnly!
                {
                    desktop.CurrentFocus = searchFocusList;   // child focus moved from SearchBox to ResultsList!
                    return (true, snapActionOnly);
                }
                return (true, snapResult);                    // re-probe -> ResultReady on same searchHwnd!
            };

            var executed = new List<string>();
            desktop.OnExecuteFocusedKey = (cmd, hwnd) =>
            {
                executed.Add($"{cmd.RawLine}@{hwnd}");
                return ToolExecutionResult.Success("{\"ok\":true}");
            };
            var model = new SteeringTestModel(
                (_, _) => Task.FromResult("hotkey search\ntext Calculator\npress down\npress return\n"),
                (_, _) => Task.FromResult("done\n"));
            using var session = CreateSession(model, desktop, captureOnStart: true);
            var rep = await session.SubmitTurnAsync("Open Calculator via Search", false).WaitAsync(TimeSpan.FromSeconds(3));
            bool resultReadyFlowOk = rep.Completed &&
                                     executed.SequenceEqual(["text Calculator@9001", "press down@9001", "press return@9001"]);

            // Negative control: `text` MUST be blocked when Search is only ResultReady (never QueryReady)!
            var desktopBlockText = new SteeringTestDesktop
            {
                ObserverReady = true,
                PhysicalInput = new PhysicalInputGate(null, () => 1.0),
                CurrentFocus = searchFocusList,
                FocusGen = 10
            };
            int p2 = 0;
            desktopBlockText.CustomSearchSnapshot = () =>
                Interlocked.Increment(ref p2) == 1 ? (true, snapEmpty) : (true, snapResult);
            var modelBlockText = new SteeringTestModel(
                (_, _) => Task.FromResult("hotkey search\ntext ShouldBlock\n"),
                (_, _) => Task.FromResult("done\n"));
            using var sessionBlockText = CreateSession(modelBlockText, desktopBlockText, captureOnStart: true);
            _ = await sessionBlockText.SubmitTurnAsync("Text on ResultReady", false).WaitAsync(TimeSpan.FromSeconds(3));
            bool textBlockedOnResultReady = desktopBlockText.FocusedKeyTargets.Count == 0;

            check(resultReadyFlowOk && textBlockedOnResultReady,
                $"v1.60 #173: transient ActionOnly re-probes to ResultReady allowing child-shift down+return with non-zero HWND, while text stays blocked on ResultReady (flow={resultReadyFlowOk}, blockText={textBlockedOnResultReady})");
        }

        // 4. Bounded cross-round ResultReady self-heal: succeeds on unchanged FocusGeneration, REJECTS FocusGeneration drift (A->B->A),
        //    REJECTS ExternalEditableFocusDetected, and REJECTS PartiallyDelivered!
        {
            const nint searchHwnd = 9001;
            var searchFocusQuery = new LiveFocusIdentity(777, searchHwnd, 1) { KeyboardControl = new(1111, 777, 1) };
            var searchFocusList = new LiveFocusIdentity(777, searchHwnd, 1) { KeyboardControl = new(2222, 777, 1) };
            var snapEmpty = SearchLauncherWindowSnapshot.Empty;
            var snapQuery = new SearchLauncherWindowSnapshot(
                new HashSet<nint>(), new HashSet<nint>([searchHwnd]),
                QueryFocus: new SearchLauncherQueryFocus(searchHwnd),
                FullSizeSearchPanelWindowHandles: new HashSet<nint>([searchHwnd]));
            var snapActionOnly = new SearchLauncherWindowSnapshot(
                new HashSet<nint>(), new HashSet<nint>([searchHwnd]),
                QueryFocus: null, ResultReadyWindowHandle: null,
                FullSizeSearchPanelWindowHandles: new HashSet<nint>());
            var snapResult = new SearchLauncherWindowSnapshot(
                new HashSet<nint>(), new HashSet<nint>([searchHwnd]),
                QueryFocus: null, ResultReadyWindowHandle: searchHwnd,
                FullSizeSearchPanelWindowHandles: new HashSet<nint>([searchHwnd]));

            async Task<bool> RunCrossRoundSelfHealAsync(bool driftFocusGen, bool externalFocusOnRound2, bool partialDeliveryOnRound1)
            {
                int round = 0;
                int probe = 0;
                bool returnExecuted = false;
                var desktop = new SteeringTestDesktop
                {
                    ObserverReady = true,
                    PhysicalInput = new PhysicalInputGate(null, () => 1.0),
                    CurrentFocus = searchFocusQuery,
                    FocusGen = 20
                };
                desktop.CustomSearchSnapshot = () =>
                {
                    int n = Interlocked.Increment(ref probe);
                    if (round == 1)
                    {
                        if (n == 1) return (true, snapEmpty);    // pre-hotkey
                        if (n == 2) return (true, snapQuery);    // before text Notes
                        return (true, snapActionOnly);           // Round-1 3rd command (text Edit) -> fails search_not_query_ready!
                    }
                    // Round 2: Search panel is now ResultReady (unless external focus red line active)
                    desktop.CurrentFocus = searchFocusList;
                    return (true, externalFocusOnRound2 ? snapResult with { ExternalEditableFocusDetected = true } : snapResult);
                };
                desktop.OnExecuteFocusedKey = (cmd, _) =>
                {
                    if (partialDeliveryOnRound1 && cmd.Action is TextAction)
                        throw new PartiallyDispatchedOutcomeUnknownException("partial test");
                    if (cmd.Action is PressKeysAction { Key: "return" })
                        returnExecuted = true;
                    return ToolExecutionResult.Success("{\"ok\":true}");
                };
                var model = new SteeringTestModel(
                    (_, _) => { round = 1; return Task.FromResult("hotkey search\ntext Notes\ntext More\n"); },
                    (_, _) =>
                    {
                        round = 2;
                        if (driftFocusGen)
                            desktop.FocusGen = 21; // Focus left Search and came back!
                        return Task.FromResult("press return\n");
                    },
                    (_, _) => Task.FromResult("done\n"));
                using var session = CreateSession(model, desktop, captureOnStart: true);
                _ = await session.SubmitTurnAsync("Cross-round self-heal", false).WaitAsync(TimeSpan.FromSeconds(4));
                return returnExecuted;
            }

            bool healSuccess = await RunCrossRoundSelfHealAsync(driftFocusGen: false, externalFocusOnRound2: false, partialDeliveryOnRound1: false);
            bool healRejectedOnGenDrift = !(await RunCrossRoundSelfHealAsync(driftFocusGen: true, externalFocusOnRound2: false, partialDeliveryOnRound1: false));
            bool healRejectedOnExternalFocus = !(await RunCrossRoundSelfHealAsync(driftFocusGen: false, externalFocusOnRound2: true, partialDeliveryOnRound1: false));
            bool healRejectedOnPartialDelivery = !(await RunCrossRoundSelfHealAsync(driftFocusGen: false, externalFocusOnRound2: false, partialDeliveryOnRound1: true));

            check(healSuccess && healRejectedOnGenDrift && healRejectedOnExternalFocus && healRejectedOnPartialDelivery,
                $"v1.60 #173: bounded cross-round ResultReady self-heal passes on unchanged FocusGeneration and blocks gen-drift, external focus, and partial delivery (ok={healSuccess}, driftBlock={healRejectedOnGenDrift}, extBlock={healRejectedOnExternalFocus}, partialBlock={healRejectedOnPartialDelivery})");
        }

        // 5. PhysicalInputGate Reason telemetry & ResetActiveInputs() modifier cleanup preserving fence/revision/stop
        {
            double t = 10.0;
            var g1 = new PhysicalInputGate(null, () => t);
            g1.ObserveMovement(20.0);
            bool rMotion = g1.Current?.Reason == "mouse_motion";
            g1.ObserveScroll();
            bool rScroll = g1.Current?.Reason == "mouse_scroll";

            // PR #173 R1 P2 #8: Narrower pointer movement MUST NOT overwrite broader Click scope's mouse_scroll reason!
            g1.ObserveMovement(20.0);
            bool broaderReasonKept = g1.Current?.Scope == PhysicalInputScope.Click && g1.Current?.Reason == "mouse_scroll";

            var g2 = new PhysicalInputGate(null, () => t);
            g2.ObserveKey(0xA2, down: true, modifier: true); // bare LCtrl -> no fence yet
            bool bareNoFence = g2.Current is null;
            var modConflict = g2.Conflict(CommandInputScope.Keyboard);
            bool rMod = modConflict?.Reason == "modifier_hold";
            g2.ReconcileHolds(_ => false);
            bool rReconcile = g2.Current?.Reason == "reconciled_release";

            var g3 = new PhysicalInputGate(null, () => t);
            g3.ObserveKey(0xA2, down: true, modifier: true);
            g3.ObserveButton(1, down: true);
            long revBeforeReset = g3.Current!.Revision;
            g3.RequestStop();
            g3.ResetActiveInputs();
            // Active modifiers/buttons cleared, while fence, revision, and StopRequested are preserved!
            bool resetPreservedFence = g3.Current?.Revision == revBeforeReset && g3.StopRequested;
            t += 1.0;
            bool waitZeroAfterReset = g3.WaitMilliseconds() == 0;

            // End-to-end input.physical_yield telemetry carries non-empty `reason` AND completes real handoff cleanly!
            var gTel = new PhysicalInputGate(new PhysicalQuietPeriods(10, 10, 10));
            var desktopTel = new SteeringTestDesktop
            {
                ObserverReady = true,
                PhysicalInput = gTel,
                HandoffTime = _ => StreamThumbnailBuffer.MonotonicNowSeconds()
            };
            string? yieldReason = null;
            var tel = new SteeringTestTelemetry
            {
                OnEvent = (ev, f) =>
                {
                    if (ev == "input.physical_yield" && f is not null)
                        yieldReason = f.GetValueOrDefault("reason") as string;
                }
            };
            var modelTel = new SteeringTestModel(
                (_, _) => { gTel.ObserveKey(0x41, down: true, modifier: false); gTel.ObserveKey(0x41, down: false, modifier: false); return Task.FromResult("press b\n"); },
                (_, _) => Task.FromResult("done\n"));
            using var sessionTel = CreateSession(modelTel, desktopTel, captureOnStart: true, telemetry: tel);
            var repTel = await sessionTel.SubmitTurnAsync("Yield reason telemetry", false).WaitAsync(TimeSpan.FromSeconds(3));
            bool telReasonOk = repTel.Completed && desktopTel.HandoffCaptures >= 1 &&
                               desktopTel.ExecutedTools.Count == 0 && yieldReason == "key_down";

            check(rMotion && rScroll && broaderReasonKept && bareNoFence && rMod && rReconcile && resetPreservedFence && waitZeroAfterReset && telReasonOk,
                $"v1.60 #173: PhysicalInputGate reason tracking (broader scope preserved), ResetActiveInputs preserving fence/stop, and verified physical handoff reason telemetry (mot={rMotion}, scr={rScroll}, broad={broaderReasonKept}, bare={bareNoFence}, mod={rMod}, rec={rReconcile}, rst={resetPreservedFence}/{waitZeroAfterReset}, tel={yieldReason}/{repTel.Completed}/{desktopTel.HandoffCaptures})");
        }

        // 6. Round-1 P1/P2 Hardening:
        //    (a) continuingQuery arrow key while Search is still visible & external app stole focus -> BLOCKED (0 keys leaked!)
        //    (b) Repeated `press down 2` after search_not_query_ready -> BLOCKED (not self-healed AND withheld by keyboardFocusLoss!)
        //    (c) Cold Win+S launch where probe 1 sees ExternalEditableFocusDetected (Notepad still foreground) & probe 2 sees QueryReady -> succeeds within poll budget!
        //    (d) FocusGeneration drift mid-reprobe (between ActionOnly probe 1 and ResultReady probe 2) -> REJECTED!
        //    (e) Self-healed `press tab` keeps Search ownership (subsequent `press return` still targets Search HWND 9001!)
        //    (f) Failed `hotkey search` after PartiallyDelivered preserves PartiallyDelivered (never downgrades to NotStarted!)
        {
            const nint searchHwnd = 9001;
            var searchFocusQuery = new LiveFocusIdentity(777, searchHwnd, 1) { KeyboardControl = new(1111, 777, 1) };
            var searchFocusList = new LiveFocusIdentity(777, searchHwnd, 1) { KeyboardControl = new(2222, 777, 1) };
            var snapEmpty = SearchLauncherWindowSnapshot.Empty;
            var snapQuery = new SearchLauncherWindowSnapshot(
                new HashSet<nint>(), new HashSet<nint>([searchHwnd]),
                QueryFocus: new SearchLauncherQueryFocus(searchHwnd),
                FullSizeSearchPanelWindowHandles: new HashSet<nint>([searchHwnd]));
            var snapActionOnly = new SearchLauncherWindowSnapshot(
                new HashSet<nint>(), new HashSet<nint>([searchHwnd]),
                QueryFocus: null, ResultReadyWindowHandle: null,
                FullSizeSearchPanelWindowHandles: new HashSet<nint>());
            var snapResult = new SearchLauncherWindowSnapshot(
                new HashSet<nint>(), new HashSet<nint>([searchHwnd]),
                QueryFocus: null, ResultReadyWindowHandle: searchHwnd,
                FullSizeSearchPanelWindowHandles: new HashSet<nint>([searchHwnd]));

            // (a) continuingQuery `press down` while Search is still visible & Notepad stole focus -> BLOCKED!
            int roundA = 0;
            int probeA = 0;
            int downSentA = 0;
            var desktopA = new SteeringTestDesktop
            {
                ObserverReady = true,
                PhysicalInput = new PhysicalInputGate(null, () => 1.0),
                CurrentFocus = searchFocusQuery,
                FocusGen = 30
            };
            desktopA.CustomSearchSnapshot = () =>
            {
                int n = Interlocked.Increment(ref probeA);
                if (roundA == 1)
                    return n == 1 ? (true, snapEmpty) : (true, snapQuery);
                // Round 2: Search is STILL visible in background while Notepad owns foreground!
                return (true, snapActionOnly with { ExternalEditableFocusDetected = true });
            };
            desktopA.OnExecute = cmd => { if (cmd.Action is PressKeysAction { Key: "down" }) downSentA++; };
            var modelA = new SteeringTestModel(
                (_, _) => { roundA = 1; return Task.FromResult("hotkey search\ntext Calc\n"); },
                (_, _) => { roundA = 2; return Task.FromResult("press down\n"); },
                (_, _) => Task.FromResult("done\n"));
            using var sessionA = CreateSession(modelA, desktopA, captureOnStart: true);
            _ = await sessionA.SubmitTurnAsync("Continuing query external steal", false).WaitAsync(TimeSpan.FromSeconds(3));
            bool continuingArrowBlocked = downSentA == 0;

            // (b) Repeated `press down 2` after search_not_query_ready -> BLOCKED!
            int roundB = 0;
            int probeB = 0;
            int down2Sent = 0;
            var desktopB = new SteeringTestDesktop
            {
                ObserverReady = true,
                PhysicalInput = new PhysicalInputGate(null, () => 1.0),
                CurrentFocus = searchFocusQuery,
                FocusGen = 31
            };
            desktopB.CustomSearchSnapshot = () =>
            {
                int n = Interlocked.Increment(ref probeB);
                if (roundB == 1)
                    return n == 1 ? (true, snapEmpty) : (n == 2 ? (true, snapQuery) : (true, snapActionOnly));
                return (true, snapResult);
            };
            desktopB.OnExecute = cmd => { if (cmd.Action is PressKeysAction { Key: "down" }) down2Sent++; };
            var modelB = new SteeringTestModel(
                (_, _) => { roundB = 1; return Task.FromResult("hotkey search\ntext Calc\ntext Fail\n"); },
                (_, _) => { roundB = 2; return Task.FromResult("press down 2\n"); },
                (_, _) => Task.FromResult("done\n"));
            using var sessionB = CreateSession(modelB, desktopB, captureOnStart: true);
            _ = await sessionB.SubmitTurnAsync("Repeated down after loss", false).WaitAsync(TimeSpan.FromSeconds(3));
            bool repeatedArrowBlocked = down2Sent == 0;

            // (c) Cold Win+S launch: probe 1 sees ExternalEditableFocusDetected (Notepad still foreground), probe 2 sees QueryReady -> succeeds!
            int probeC = 0;
            bool textTypedCold = false;
            var desktopC = new SteeringTestDesktop
            {
                ObserverReady = true,
                PhysicalInput = new PhysicalInputGate(null, () => 1.0),
                CurrentFocus = searchFocusQuery,
                FocusGen = 32
            };
            desktopC.CustomSearchSnapshot = () =>
            {
                int n = Interlocked.Increment(ref probeC);
                if (n == 1) return (true, snapEmpty with { ExternalEditableFocusDetected = true }); // pre-hotkey (Notepad)
                if (n == 2) return (true, snapEmpty with { ExternalEditableFocusDetected = true }); // attempt 0 (Notepad still foreground!)
                return (true, snapQuery);                                                            // attempt 1 (SearchHost activated!)
            };
            desktopC.OnExecuteFocusedKey = (cmd, hwnd) =>
            {
                if (cmd.Action is TextAction && hwnd == searchHwnd) textTypedCold = true;
                return ToolExecutionResult.Success("{\"ok\":true}");
            };
            var modelC = new SteeringTestModel(
                (_, _) => Task.FromResult("hotkey search\ntext Notepad\n"),
                (_, _) => Task.FromResult("done\n"));
            using var sessionC = CreateSession(modelC, desktopC, captureOnStart: true);
            var repC = await sessionC.SubmitTurnAsync("Cold Win+S async activation", false).WaitAsync(TimeSpan.FromSeconds(3));
            bool coldPollSucceeded = repC.Completed && textTypedCold;

            // (d) FocusGeneration drift mid-reprobe (during sleep between ActionOnly probe 1 and ResultReady probe 2) -> REJECTED!
            int roundD = 0;
            int probeD = 0;
            int r2ProbeD = 0;
            int returnSentD = 0;
            var desktopD = new SteeringTestDesktop
            {
                ObserverReady = true,
                PhysicalInput = new PhysicalInputGate(null, () => 1.0),
                CurrentFocus = searchFocusQuery,
                FocusGen = 40
            };
            desktopD.CustomSearchSnapshot = () =>
            {
                int n = Interlocked.Increment(ref probeD);
                if (roundD == 1)
                    return n == 1 ? (true, snapEmpty) : (n == 2 ? (true, snapQuery) : (true, snapActionOnly));
                if (roundD == 2)
                {
                    if (Interlocked.Increment(ref r2ProbeD) == 1)
                    {
                        // Simulate A -> External -> A focus bounce during the 20ms re-probe window!
                        desktopD.FocusGen = 42;
                        return (true, snapActionOnly);
                    }
                    desktopD.CurrentFocus = searchFocusList;
                    return (true, snapResult);
                }
                return (true, snapResult);
            };
            desktopD.OnExecute = cmd => { if (cmd.Action is PressKeysAction { Key: "return" }) returnSentD++; };
            var modelD = new SteeringTestModel(
                (_, _) => { roundD = 1; return Task.FromResult("hotkey search\ntext Notes\ntext Fail\n"); },
                (_, _) => { roundD = 2; return Task.FromResult("press return\n"); },
                (_, _) => Task.FromResult("done\n"));
            using var sessionD = CreateSession(modelD, desktopD, captureOnStart: true);
            _ = await sessionD.SubmitTurnAsync("Mid-reprobe focus bounce", false).WaitAsync(TimeSpan.FromSeconds(3));
            bool midReprobeDriftBlocked = returnSentD == 0;

            // (e) Self-healed `press tab` keeps Search ownership so subsequent `press return` targets Search HWND 9001!
            int roundE = 0;
            int probeE = 0;
            var targetsE = new List<string>();
            var desktopE = new SteeringTestDesktop
            {
                ObserverReady = true,
                PhysicalInput = new PhysicalInputGate(null, () => 1.0),
                CurrentFocus = searchFocusQuery,
                FocusGen = 50
            };
            desktopE.CustomSearchSnapshot = () =>
            {
                int n = Interlocked.Increment(ref probeE);
                if (roundE == 1)
                    return n == 1 ? (true, snapEmpty) : (n == 2 ? (true, snapQuery) : (true, snapActionOnly));
                desktopE.CurrentFocus = searchFocusList;
                return (true, snapResult);
            };
            desktopE.OnExecuteFocusedKey = (cmd, hwnd) =>
            {
                targetsE.Add($"{cmd.RawLine}@{hwnd}");
                return ToolExecutionResult.Success("{\"ok\":true}");
            };
            var modelE = new SteeringTestModel(
                (_, _) => { roundE = 1; return Task.FromResult("hotkey search\ntext Calc\ntext Fail\n"); },
                (_, _) => { roundE = 2; return Task.FromResult("press tab\npress return\n"); },
                (_, _) => Task.FromResult("done\n"));
            using var sessionE = CreateSession(modelE, desktopE, captureOnStart: true);
            var repE = await sessionE.SubmitTurnAsync("Self-heal tab then return", false).WaitAsync(TimeSpan.FromSeconds(3));
            bool tabHealPreservedSearch = repE.Completed &&
                                          targetsE.SequenceEqual(["text Calc@9001", "press tab@9001", "press return@9001"]);

            // (f) Failed `hotkey search` after PartiallyDelivered preserves PartiallyDelivered (never downgrades to NotStarted!)
            string? secondRevokeDelivery = null;
            var telF = new SteeringTestTelemetry
            {
                OnEvent = (ev, f) =>
                {
                    if (ev == "keyboard.target_guard_blocked" && f is not null &&
                        f.GetValueOrDefault("reason") as string == "search_not_query_ready")
                    {
                        secondRevokeDelivery = f.GetValueOrDefault("delivery_state") as string;
                    }
                }
            };
            var desktopF = new SteeringTestDesktop
            {
                ObserverReady = true,
                PhysicalInput = new PhysicalInputGate(null, () => 1.0),
                CurrentFocus = new LiveFocusIdentity(100, 1001, 1) { KeyboardControl = new(1111, 100, 1) },
                CustomSearchSnapshot = () => (true, snapEmpty)
            };
            desktopF.OnExecute = cmd =>
            {
                if (cmd.Action is TextAction)
                    throw new PartiallyDispatchedOutcomeUnknownException("partial delivery test");
            };
            var modelF = new SteeringTestModel(
                (_, _) => Task.FromResult("text HalfSent\n"),
                (_, _) => Task.FromResult("hotkey search\ntext Retry\n"),
                (_, _) => Task.FromResult("done\n"));
            using var sessionF = CreateSession(modelF, desktopF, captureOnStart: true, telemetry: telF);
            _ = await sessionF.SubmitTurnAsync("No partial downgrade", false).WaitAsync(TimeSpan.FromSeconds(3));
            bool partialPreserved = secondRevokeDelivery == "partially_delivered";

            check(continuingArrowBlocked && repeatedArrowBlocked && coldPollSucceeded &&
                  midReprobeDriftBlocked && tabHealPreservedSearch && partialPreserved,
                $"v1.60 R1 P1/P2 hardening: continuingQuery external arrow blocked, repeated arrow blocked, cold Win+S polls through Notepad focus, mid-reprobe gen drift blocked, self-healed tab preserves Search, and partial delivery never downgrades (cont={continuingArrowBlocked}, rep={repeatedArrowBlocked}, cold={coldPollSucceeded}, midDrift={midReprobeDriftBlocked}, tab={tabHealPreservedSearch}, part={partialPreserved}/{secondRevokeDelivery})");

            // 7. Round-2 P1/P2 Hardening:
            //    (a) continuingQuery `press down` when Search is Closed does NOT disarm guard for trailing `hotkey ctrl+a` / `press backspace`!
            //    (b) `hotkey shift+down`, `press pgdn`, and `press spacebar` are all classified as IsKeyboardSelectionOrNavigationKey and blocked after focus loss!
            //    (c) Bound ResultReady panel enforces FocusGeneration on subsequent `press return` (A->B->A drift blocks return without falling into cold-open poll)!
            // (a)
            int roundG = 0;
            int probeG = 0;
            var sentG = new List<string>();
            var desktopG = new SteeringTestDesktop
            {
                ObserverReady = true,
                PhysicalInput = new PhysicalInputGate(null, () => 1.0),
                CurrentFocus = searchFocusQuery,
                FocusGen = 60
            };
            desktopG.CustomSearchSnapshot = () =>
            {
                int n = Interlocked.Increment(ref probeG);
                if (roundG == 1)
                    return n == 1 ? (true, snapEmpty) : (true, snapQuery);
                // Round 2: Search has closed -> `press down` allowed once, trailing `hotkey ctrl+a` / `press backspace` MUST abort!
                return (true, snapEmpty);
            };
            desktopG.OnExecute = cmd => sentG.Add(cmd.RawLine);
            var modelG = new SteeringTestModel(
                (_, _) => { roundG = 1; return Task.FromResult("hotkey search\ntext Calc\n"); },
                (_, _) => { roundG = 2; return Task.FromResult("press down\nhotkey ctrl+a\npress backspace\n"); },
                (_, _) => Task.FromResult("done\n"));
            using var sessionG = CreateSession(modelG, desktopG, captureOnStart: true);
            _ = await sessionG.SubmitTurnAsync("Arrow does not disarm trailing edits", false).WaitAsync(TimeSpan.FromSeconds(3));
            bool arrowKeepsTrailingGuard = sentG.Contains("press down") && !sentG.Contains("hotkey ctrl+a") && !sentG.Contains("press backspace");

            // (b)
            bool aliasesAndHotkeysGuarded =
                SessionCaptureCoordinator.IsKeyboardSelectionOrNavigationKey(new HotkeyAction("shift+down")) &&
                SessionCaptureCoordinator.IsKeyboardSelectionOrNavigationKey(new HotkeyAction("ctrl+home")) &&
                SessionCaptureCoordinator.IsKeyboardSelectionOrNavigationKey(new PressKeysAction("pgdn", 1)) &&
                SessionCaptureCoordinator.IsKeyboardSelectionOrNavigationKey(new PressKeysAction("pgup", 1)) &&
                SessionCaptureCoordinator.IsKeyboardSelectionOrNavigationKey(new PressKeysAction("spacebar", 1));

            // (c) Bound ResultReady panel enforces FocusGeneration on subsequent `press return`
            int probeH = 0;
            var sentH = new List<string>();
            var desktopH = new SteeringTestDesktop
            {
                ObserverReady = true,
                PhysicalInput = new PhysicalInputGate(null, () => 1.0),
                CurrentFocus = searchFocusQuery,
                FocusGen = 70
            };
            desktopH.CustomSearchSnapshot = () =>
            {
                int n = Interlocked.Increment(ref probeH);
                if (n == 1) return (true, snapEmpty);
                if (n == 2) return (true, snapQuery);
                desktopH.CurrentFocus = searchFocusList;
                return (true, snapResult);
            };
            desktopH.OnExecuteFocusedKey = (cmd, _) =>
            {
                sentH.Add(cmd.RawLine);
                if (cmd.RawLine == "press down")
                    desktopH.FocusGen = 72; // Focus bounced A -> External -> A between down and return!
                return ToolExecutionResult.Success("{\"ok\":true}");
            };
            var modelH = new SteeringTestModel(
                (_, _) => Task.FromResult("hotkey search\ntext Calc\npress down\npress return\n"),
                (_, _) => Task.FromResult("done\n"));
            using var sessionH = CreateSession(modelH, desktopH, captureOnStart: true);
            _ = await sessionH.SubmitTurnAsync("Bound ResultReady focus bounce", false).WaitAsync(TimeSpan.FromSeconds(3));
            bool boundResultDriftBlocked = sentH.SequenceEqual(["text Calc", "press down"]);

            check(arrowKeepsTrailingGuard && aliasesAndHotkeysGuarded && boundResultDriftBlocked,
                $"v1.60 R2 P1/P2 hardening: continuingQuery arrow preserves trailing edit guard, hotkey/alias selection keys withheld, and bound ResultReady enforces FocusGeneration (trail={arrowKeepsTrailingGuard}, alias={aliasesAndHotkeysGuarded}, boundDrift={boundResultDriftBlocked})");

            // 8. Round-3 P1 Hardening:
            //    (a) NonResultControlFocusDetected (e.g. Button inside Search panel) beats same-turn continuity inference -> ActionOnly!
            //    (b) Cold `hotkey search -> press down -> [drift] -> press return` AND `hotkey search -> text Calc -> hotkey ctrl+a -> [drift] -> press return` keep FocusGeneration binding and block Return!
            //    (c) Selection focus drift truncates the batch immediately (trailing `click` MUST NOT run!)
            var buttonFocusFullPanel = new SearchLauncherWindowSnapshot(
                new HashSet<nint>(), new HashSet<nint>([searchHwnd]),
                QueryFocus: null, ResultReadyWindowHandle: null,
                FullSizeSearchPanelWindowHandles: new HashSet<nint>([searchHwnd]),
                ExternalEditableFocusDetected: false,
                NonResultControlFocusDetected: true);
            bool buttonBeatsContinuity =
                SessionCaptureCoordinator.ClassifySearchOverlay(buttonFocusFullPanel, sameTurnQueryDeliveredWindowHandle: searchHwnd) == SearchOverlayState.ActionOnly &&
                SessionCaptureCoordinator.ResolveSearchTargetWindowHandle(buttonFocusFullPanel, SearchOverlayState.ResultReady, sameTurnQueryDeliveredWindowHandle: searchHwnd) == 0;

            // (b1) Cold hotkey search -> press down -> [drift] -> click (also verifies (c) real batch truncation!)
            int probeI = 0;
            var executedI = new List<string>();
            var desktopI = new SteeringTestDesktop
            {
                ObserverReady = true,
                PhysicalInput = new PhysicalInputGate(null, () => 1.0),
                CurrentFocus = searchFocusList,
                FocusGen = 80
            };
            desktopI.CustomSearchSnapshot = () =>
                Interlocked.Increment(ref probeI) == 1 ? (true, snapEmpty) : (true, snapResult);
            desktopI.OnExecute = cmd => executedI.Add(cmd.RawLine);
            desktopI.OnExecuteFocusedKey = (cmd, _) =>
            {
                executedI.Add(cmd.RawLine);
                if (cmd.RawLine == "press down")
                    desktopI.FocusGen = 82; // drift during cold ResultReady selection!
                return ToolExecutionResult.Success("{\"ok\":true}");
            };
            var modelI = new SteeringTestModel(
                (_, _) => Task.FromResult("hotkey search\npress down\nclick\n"),
                (_, _) => Task.FromResult("done\n"));
            using var sessionI = CreateSession(modelI, desktopI, captureOnStart: true);
            _ = await sessionI.SubmitTurnAsync("Cold ResultReady drift truncates trailing click", false).WaitAsync(TimeSpan.FromSeconds(3));
            bool coldDriftTruncatedClick = executedI.SequenceEqual(["hotkey search", "press down"]);

            // (b2) `hotkey search -> text Calc -> hotkey ctrl+a -> [drift] -> press return` retains FocusGeneration binding across ctrl+a!
            int probeJ = 0;
            var executedJ = new List<string>();
            var desktopJ = new SteeringTestDesktop
            {
                ObserverReady = true,
                PhysicalInput = new PhysicalInputGate(null, () => 1.0),
                CurrentFocus = searchFocusQuery,
                FocusGen = 90
            };
            desktopJ.CustomSearchSnapshot = () =>
            {
                int n = Interlocked.Increment(ref probeJ);
                if (n == 1) return (true, snapEmpty);
                if (n <= 3) return (true, snapQuery);
                desktopJ.CurrentFocus = searchFocusList;
                return (true, snapResult);
            };
            desktopJ.OnExecuteFocusedKey = (cmd, _) =>
            {
                executedJ.Add(cmd.RawLine);
                if (cmd.RawLine == "hotkey ctrl+a")
                    desktopJ.FocusGen = 92; // drift right after in-Search ctrl+a!
                return ToolExecutionResult.Success("{\"ok\":true}");
            };
            var modelJ = new SteeringTestModel(
                (_, _) => Task.FromResult("hotkey search\ntext Calc\nhotkey ctrl+a\npress return\n"),
                (_, _) => Task.FromResult("done\n"));
            using var sessionJ = CreateSession(modelJ, desktopJ, captureOnStart: true);
            _ = await sessionJ.SubmitTurnAsync("In-Search ctrl+a keeps FocusGeneration binding", false).WaitAsync(TimeSpan.FromSeconds(3));
            bool ctrlAKeptBindingAndBlockedReturn = executedJ.SequenceEqual(["text Calc", "hotkey ctrl+a"]);

            check(buttonBeatsContinuity && coldDriftTruncatedClick && ctrlAKeptBindingAndBlockedReturn,
                $"v1.60 R3 P1 hardening: NonResultControlFocusDetected beats continuity, cold ResultReady selection drift truncates trailing click, and in-Search ctrl+a retains FocusGeneration binding (btn={buttonBeatsContinuity}, trunc={coldDriftTruncatedClick}, ctrlA={ctrlAKeptBindingAndBlockedReturn})");

            // 9. Round-4 P1 Hardening:
            //    (a) A->B->A FocusGeneration drift DURING `text Calc` does NOT overwrite original VerifiedFocusGeneration and truncates trailing `press return`!
            //    (b) In-Search `hotkey shift+down` retains Search binding and catches FocusGeneration drift immediately!
            //    (c) VerifiedControl probe mismatch (probe saw ListBox 2222, then same-panel Button 3333 took focus before preCommandFocus) blocks `press return`!
            int probeK = 0;
            var executedK = new List<string>();
            var desktopK = new SteeringTestDesktop
            {
                ObserverReady = true,
                PhysicalInput = new PhysicalInputGate(null, () => 1.0),
                CurrentFocus = searchFocusQuery,
                FocusGen = 100
            };
            desktopK.CustomSearchSnapshot = () =>
                Interlocked.Increment(ref probeK) == 1 ? (true, snapEmpty) : (true, snapQuery);
            desktopK.OnExecuteFocusedKey = (cmd, _) =>
            {
                executedK.Add(cmd.RawLine);
                if (cmd.Action is TextAction)
                    desktopK.FocusGen = 102; // A->B->A focus bounce DURING text dispatch!
                return ToolExecutionResult.Success("{\"ok\":true}");
            };
            var modelK = new SteeringTestModel(
                (_, _) => Task.FromResult("hotkey search\ntext Calc\npress return\n"),
                (_, _) => Task.FromResult("done\n"));
            using var sessionK = CreateSession(modelK, desktopK, captureOnStart: true);
            _ = await sessionK.SubmitTurnAsync("Drift during text dispatch", false).WaitAsync(TimeSpan.FromSeconds(3));
            bool textDriftBlockedReturn = executedK.SequenceEqual(["text Calc"]);

            int probeL = 0;
            var executedL = new List<string>();
            var desktopL = new SteeringTestDesktop
            {
                ObserverReady = true,
                PhysicalInput = new PhysicalInputGate(null, () => 1.0),
                CurrentFocus = searchFocusQuery,
                FocusGen = 110
            };
            desktopL.CustomSearchSnapshot = () =>
                Interlocked.Increment(ref probeL) == 1 ? (true, snapEmpty) : (true, snapQuery);
            desktopL.OnExecuteFocusedKey = (cmd, _) =>
            {
                executedL.Add(cmd.RawLine);
                if (cmd.RawLine == "hotkey shift+down")
                    desktopL.FocusGen = 112;
                return ToolExecutionResult.Success("{\"ok\":true}");
            };
            var modelL = new SteeringTestModel(
                (_, _) => Task.FromResult("hotkey search\ntext Calc\nhotkey shift+down\npress return\n"),
                (_, _) => Task.FromResult("done\n"));
            using var sessionL = CreateSession(modelL, desktopL, captureOnStart: true);
            _ = await sessionL.SubmitTurnAsync("In-Search shift+down drift", false).WaitAsync(TimeSpan.FromSeconds(3));
            bool shiftDownDriftBlockedReturn = executedL.SequenceEqual(["text Calc", "hotkey shift+down"]);

            int probeM = 0;
            var executedM = new List<string>();
            var searchFocusButton = new LiveFocusIdentity(777, searchHwnd, 1) { KeyboardControl = new(3333, 777, 1) };
            var snapResultWithListCtrl = snapResult with { VerifiedControl = new KeyboardControlIdentity(2222, 777, 1) };
            var desktopM = new SteeringTestDesktop
            {
                ObserverReady = true,
                PhysicalInput = new PhysicalInputGate(null, () => 1.0),
                CurrentFocus = searchFocusQuery,
                FocusGen = 120
            };
            desktopM.CustomSearchSnapshot = () =>
            {
                int n = Interlocked.Increment(ref probeM);
                if (n == 1) return (true, snapEmpty);
                if (n == 2) return (true, snapQuery);
                // Probe observes ListBox (2222), then Button (3333) steals same-panel child focus before preCommandFocus!
                desktopM.CurrentFocus = searchFocusButton;
                return (true, snapResultWithListCtrl);
            };
            desktopM.OnExecuteFocusedKey = (cmd, _) =>
            {
                executedM.Add(cmd.RawLine);
                return ToolExecutionResult.Success("{\"ok\":true}");
            };
            var modelM = new SteeringTestModel(
                (_, _) => Task.FromResult("hotkey search\ntext Calc\npress return\n"),
                (_, _) => Task.FromResult("done\n"));
            using var sessionM = CreateSession(modelM, desktopM, captureOnStart: true);
            _ = await sessionM.SubmitTurnAsync("Same-panel Button steals focus after ResultReady probe", false).WaitAsync(TimeSpan.FromSeconds(3));
            bool verifiedControlMismatchBlocked = executedM.SequenceEqual(["text Calc"]);

            check(textDriftBlockedReturn && shiftDownDriftBlockedReturn && verifiedControlMismatchBlocked,
                $"v1.60 R4 P1 hardening: text-dispatch FocusGeneration drift truncates Return, shift+down keeps binding & catches drift, and VerifiedControl mismatch blocks same-panel Button activation (textDrift={textDriftBlockedReturn}, shiftDown={shiftDownDriftBlockedReturn}, ctrlMismatch={verifiedControlMismatchBlocked})");
        }
    }

    private static async Task TestRound1P0P1HardeningRegressionsAsync(Action<bool, string> check)
    {
        // 1. P0 #1: Final Brake while commit-risk Return is actively suspended in WaitForCommitAsync MUST NEVER open barrier!
        var modelRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var modelEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var desktop1 = new SteeringTestDesktop();
        var model1 = new SteeringTestModel(async (_, ct) =>
        {
            modelEntered.TrySetResult();
            await modelRelease.Task.WaitAsync(ct);
            return "press return\n";
        });
        using var s1 = CreateSession(model1, desktop1, voiceHoldEnabled: true);
        s1.OnVoiceSessionStarted();
        Task<AgentTurnReport> t1 = s1.SubmitTurnAsync("Submit", fromVoice: false);
        await modelEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));
        s1.OnVoiceSpeechStarted("uBrake1");
        modelRelease.TrySetResult();
        await Task.Delay(50); // Return is now actively suspended inside permit.WaitForCommitAsync()!
        await s1.HandleVoiceFinalTranscriptAsync("别发", new SpeechUtteranceMetrics(0.020, 0.012, 300, 15), "uBrake1");
        var r1 = await t1.WaitAsync(TimeSpan.FromSeconds(3));
        check(!r1.Completed && desktop1.ExecutedTools.Count == 0,
            "v1.29 PR#120 R1 P0#1: Final Brake while Return waits at commit barrier revokes atomically with zero execution");

        // 2. P0/P1 #3: DesktopControlEnabled revoked during voice hold -> benign ShortBurst wakes waiter -> Return blocked!
        var enter2 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var rel2 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var desktop2 = new SteeringTestDesktop();
        var model2 = new SteeringTestModel(async (_, ct) =>
        {
            enter2.TrySetResult();
            await rel2.Task.WaitAsync(ct);
            return "press return\n";
        }, (_, _) => Task.FromResult("done\n"));
        using var s2 = CreateSession(model2, desktop2, voiceHoldEnabled: true);
        s2.OnVoiceSessionStarted();
        Task<AgentTurnReport> t2 = s2.SubmitTurnAsync("Submit", fromVoice: false);
        await enter2.Task.WaitAsync(TimeSpan.FromSeconds(2));
        s2.OnVoiceSpeechStarted("uPerm");
        rel2.TrySetResult();
        await Task.Delay(50);
        s2.DesktopControlEnabled = false;
        s2.OnVoiceSpeechDiscarded("uPerm", SpeechDiscardReason.ShortBurst);
        _ = await t2.WaitAsync(TimeSpan.FromSeconds(3));
        check(desktop2.ExecutedTools.Count == 0,
            "v1.29 PR#120 R1 P0#3: revoking DesktopControlEnabled during voice hold blocks Return after benign release");

        // 3. P1 #7 + R2: Left/right modifier aliases AND unsafe press-order prefixes (`alt+s+shift`) require barrier!
        check(VoiceCommitRisk.RequiresBarrier(new HotkeyAction("lalt+s")) &&
              VoiceCommitRisk.RequiresBarrier(new HotkeyAction("ralt+s")) &&
              VoiceCommitRisk.RequiresBarrier(new HotkeyAction("lctrl+lshift+d")) &&
              VoiceCommitRisk.RequiresBarrier(new HotkeyAction("alt+s+shift")) &&
              VoiceCommitRisk.RequiresBarrier(new PressKeysAction("s", 1), heldInputs: ["ralt"]),
            "v1.29 PR#120 R1/R2 P1#7: left/right modifier aliases and unsafe press-order prefixes never bypass VoiceCommitRisk barrier");

        // 4. P1 #8 + R2: ExecutionPermit.PushCurrent(permit, approvedRevision) automatically blocks Held->Open cycle mid-operation!
        var revPermit = new ExecutionPermit();
        ulong startRev = revPermit.Revision;
        using (ExecutionPermit.PushCurrent(revPermit, approvedRevision: startRev))
        {
            revPermit.Hold();
            revPermit.Release();
            bool revMismatchWithheld = false;
            try { ExecutionPermit.Post(commit: true, static () => { }); }
            catch (WithheldBeforeDispatchException) { revMismatchWithheld = true; }
            check(revMismatchWithheld,
                "v1.29 PR#120 R1/R2 P1#8: ExecutionPermit PushCurrent(approvedRevision) automatically blocks Held->Open cycle");
        }

        // 5. P1 #9: EffectLedger converts in-flight executing external action to unknown outcome on hard interrupt!
        var ledger = new EffectLedger();
        ledger.BeginExecutingExternalAction("press return");
        ledger.ConvertExecutingExternalToUnknownIfActive();
        check(ledger.UnknownOutcomeEntries.Count == 1 &&
              ledger.InterruptedExternalSummary is { } sum &&
              sum.Contains("unknown outcome: press return", StringComparison.Ordinal),
            "v1.29 PR#120 R1 P1#9: EffectLedger preserves in-flight executing external action as unknown outcome on hard interrupt");

        // 6. R2 P1: OnVoiceFaulted synchronously revokes active turn permit AND clears ALL pending holds!
        var faultEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var faultDesktop = new SteeringTestDesktop();
        var faultModel = new SteeringTestModel(async (_, ct) =>
        {
            faultEntered.TrySetResult();
            await Task.Delay(5000, ct);
            return "press return\n";
        });
        using var faultSession = CreateSession(faultModel, faultDesktop, voiceHoldEnabled: true);
        faultSession.OnVoiceSessionStarted();
        Task<AgentTurnReport> faultTurn = faultSession.SubmitTurnAsync("Fault test", fromVoice: false);
        await faultEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));
        faultSession.OnVoiceSpeechStarted("uF1");
        faultSession.OnVoiceSpeechStarted("uF2");
        faultSession.OnVoiceFaulted("socket_crash");
        bool clearedAllHoldsSync = faultSession.ActiveVoiceHoldCount == 0;
        var faultReport = await faultTurn.WaitAsync(TimeSpan.FromSeconds(3));
        check(clearedAllHoldsSync && !faultReport.Completed && faultDesktop.ExecutedTools.Count == 0,
            "v1.29 PR#120 R2 P1: OnVoiceFaulted synchronously revokes permit and clears ALL pending holds");

        // 7. R2 P1: Partial brake immediately followed by revised compound Final BEFORE old turn unwinds NEVER swallows Final!
        var brakeEnter = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var observedAfterBrake = new ConcurrentQueue<string>();
        var brakeDesktop = new SteeringTestDesktop();
        var brakeModel = new SteeringTestModel(
            async (req, ct) =>
            {
                observedAfterBrake.Enqueue(req.UserText);
                brakeEnter.TrySetResult();
                await Task.Delay(5000, ct);
                return "press return\n";
            },
            (req, _) =>
            {
                observedAfterBrake.Enqueue(req.UserText);
                return Task.FromResult("say \"Redirected\"\ndone\n");
            });
        using var brakeSession = CreateSession(brakeModel, brakeDesktop);
        brakeSession.OnVoiceSessionStarted();
        Task<AgentTurnReport> brakeTurn1 = brakeSession.SubmitTurnAsync("Old task", fromVoice: false);
        await brakeEnter.Task.WaitAsync(TimeSpan.FromSeconds(2));
        brakeSession.OnVoiceSpeechStarted("uRaceBrake");
        brakeSession.OnVoicePartialTranscript("不对", "uRaceBrake", new SpeechUtteranceMetrics(0.020, 0.012, 220, 11));
        // Do NOT await brakeTurn1 first — fire revised compound Final IMMEDIATELY while brakeTurn1 is still unwinding!
        var redirected = await brakeSession.HandleVoiceFinalTranscriptAsync(
            "不对，打开 Chrome",
            new SpeechUtteranceMetrics(0.032, 0.018, 500, 25),
            "uRaceBrake");
        _ = await brakeTurn1.WaitAsync(TimeSpan.FromSeconds(3));
        check(redirected is { Completed: true } &&
              observedAfterBrake.ToArray().Any(p => p.Contains("不对，打开 Chrome", StringComparison.Ordinal)),
            "v1.29 PR#120 R2 P1: revised compound Final arriving immediately after partial brake falls back cleanly to replacement turn");

        // 8. R2 P0 #1: Normal turn completion does NOT wipe an active pending voice hold!
        var doneEnter = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var doneRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var doneDesktop = new SteeringTestDesktop();
        var doneModel = new SteeringTestModel(async (_, ct) =>
        {
            doneEnter.TrySetResult();
            await doneRelease.Task.WaitAsync(ct);
            return "say \"Done\"\ndone\n";
        });
        using var doneSession = CreateSession(doneModel, doneDesktop, voiceHoldEnabled: true);
        doneSession.OnVoiceSessionStarted();
        Task<AgentTurnReport> doneTurn = doneSession.SubmitTurnAsync("Quick reply", fromVoice: false);
        await doneEnter.Task.WaitAsync(TimeSpan.FromSeconds(2));
        doneSession.OnVoiceSpeechStarted("uSurvivingHold");
        doneRelease.TrySetResult();
        var doneReport = await doneTurn.WaitAsync(TimeSpan.FromSeconds(3));
        bool holdSurvivedCompletion = doneReport.Completed && doneSession.ActiveVoiceHoldCount == 1;
        doneSession.OnVoiceSpeechDiscarded("uSurvivingHold", SpeechDiscardReason.ShortBurst);
        check(holdSurvivedCompletion && doneSession.ActiveVoiceHoldCount == 0,
            "v1.29 PR#120 R2 P0#1: CompleteTurn never wipes surviving active-speech holds belonging to other turns");
    }

    private static async Task TestRound3HardeningRegressionsAsync(Action<bool, string> check)
    {
        // 1. R3 P0 #1: Hard revocation after accepted steering MUST NOT re-mint a fresh Open permit!
        var r3Step1Enter = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var r3Step2Entered = false;
        var r3Desktop = new SteeringTestDesktop();
        var r3Model = new SteeringTestModel(
            async (_, ct) =>
            {
                r3Step1Enter.TrySetResult();
                await Task.Delay(Timeout.Infinite, ct);
                return "done\n";
            },
            (_, _) =>
            {
                r3Step2Entered = true;
                return Task.FromResult("click left\ndone\n");
            });
        using var r3Session = CreateSession(r3Model, r3Desktop, voiceHoldEnabled: true);
        r3Session.OnVoiceSessionStarted();
        Task<AgentTurnReport> r3Turn = r3Session.SubmitTurnAsync("Do task", fromVoice: false);
        await r3Step1Enter.Task.WaitAsync(TimeSpan.FromSeconds(2));
        // Enqueue steering A (moves permit to Yielding) + hold B, then fail-close B synchronously!
        r3Session.HoldVoiceCommit("uFailB", 30.0);
        bool steeredA = r3Session.EnqueueSteering("also click send", "uSteerA");
        r3Session.FailClosedHoldSyncAndScheduleInterrupt("uFailB", "server_error");
        var r3Report = await r3Turn.WaitAsync(TimeSpan.FromSeconds(3));
        check(steeredA && r3Report.Interrupted && !r3Step2Entered && r3Desktop.ExecutedTools.Count == 0,
            "v1.29 PR#120 R3 P0#1: Hard-revoked turn after accepted steering never mints a fresh Open permit or executes commit");

        // 2. R3 P1 #5: OnVoiceSessionStopped synchronously settles lingering voice holds & timers so immediate text turn runs Open!
        var stopEnter = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stopDesktop = new SteeringTestDesktop();
        var stopModel = new SteeringTestModel(
            async (_, ct) =>
            {
                stopEnter.TrySetResult();
                await Task.Delay(30, ct);
                return "done\n";
            },
            (_, _) => Task.FromResult("click left\ndone\n"));
        using var stopSession = CreateSession(stopModel, stopDesktop, voiceHoldEnabled: true);
        stopSession.OnVoiceSessionStarted();
        Task<AgentTurnReport> t1 = stopSession.SubmitTurnAsync("Voice work", fromVoice: true);
        await stopEnter.Task.WaitAsync(TimeSpan.FromSeconds(2));
        // Acquire a short hold timer (150ms) during active turn, then manually stop mic before turn completes!
        stopSession.HoldVoiceCommit("uStoppedMic", timeoutSeconds: 0.15, requireVoiceSessionActive: true);
        bool holdWasPresent = stopSession.ActiveVoiceHoldCount == 1;
        stopSession.OnVoiceSessionStopped(triggerConsolidation: false);
        bool holdClearedOnStop = stopSession.ActiveVoiceHoldCount == 0;
        _ = await t1.WaitAsync(TimeSpan.FromSeconds(3));
        // Immediately submit a text turn and wait past the old 150ms hold timer — must complete cleanly!
        var textReport = await stopSession.SubmitTurnAsync("Text click now", fromVoice: false).WaitAsync(TimeSpan.FromSeconds(3));
        await Task.Delay(200);
        check(holdWasPresent && holdClearedOnStop && textReport.Completed && stopDesktop.ExecutedTools.Contains("click"),
            "v1.29 PR#120 R3 P1#5: OnVoiceSessionStopped synchronously clears holds/timers so immediate next text turn runs Open");

        // 3. R3 P1 #4: Anonymous partial (item_id missing) while A awaits commit ACK and B is active NEVER enters shadow/brake or borrows B's RMS!
        double now = 100.0;
        int brakeEligibleDeltas = 0;
        int stablePartials = 0;
        int committedA = 0;
        var emittedTranscripts = new List<VoiceTranscriptEvent>();
        using var ambigClient = new PersistentVoiceClient(
            vadConfiguration: new HybridVadConfiguration
            {
                SpeechStartThreshold = 0.015,
                MinOnsetFrames = 1,
                MinSpeechMs = 120,
                MinUtterancePeakRms = 0.010,
                SilenceDurationMs = 120,
                EarlySmartTurnMinSilenceMs = 0
            },
            turnDetectionMode: AzureTurnDetectionMode.ClientEnergyVad,
            outboundSenderOverride: _ => { },
            nowProvider: () => now);
        await ambigClient.ConnectDirectAsync();
        ambigClient.HandleServerEventJson("""{"type":"session.updated"}""");
        ambigClient.SpeechStopped += (_, _, _) => committedA++;
        ambigClient.DeltaWithMetricsReceived += (_, _, _) => brakeEligibleDeltas++;
        ambigClient.IntermediateHypothesisWithMetricsReceived += (_, _, _) => brakeEligibleDeltas++;
        ambigClient.StablePartialReceived += (_, _, _) => stablePartials++;
        ambigClient.TranscriptReceived += ev => emittedTranscripts.Add(ev);

        byte[] loud = BuildPcm16Sine(amplitude: 4000, durationMs: 20);
        byte[] silence = new byte[960];
        // Utterance A speaks and commits (now waiting UNACKED in _pendingCommitSlots without Final yet)
        for (int i = 0; i < 15; i++) { await ambigClient.AppendAudioPcm16Async(loud); now += 0.02; }
        for (int i = 0; i < 10; i++) { await ambigClient.AppendAudioPcm16Async(silence); now += 0.02; }
        // Utterance B starts speaking (active direct utterance B while A is still awaiting ACK)
        for (int i = 0; i < 5; i++) { await ambigClient.AppendAudioPcm16Async(loud); now += 0.02; }
        // Anonymous partial (no item_id!) arrives — ambiguous between unacked A and B; MUST NOT enter brake/shadow/B!
        ambigClient.HandleServerEventJson("""{"type":"conversation.item.input_audio_transcription.delta","delta":"停"}""");
        ambigClient.HandleServerEventJson("""{"type":"conversation.item.input_audio_transcription.intermediate","transcript":"停"}""");
        bool anyPartialTranscriptEmitted = emittedTranscripts.Any(
            e => e.Kind is VoiceTranscriptEventKind.Delta or VoiceTranscriptEventKind.IntermediateHypothesis);
        check(committedA == 1 && brakeEligibleDeltas == 0 && stablePartials == 0 && !anyPartialTranscriptEmitted,
            "v1.29 PR#120 R3 P1#4: Anonymous partial with multiple candidate utterances never enters shadow, associates with B, or triggers brake");

        // 4. R3 P1 #3: Pre-roll last-slice send succeeds right as ReceiveLoop detects close -> retries cleanly on fresh socket!
        int socketsCreated = 0;
        var secondSocketCommitted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var retryDiscards = new List<(string? Uid, SpeechDiscardReason Reason)>();
        using var retryClient = new PersistentVoiceClient(
            vadConfiguration: new HybridVadConfiguration
            {
                SpeechStartThreshold = 0.015,
                MinOnsetFrames = 1,
                MinSpeechMs = 80,
                MinUtterancePeakRms = 0.010,
                SilenceDurationMs = 120,
                EarlySmartTurnMinSilenceMs = 0
            },
            turnDetectionMode: AzureTurnDetectionMode.ClientEnergyVad,
            socketFactory: () =>
            {
                int id = Interlocked.Increment(ref socketsCreated);
                return new PreRollRaceFakeSocket(id, secondSocketCommitted);
            },
            connectOnStart: true);
        retryClient.SpeechDiscarded += (uid, reason) => retryDiscards.Add((uid, reason));
        var retryPcm = System.Threading.Channels.Channel.CreateUnbounded<byte[]>();
        using var audioCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        Task retryRunTask = retryClient.RunAsync(retryPcm.Reader.ReadAllAsync(audioCts.Token), audioCts.Token);
        await Task.Delay(80); // let connectOnStart open socket #1
        byte[] loud40 = BuildPcm16Sine(amplitude: 4000, durationMs: 40);
        byte[] silence40 = new byte[1920];
        for (int i = 0; i < 10; i++) { retryPcm.Writer.TryWrite(loud40); await Task.Delay(15); }
        for (int i = 0; i < 25; i++) { retryPcm.Writer.TryWrite(silence40); await Task.Delay(15); }
        bool committedOnRetrySocket = false;
        try { committedOnRetrySocket = await secondSocketCommitted.Task.WaitAsync(TimeSpan.FromSeconds(4)); }
        catch { }
        retryPcm.Writer.Complete();
        await retryClient.StopAsync();
        try { await retryRunTask.WaitAsync(TimeSpan.FromSeconds(2)); } catch { }
        check(socketsCreated >= 2 && committedOnRetrySocket && !retryDiscards.Any(d => d.Reason == SpeechDiscardReason.Disconnected),
            "v1.29 PR#120 R3 P1#3: Concurrent close right after pre-roll final slice retries transparently on fresh socket without losing utterance");

        // 5. R3 P1 #7: Generation-scoped CancelInFlightTurn never cancels a newer turn's stream!
        var genModel = new GenerationScopedTestModel();
        var genTurn2Started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var genTurn2Release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        genModel.EnqueueHandler(async (_, ct) => { await Task.Delay(Timeout.Infinite, ct); return "done\n"; });
        genModel.EnqueueHandler(async (_, ct) =>
        {
            genTurn2Started.TrySetResult();
            await genTurn2Release.Task.WaitAsync(ct);
            return "say \"Turn 2 survived\"\ndone\n";
        });
        var genDesktop = new SteeringTestDesktop();
        using var genSession = CreateSession(genModel, genDesktop);
        Task<AgentTurnReport> genT1 = genSession.SubmitTurnAsync("Old turn", fromVoice: false);
        await Task.Delay(30);
        Task<AgentTurnReport> genT2 = genSession.SubmitTurnAsync("New turn", fromVoice: false);
        await genTurn2Started.Task.WaitAsync(TimeSpan.FromSeconds(2));
        // Simulate stale generation cancel barrier from old turn (gen <= 2 while turn 2 is on gen > 2)
        genModel.CancelInFlightTurn(maxGenerationToCancel: 1);
        genTurn2Release.TrySetResult();
        _ = await genT1.WaitAsync(TimeSpan.FromSeconds(3));
        var genT2Report = await genT2.WaitAsync(TimeSpan.FromSeconds(3));
        check(genT2Report.Completed && genModel.IgnoredStaleCancelCount >= 1,
            "v1.29 PR#120 R3 P1#7: Generation-scoped CancelInFlightTurn ignores stale cancel when newer turn stream is active");

        // 6. R4 P1 #1: Hard-revoked turn cancelled via stepCts before async InterruptInternalAsync advances epoch
        //    exits cleanly as Interrupted (NEVER falling into AgentSessionState.Error)!
        var r4Enter = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var r4Desktop = new SteeringTestDesktop();
        var r4Model = new SteeringTestModel(async (_, ct) =>
        {
            r4Enter.TrySetResult();
            await Task.Delay(Timeout.Infinite, ct);
            return "done\n";
        });
        using var r4Session = CreateSession(r4Model, r4Desktop);
        r4Session.OnVoiceSessionStarted();
        Task<AgentTurnReport> r4Turn = r4Session.SubmitTurnAsync("Run task", fromVoice: false);
        await r4Enter.Task.WaitAsync(TimeSpan.FromSeconds(2));
        // Directly invoke RevokePermitAndDetachBrakingHold (cancels stepCts synchronously WITHOUT advancing epoch yet!)
        _ = r4Session.RevokePermitAndDetachBrakingHold("uBrakeSync");
        var r4Report = await r4Turn.WaitAsync(TimeSpan.FromSeconds(3));
        check(r4Report.Interrupted && r4Session.Snapshot.State != AgentSessionState.Error,
            "v1.29 PR#120 R4 P1#1: Synchronous HardRevoked stepCts cancel settles cleanly as Interrupted, never Error");

        // 7. R4 P1 #2: ShortBurst during pre-roll on healthy socket NEVER closes socket, NEVER retries, and NEVER resurrects!
        int sbSockets = 0;
        int sbCommits = 0;
        var sbDiscards = new List<(string? Uid, SpeechDiscardReason Reason)>();
        using var sbClient = new PersistentVoiceClient(
            socketFactory: () =>
            {
                Interlocked.Increment(ref sbSockets);
                return new HealthySlowPreRollSocket(() => Interlocked.Increment(ref sbCommits));
            },
            turnOptions: new AcousticTurnOptions { OnsetWindowFrames = 4, OnsetRequiredVoicedFrames = 2, MinSpeechMs = 240, EndSilenceMs = 160 },
            connectOnStart: true);
        sbClient.SpeechDiscarded += (uid, reason) => sbDiscards.Add((uid, reason));
        var sbPcm = System.Threading.Channels.Channel.CreateUnbounded<byte[]>();
        using var sbCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        Task sbRun = sbClient.RunAsync(sbPcm.Reader.ReadAllAsync(sbCts.Token), sbCts.Token);
        await Task.Delay(80);
        // Feed 80ms of speech (>= onset, < 240ms MinSpeechMs) + silence so SpeechStarted fires and ShortBurst cancels while pre-roll send is slow!
        sbPcm.Writer.TryWrite(loud40);
        sbPcm.Writer.TryWrite(loud40);
        for (int i = 0; i < 25; i++) { sbPcm.Writer.TryWrite(silence40); await Task.Delay(5); }
        await Task.Delay(250);
        sbPcm.Writer.Complete();
        await sbClient.StopAsync();
        try { await sbRun.WaitAsync(TimeSpan.FromSeconds(2)); } catch { }
        check(sbSockets == 1 && sbCommits == 0 && sbDiscards.Any(d => d.Reason == SpeechDiscardReason.ShortBurst),
            "v1.29 PR#120 R4 P1#2: ShortBurst during pre-roll on healthy socket never closes socket or resurrects discarded utterance");
    }

    private sealed class HealthySlowPreRollSocket(Action onCommit) : IVoiceSocketAdapter
    {
        private readonly System.Threading.Channels.Channel<string?> _inbound =
            System.Threading.Channels.Channel.CreateUnbounded<string?>();
        private volatile System.Net.WebSockets.WebSocketState _state = System.Net.WebSockets.WebSocketState.None;
        public System.Net.WebSockets.WebSocketState State => _state;

        public Task ConnectAsync(Uri uri, IReadOnlyDictionary<string, string>? headers, CancellationToken ct)
        {
            _state = System.Net.WebSockets.WebSocketState.Open;
            _inbound.Writer.TryWrite("""{"type":"session.created","session":{"id":"s1"}}""");
            return Task.CompletedTask;
        }

        public Task SendTextAsync(string text, CancellationToken ct)
        {
            if (text.Contains("\"session.update\"", StringComparison.Ordinal))
            {
                string modelJson = System.Text.Json.JsonSerializer.Serialize(AzureConnection.SpeechModel);
                _inbound.Writer.TryWrite(
                    $"{{\"type\":\"session.updated\",\"session\":{{\"type\":\"transcription\",\"audio\":{{\"input\":{{\"format\":{{\"type\":\"audio/pcm\",\"rate\":24000}},\"transcription\":{{\"model\":{modelJson}}},\"turn_detection\":null}}}}}}}}");
                return Task.CompletedTask;
            }
            if (text.Contains("input_audio_buffer.append", StringComparison.Ordinal))
                return Task.Delay(120, ct); // Hold pre-roll open while ShortBurst cancels the utterance!
            if (text.Contains("input_audio_buffer.commit", StringComparison.Ordinal))
                onCommit();
            return Task.CompletedTask;
        }

        public async Task<string?> ReceiveTextAsync(CancellationToken ct) =>
            await _inbound.Reader.ReadAsync(ct).ConfigureAwait(false);

        public Task CloseAsync(System.Net.WebSockets.WebSocketCloseStatus status, string? description, CancellationToken ct)
        {
            _state = System.Net.WebSockets.WebSocketState.Closed;
            _inbound.Writer.TryComplete();
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync()
        {
            _state = System.Net.WebSockets.WebSocketState.Closed;
            _inbound.Writer.TryComplete();
            return ValueTask.CompletedTask;
        }
    }

    private sealed class PreRollRaceFakeSocket(int socketId, TaskCompletionSource<bool> secondSocketCommitted) : IVoiceSocketAdapter
    {
        private readonly System.Threading.Channels.Channel<(string? Text, bool Close)> _inbound =
            System.Threading.Channels.Channel.CreateUnbounded<(string?, bool)>();
        private volatile System.Net.WebSockets.WebSocketState _state = System.Net.WebSockets.WebSocketState.None;
        private int _appendsSeen;

        public System.Net.WebSockets.WebSocketState State => _state;

        public Task ConnectAsync(Uri uri, IReadOnlyDictionary<string, string>? headers, CancellationToken ct)
        {
            _state = System.Net.WebSockets.WebSocketState.Open;
            _inbound.Writer.TryWrite(("""{"type":"session.created","session":{"id":"s1"}}""", false));
            return Task.CompletedTask;
        }

        public Task SendTextAsync(string text, CancellationToken ct)
        {
            if (text.Contains("\"session.update\"", StringComparison.Ordinal))
            {
                string modelJson = System.Text.Json.JsonSerializer.Serialize(AzureConnection.SpeechModel);
                _inbound.Writer.TryWrite((
                    $"{{\"type\":\"session.updated\",\"session\":{{\"type\":\"transcription\",\"audio\":{{\"input\":{{\"format\":{{\"type\":\"audio/pcm\",\"rate\":24000}},\"transcription\":{{\"model\":{modelJson}}},\"turn_detection\":null}}}}}}}}",
                    false));
                return Task.CompletedTask;
            }
            if (text.Contains("input_audio_buffer.append", StringComparison.Ordinal))
            {
                int n = Interlocked.Increment(ref _appendsSeen);
                // On socket #1, allow pre-roll send to succeed, then IMMEDIATELY inject EOF close into ReceiveLoop
                // so ReceiveLoop closes socket #1 concurrently before commit!
                if (socketId == 1 && n == 1)
                {
                    _state = System.Net.WebSockets.WebSocketState.CloseReceived;
                    _inbound.Writer.TryWrite((null, true));
                    return Task.Delay(30, ct);
                }
            }
            else if (socketId >= 2 && text.Contains("input_audio_buffer.commit", StringComparison.Ordinal))
            {
                secondSocketCommitted.TrySetResult(true);
            }
            return Task.CompletedTask;
        }

        public async Task<string?> ReceiveTextAsync(CancellationToken ct)
        {
            var (text, close) = await _inbound.Reader.ReadAsync(ct).ConfigureAwait(false);
            if (close)
            {
                _state = System.Net.WebSockets.WebSocketState.Closed;
                return null;
            }
            return text;
        }

        public Task CloseAsync(System.Net.WebSockets.WebSocketCloseStatus status, string? description, CancellationToken ct)
        {
            _state = System.Net.WebSockets.WebSocketState.Closed;
            _inbound.Writer.TryComplete();
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync()
        {
            _state = System.Net.WebSockets.WebSocketState.Closed;
            _inbound.Writer.TryComplete();
            return ValueTask.CompletedTask;
        }
    }

    private sealed class GenerationScopedTestModel : IAgentModelClient
    {
        private readonly object _gate = new();
        private readonly Queue<Func<ModelTurnRequest, CancellationToken, Task<string>>> _handlers = new();
        private ulong _gen;
        private ulong _activeStreamGen;
        private CancellationTokenSource? _activeCts;
        public int IgnoredStaleCancelCount { get; private set; }

        public void EnqueueHandler(Func<ModelTurnRequest, CancellationToken, Task<string>> h) => _handlers.Enqueue(h);
        public ulong? ReserveResponseGeneration() => Interlocked.Increment(ref _gen);

        public Task<ModelTurnOutcome> StreamTurnAsync(ModelTurnRequest request, Action<string> onTextDelta, CancellationToken ct) =>
            StreamTurnAsync(request, onTextDelta, null, ct);

        public async Task<ModelTurnOutcome> StreamTurnAsync(
            ModelTurnRequest request,
            Action<string> onTextDelta,
            ulong? responseGeneration,
            CancellationToken ct)
        {
            var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
            ulong gen = responseGeneration ?? Interlocked.Increment(ref _gen);
            lock (_gate)
            {
                _activeStreamGen = gen;
                _activeCts = linked;
            }
            var handler = _handlers.Count > 0 ? _handlers.Dequeue() : static (_, _) => Task.FromResult("done\n");
            string text = await handler(request, linked.Token).ConfigureAwait(false);
            onTextDelta(text);
            return new ModelTurnOutcome(text, $"resp-{gen}", "completed", CompletedCleanly: true, ResponseGeneration: gen);
        }

        public void CancelInFlightTurn() => CancelInFlightTurn(null);

        public void CancelInFlightTurn(ulong? maxGenerationToCancel)
        {
            CancellationTokenSource? toCancel = null;
            lock (_gate)
            {
                if (maxGenerationToCancel is { } maxGen && _activeStreamGen > maxGen)
                {
                    IgnoredStaleCancelCount++;
                    return;
                }
                toCancel = _activeCts;
                _activeCts = null;
            }
            try { toCancel?.Cancel(); } catch { }
        }

        public void ResetConversation() { }
    }

    private static AgentSession CreateSession(IAgentModelClient model, IDesktopEnvironment desktop, bool guardrail = false,
        Func<double>? clock = null, bool captureOnStart = false, JevMode mode = JevMode.Active,
        ITelemetrySink? telemetry = null, bool ptt = false, IScreenArchive? archive = null, int maxSteps = 6,
        bool enableSpeculative = false, IOverlayPresenter? overlay = null, bool voiceHoldEnabled = false)
    {
        var session = new AgentSession(
            model,
            SkydiveWireProtocol.Default,
            desktop,
            overlay ?? new SteeringTestOverlay(),
            telemetry ?? new SteeringTestTelemetry(),
            archive ?? new SteeringTestArchive(),
            new SteeringTestMemory(),
            new AgentSessionOptions
            {
                EnableInterCommandPacing = false,
                EnableAutoCaptureOnTurnStart = captureOnStart || desktop.ReviewHost is not null,
                SpeculativePartialAsrEnabled = enableSpeculative,
                EnterpriseGuardrailEnabled = guardrail,
                JevMode = mode,
                PushToTalkEnabled = ptt,
                VoiceHoldEnabled = voiceHoldEnabled,
                MaxStepsPerTurn = maxSteps
            }, monotonicNowProvider: clock);
        session.ScreenAccessEnabled = true;
        session.DesktopControlEnabled = true;
        return session;
    }

    private static byte[] BuildPcm16Sine(short amplitude, int durationMs)
    {
        int samples = 24 * durationMs;
        byte[] bytes = new byte[samples * 2];
        for (int i = 0; i < samples; i++)
        {
            short s = (short)(amplitude * Math.Sin(2.0 * Math.PI * 440.0 * i / 24000.0));
            bytes[i * 2] = (byte)(s & 0xFF);
            bytes[i * 2 + 1] = (byte)((s >> 8) & 0xFF);
        }
        return bytes;
    }

    private sealed class SteeringTestModel : IAgentModelClient
    {
        private readonly Queue<Func<ModelTurnRequest, CancellationToken, Task<string>>> _handlers;
        private ulong _gen;
        public Func<ulong?, CancellationToken, Task>? AfterDelta { get; init; }
        public bool EnableSpeculative { get; init; }
        public IReadOnlyList<string> PromotedBufferedDeltas { get; init; } = ["text StaleSpec\ndone\n"];
        public bool PromotedIsCompleted { get; init; }
        public TaskCompletionSource<Guid> SpeculativeStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public List<Guid> CancelledPromotedIds { get; } = [];
        public List<Guid> AbortedPromotedIds { get; } = [];
        public Func<byte[], string?, string?, CancellationToken, Task<TerraKvWarmupOutcome>>? OnPrewarmVisualKv { get; init; }
        public Action? OnCancelVisualKv { get; init; }

        public Task<TerraKvWarmupOutcome> PrewarmVisualKvCacheAsync(
            byte[] jpegData,
            string? frameHash = null,
            string? instructions = null,
            CancellationToken ct = default,
            CancellationToken hardRevocationToken = default) =>
            OnPrewarmVisualKv is not null
                ? OnPrewarmVisualKv(jpegData, frameHash, instructions, hardRevocationToken.CanBeCanceled ? hardRevocationToken : ct)
                : Task.FromResult(TerraKvWarmupOutcome.SkippedDisabled);

        public void CancelVisualKvWarmup() => OnCancelVisualKv?.Invoke();

        public SteeringTestModel(params Func<ModelTurnRequest, CancellationToken, Task<string>>[] handlers) =>
            _handlers = new Queue<Func<ModelTurnRequest, CancellationToken, Task<string>>>(handlers);

        public ulong? ReserveResponseGeneration() => Interlocked.Increment(ref _gen);

        public bool SupportsSpeculativeResponses => EnableSpeculative;

        public Task<Guid?> StartSpeculativeResponseAsync(ModelTurnRequest request, string? utteranceId, SpeculativeAttemptState? attempt, CancellationToken ct = default)
        {
            if (!EnableSpeculative)
                return Task.FromResult<Guid?>(null);
            Guid id = Guid.NewGuid();
            attempt?.TryMarkDispatched();
            SpeculativeStarted.TrySetResult(id);
            return Task.FromResult<Guid?>(id);
        }

        public Task<SpeculativePromotionResult> PromoteSpeculativeResponseAsync(Guid id, CancellationToken ct = default) =>
            Task.FromResult(SpeculativePromotionResult.Success(new SpeculativePromotionSnapshot(
                Id: id,
                ReceivedResponseCreated: true,
                BufferedDeltas: PromotedBufferedDeltas,
                FullAssistantTextIfNoDeltas: null,
                IsCompleted: PromotedIsCompleted,
                IsIncomplete: false,
                ResponseId: "spec-resp",
                Usage: null,
                ResponseGeneration: ReserveResponseGeneration())));

        public bool TryConfirmPromotedSpeculativeAdoption(ulong responseGeneration) => true;

        public Task AbortSpeculativePromotionAsync(Guid id, ulong? responseGeneration = null)
        {
            AbortedPromotedIds.Add(id);
            return Task.CompletedTask;
        }

        public Func<Action<string>, CancellationToken, Task<string>>? OnAwaitPromoted { get; init; }

        public Task CancelPromotedSpeculativeResponseAsync(Guid id)
        {
            CancelledPromotedIds.Add(id);
            return Task.CompletedTask;
        }

        public async Task<ModelTurnOutcome> AwaitPromotedSpeculativeResponseAsync(
            Guid id,
            Action<string> onTextDelta,
            ulong? expectedGeneration,
            CancellationToken ct = default)
        {
            string text = OnAwaitPromoted is not null
                ? await OnAwaitPromoted(onTextDelta, ct).ConfigureAwait(false)
                : "done\n";
            return new ModelTurnOutcome(text, $"spec-{expectedGeneration ?? 0}", "completed", CompletedCleanly: true, ResponseGeneration: expectedGeneration);
        }

        public Task<ModelTurnOutcome> StreamTurnAsync(ModelTurnRequest request, Action<string> onTextDelta, CancellationToken ct) =>
            StreamTurnAsync(request, onTextDelta, null, ct);

        public async Task<ModelTurnOutcome> StreamTurnAsync(
            ModelTurnRequest request,
            Action<string> onTextDelta,
            ulong? responseGeneration,
            CancellationToken ct)
        {
            var handler = _handlers.Count > 0
                ? _handlers.Dequeue()
                : static (_, _) => Task.FromResult("done\n");
            string text = await handler(request, ct).ConfigureAwait(false);
            onTextDelta(text);
            if (AfterDelta is not null)
                await AfterDelta(responseGeneration, ct);
            return new ModelTurnOutcome(text, $"resp-{responseGeneration ?? 0}", "completed", CompletedCleanly: true, ResponseGeneration: responseGeneration);
        }

        public void ResetConversation() { }
    }

    private sealed class SteeringTestDesktop : IDesktopEnvironment
    {
        public IActionReviewHost? ReviewHost { get; init; }
        public int Captures { get; private set; }
        public LiveFocusIdentity CurrentFocus { get; set; } = new(101, 1001, 1);
        public List<string> ExecutedTools { get; } = [];
        public Action<WireCommand>? BeforePost { get; set; }
        public Action<WireCommand>? OnExecute { get; set; }
        public bool SearchFocused { get; init; }
        public uint InputTick { get; set; } = 1;
        public uint OwnTick { get; set; }
        public bool HasExternalInput { get; set; }
        public bool? ObserverReady { get; init; }
        public bool ReportKeyboardTarget { get; init; } = true;
        public PhysicalInputGate? PhysicalInput { get; init; }
        public int HandoffCaptures { get; private set; }
        public Func<double?>? LiveFrameTime { get; init; }
        public Func<int, double?> HandoffTime { get; init; } = _ => StreamThumbnailBuffer.MonotonicNowSeconds();
        public Action? OnInspect { get; set; }
        public Action? OnCaptureScreen { get; set; }
        public Action? OnCaptureAfterInput { get; set; }
        public Action? OnWaitForEarlyExit { get; set; }
        public Action? OnReleaseAllHeldInputs { get; set; }
        public StreamThumbnailSample? StreamThumbSample { get; set; }
        public int MotionSamples;
        public Action<int>? OnSampleMotionThumbnail { get; set; }
        public Func<CancellationToken, ValueTask<StreamThumbnailSample?>>? CustomSampleMotionThumbnail { get; set; }
        public Func<int, CancellationToken, Task<(CapturedFrame Frame, bool Changed, bool Settled)>>? CustomWaitForEarlyExit { get; set; }
        public Func<CancellationToken, Task<CapturedFrame>>? CustomCaptureScreen { get; set; }
        public Func<CancellationToken, Task<CapturedFrame>>? CustomCaptureFreshVerification { get; set; }
        public IReadOnlyList<StreamThumbnailSample> RecentThumbSamples { get; set; } = [];
        public bool PendingOverlayPublish { get; set; }
        public long DesktopRev { get; set; } = 1;
        public int FreshVerifyCaptures;
        public long FocusGen { get; set; }
        public long FocusGeneration => FocusGen;
        public Func<(bool Active, SearchLauncherWindowSnapshot? Snapshot)>? CustomSearchSnapshot { get; set; }
        public List<nint> FocusedKeyTargets { get; } = [];
        public Func<WireCommand, nint, ToolExecutionResult>? OnExecuteFocusedKey { get; set; }
        public bool SupportsLiveStream { get; set; }
        public bool SupportsLiveStreamThumbnails => SupportsLiveStream;
        public StreamThumbnailSample? GetLatestStreamThumbnail() => StreamThumbSample;
        public IReadOnlyList<StreamThumbnailSample> GetRecentStreamThumbnails(nint? targetDisplayHandle = null, double maxAgeSeconds = 0.6) =>
            RecentThumbSamples;
        public bool HasPendingOverlayPublish => PendingOverlayPublish;
        public long CaptureDesktopRevision => DesktopRev;
        public Task<CapturedFrame> CaptureFreshVerificationFrameAsync(CancellationToken ct)
        {
            Interlocked.Increment(ref FreshVerifyCaptures);
            if (CustomCaptureFreshVerification is not null)
                return CustomCaptureFreshVerification(ct);
            return CaptureScreenAsync(highDetail: false, roiOnFullImage: null, ct);
        }
        public ValueTask<StreamThumbnailSample?> SampleMotionThumbnailAsync(CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            int n = Interlocked.Increment(ref MotionSamples);
            OnSampleMotionThumbnail?.Invoke(n);
            if (CustomSampleMotionThumbnail is not null)
                return CustomSampleMotionThumbnail(ct);
            return ValueTask.FromResult(StreamThumbSample);
        }
        public bool? TryStartInputObservation(long turnEpoch) => PhysicalInput is not null ? true : ObserverReady;
        public string ActiveAppName => "TestApp";
        public string ActiveWindowTitle => "TestWin";
        public int ActiveExternalProcessId => CurrentFocus.ProcessId;
        public nint ActiveExternalWindowHandle => CurrentFocus.WindowHandle;
        public nint ActiveDisplayHandle => CurrentFocus.DisplayHandle;
        public volatile string[] Held = [];
        public IReadOnlyList<string> HeldInputs => Held;
        public bool TryCaptureLiveFocus(out LiveFocusIdentity focus) { focus = CurrentFocus with { KeyboardControl = null }; return focus.IsValid; }
        public bool TryCaptureKeyboardFocus(out LiveFocusIdentity focus) { focus = CurrentFocus; return focus.IsValid; }
        public uint GetLastInputTick() => InputTick;
        public bool TryConsumeOwnUiInputTick(uint tick)
        {
            if (tick != OwnTick) return false;
            OwnTick = 0;
            return true;
        }
        public (bool Active, SearchLauncherWindowSnapshot? Snapshot) CaptureSearchLauncherSnapshot() =>
            CustomSearchSnapshot is not null
                ? CustomSearchSnapshot()
                : SearchFocused
                    ? (true, SearchLauncherWindowSnapshot.Empty with { QueryFocus = new(CurrentFocus.WindowHandle) })
                    : (false, null);

        public Task<ToolExecutionResult> ExecuteFocusedTargetKeyAsync(
            WireCommand command,
            nint expectedTargetHwnd,
            CapturedFrame activeFrame,
            DesktopPixel? anchoredPixel,
            (double X, double Y)? anchoredImagePoint,
            CancellationToken ct)
        {
            FocusedKeyTargets.Add(expectedTargetHwnd);
            if (OnExecuteFocusedKey is not null)
                return Task.FromResult(OnExecuteFocusedKey(command, expectedTargetHwnd));
            return ExecuteDesktopActionAsync(command, activeFrame, anchoredPixel, anchoredImagePoint, ct);
        }
        public Task<bool> RestoreExternalFocusAsync(CancellationToken ct) => Task.FromResult(true);

        private static CapturedFrame MakeFrame() => new(
            1, DateTimeOffset.UtcNow, [0xFF, 0xD8, 0xFF, 0xD9], 1000, 500,
            new PixelRect(0, 0, 1000, 500), 1, 1001, "TestApp", "TestWin");

        public Task<CapturedFrame> CaptureScreenAsync(bool highDetail, PixelRect? roiOnFullImage, CancellationToken ct)
        {
            Captures++;
            OnCaptureScreen?.Invoke();
            if (CustomCaptureScreen is not null)
                return CustomCaptureScreen(ct);
            return Task.FromResult(MakeFrame() with { CapturedAtMonotonic = LiveFrameTime?.Invoke() });
        }

        public Task<CapturedFrame> CaptureAfterInputAsync(CancellationToken ct)
        {
            int n = ++HandoffCaptures;
            OnCaptureAfterInput?.Invoke();
            return Task.FromResult(MakeFrame() with { CapturedAtMonotonic = HandoffTime(n), Jpeg = [0xff, 0xd8, (byte)n, 0xff, 0xd9] });
        }

        public Task<(CapturedFrame Frame, bool Changed, bool Settled)> WaitForEarlyExitAsync(CapturedFrame baseline, int waitMs, CancellationToken ct)
        {
            OnWaitForEarlyExit?.Invoke();
            if (CustomWaitForEarlyExit is not null)
                return CustomWaitForEarlyExit(waitMs, ct);
            return Task.FromResult((MakeFrame(), true, true));
        }

        public Task<string> InspectFocusedUiAsync(CancellationToken ct)
        {
            OnInspect?.Invoke();
            return Task.FromResult(string.Empty);
        }

        public Task<(CapturedFrame Frame, bool Changed, bool Settled)> WaitForSettleAsync(CapturedFrame baseline, int maxWaitMs, CancellationToken ct) =>
            Task.FromResult((MakeFrame(), true, true));

        public Task<ToolExecutionResult> ExecuteDesktopActionAsync(
            WireCommand command, CapturedFrame activeFrame, DesktopPixel? anchoredPixel, (double X, double Y)? anchoredImagePoint, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            bool commit = VoiceCommitRisk.RequiresBarrier(command.Action, HeldInputs, ActiveAppName);
            BeforePost?.Invoke(command);
            ExecutionPermit.Post(commit, () =>
            {
                ExecutedTools.Add(command.ToolName);
                OnExecute?.Invoke(command);
            });
            return Task.FromResult(ToolExecutionResult.Success("{\"ok\":true}", visualChange: true, mutatesDesktop: true) with
            {
                KeyboardTarget = ReportKeyboardTarget && command.Action is ClickAction or FocusWindowAction ? CurrentFocus : null
            });
        }

        public Task<int> ReleaseAllHeldInputsAsync()
        {
            OnReleaseAllHeldInputs?.Invoke();
            int count = Held.Length;
            Held = [];
            return Task.FromResult(count);
        }
        public Task<IReadOnlyList<WindowDescriptor>> ListWindowsAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<WindowDescriptor>>([]);
    }

    private sealed class SteeringTestOverlay : IOverlayPresenter
    {
        public Func<WireCommand, CancellationToken, Task>? OnApplyOverlay { get; init; }
        public async Task<ToolExecutionResult> ApplyOverlayAsync(WireCommand command, CapturedFrame? activeFrame, CancellationToken ct)
        {
            if (OnApplyOverlay is not null)
                await OnApplyOverlay(command, ct).ConfigureAwait(false);
            return ToolExecutionResult.Success("{\"ok\":true}");
        }
        public Task ShowAgentCursorAsync(DesktopPixel pixel, bool clickPulse, CancellationToken ct) => Task.CompletedTask;
        public Task HideAgentCursorAsync(CancellationToken ct) => Task.CompletedTask;
        public string DescribeVisibleOverlays() => "none";
    }

    private sealed class SteeringTestTelemetry : ITelemetrySink
    {
        private int _u;
        public string? TelemetryDirectory => null;
        public IReadOnlyDictionary<string, object?>? LastDecision { get; private set; }
        public Action<string, IReadOnlyDictionary<string, object?>?>? OnEvent { get; set; }
        public void RecordEvent(string eventType, int turn, IReadOnlyDictionary<string, object?>? fields = null)
        {
            if (eventType == "voice.jev_decision")
                LastDecision = fields;
            OnEvent?.Invoke(eventType, fields);
        }
        public Action<int, string>? OnSaveFrame { get; set; }
        public string? SaveFrame(int turn, int step, string tag, byte[] jpeg)
        {
            OnSaveFrame?.Invoke(step, tag);
            return null;
        }
        public string? GenerateHtmlReport() => null;
        public string AllocateUtteranceId() => $"u{Interlocked.Increment(ref _u):000}";
    }

    private sealed class SteeringTestArchive : IScreenArchive
    {
        private int _seq;
        public int RecordedCount => Volatile.Read(ref _seq);
        public IReadOnlyList<FrameAttachment> RecallResult { get; set; } = [];
        public int RecordFrame(byte[] jpeg, int width, int height, string app, string windowTitle, string action, string hint) => Interlocked.Increment(ref _seq);
        public IReadOnlyList<ArchivedFrameInfo> QueryList(string? filter = null) => [];
        public IReadOnlyList<FrameAttachment> RecallFrames(RecallScreenAction query) => RecallResult;
    }

    private sealed class SteeringTestMemory : IMemoryStore
    {
        public string ReadMemory(string? fileName = null) => string.Empty;
        public string PatchMemory(string fileName, string content, string mode) => string.Empty;
    }
}
