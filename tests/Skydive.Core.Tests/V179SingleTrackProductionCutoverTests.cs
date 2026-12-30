using System.Collections.Concurrent;

namespace Skydive.Core.Tests;

internal static class V179SingleTrackProductionCutoverTests
{
    private static readonly SpeechUtteranceMetrics Near = new(0.05, 0.03, 400, 20);

    public static async Task RunAsync(Action<bool, string> check)
    {
        await TestLivePartialTier2IsolationAndIrreversibleActionGateAsync(check).ConfigureAwait(false);
        await TestInFlightRunNonPreemptiveAndPicturelessFailClosedAsync(check).ConfigureAwait(false);
        await TestPartialRedirectLocalCancelAndRetainedLedgerAsync(check).ConfigureAwait(false);
        await TestPostStopRevisionEmptyFinalOwnershipAndDoubleEscapeAsync(check).ConfigureAwait(false);
        await TestPostAwaitBystanderDowngradeAnonymousStopAndCompletedAnchorAsync(check).ConfigureAwait(false);
        await TestRound1P0AndP1HardeningRegressionsAsync(check).ConfigureAwait(false);
    }

    private static async Task TestLivePartialTier2IsolationAndIrreversibleActionGateAsync(Action<bool, string> check)
    {
        // 1. LivePartialTier2Header goes ONLY into Tier-2 UserText (NEVER Tier-1 Instructions!),
        //    and #184 unconfirmed partial gate blocks Return / embedded \n / Delete / Ctrl+Enter
        //    in non-address-bar apps, while allowing verified Edge address bar Enter!
        var observedRequests = new ConcurrentQueue<ModelTurnRequest>();
        var executedTools = new ConcurrentQueue<string>();
        var partialDone = new TaskCompletionSource<AgentTurnReport>(TaskCreationOptions.RunContinuationsAsynchronously);
        var desktop = new ConfigurableDesktop(executedTools)
        {
            AppName = "Teams",
            WindowTitle = "Chat with Alice",
            FocusedUiSummary = "Edit \"Message compose box\""
        };
        int call = 0;
        var model = new ScriptedModel(req =>
        {
            observedRequests.Enqueue(req);
            int c = Interlocked.Increment(ref call);
            if (c == 1)
                return Task.FromResult("press return\ntext \"hello\\nworld\"\nhotkey ctrl+enter\npress delete\ndone\n");
            return Task.FromResult("say \"Deferred until confirmed\"\ndone\n");
        });

        using var session = CreateSession(model, desktop);
        var voiceCompletedEvents = new ConcurrentQueue<AgentTurnReport>();
        session.VoiceTurnCompleted += rep =>
        {
            voiceCompletedEvents.Enqueue(rep);
            partialDone.TrySetResult(rep);
        };
        session.VoiceRouterOverrideForTesting = (inp, _, _) => Task.FromResult(
            new VoiceRouterVerdict(
                inp.State == VoiceRouterState.Idle ? SemanticVoiceRouteDecision.Run : SemanticVoiceRouteDecision.Wait,
                new Dictionary<SemanticVoiceRouteDecision, double>(),
                0.0));

        session.OnVoiceSessionStarted();
        session.OnVoiceSpeechStarted("u-p1");
        session.OnVoicePartialTranscript("发消息给 Alice", "u-p1", Near, identityVerified: true);

        AgentTurnReport partialRep = await partialDone.Task.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
        // Confirmed text turn for byte-identical Tier-1 comparison (MUST NOT fire VoiceTurnCompleted!)
        AgentTurnReport textRep = await session.SubmitTurnAsync("你好", fromVoice: false).ConfigureAwait(false);

        ModelTurnRequest[] reqs = observedRequests.ToArray();
        bool hasTier2PartialHeader = reqs.Length >= 1 &&
                                     reqs[0].UserText.Contains(SingleTrackVoiceCoordinator.LivePartialTier2Header, StringComparison.Ordinal);
        bool tier1ByteIdentical = reqs.Length >= 2 &&
                                  !reqs[0].Instructions.Contains(SingleTrackVoiceCoordinator.LivePartialTier2Header, StringComparison.Ordinal) &&
                                  string.Equals(reqs[0].Instructions, reqs[^1].Instructions, StringComparison.Ordinal);
        bool allIrreversibleBlocked = executedTools.IsEmpty;
        bool voiceEventFiredOnceOnlyForVoice = voiceCompletedEvents.Count == 1 &&
                                               voiceCompletedEvents.TryPeek(out var ev) &&
                                               ev.TurnId == partialRep.TurnId &&
                                               textRep.Completed;

        // Browser address-bar exemption vs browser webmail / deceptive window-title rejection (P0 #4):
        var enterCmd = new WireCommand(0, "press return", "press", new PressKeysAction("return", 1));
        var holdEnterCmd = new WireCommand(0, "hold return", "hold", new HoldAction("return"));
        var altSendCmd = new WireCommand(0, "hotkey alt+s", "hotkey", new HotkeyAction("alt+s"));
        var edgeFrame = new CapturedFrame(1, DateTimeOffset.UtcNow, [0xFF, 0xD8, 0xFF, 0xD9], 1000, 1000, new PixelRect(0, 0, 1000, 1000), 1, 1, "msedge", "New Tab - Microsoft Edge", true);
        bool urlBarAllowed = !session.IsBlockedForUnconfirmedPartialTurn(
            enterCmd, edgeFrame, "App: msedge | Window: New Tab - Microsoft Edge\nFocused: Edit \"Address and search bar\" @(120,42,800x32)", out _);
        bool webmailBlocked = session.IsBlockedForUnconfirmedPartialTurn(
            enterCmd, edgeFrame, "App: msedge | Window: Outlook\nFocused: Document \"Compose email body\"", out _);
        bool deceptiveTitleBlocked = session.IsBlockedForUnconfirmedPartialTurn(
            enterCmd, edgeFrame, "App: msedge | Window: Address book - Webmail\nFocused: Edit \"Message compose box\"\nControls: Edit \"Address\"", out _);
        bool holdReturnBlocked = session.IsBlockedForUnconfirmedPartialTurn(
            holdEnterCmd, edgeFrame, "App: Teams | Window: Chat\nFocused: Edit \"Message compose box\"", out _);
        bool altSendBlocked = session.IsBlockedForUnconfirmedPartialTurn(
            altSendCmd, edgeFrame, "App: Outlook | Window: Compose\nFocused: Edit \"Body\"", out _);
        var fwdDelCmd = new WireCommand(0, "press forwarddelete", "press", new PressKeysAction("forwarddelete", 1));
        var holdFwdDelCmd = new WireCommand(0, "hold forwarddelete", "hold", new HoldAction("forwarddelete"));
        var optSendCmd = new WireCommand(0, "hotkey opt+s", "hotkey", new HotkeyAction("opt+s"));
        bool forwardDeleteBlocked = session.IsBlockedForUnconfirmedPartialTurn(fwdDelCmd, edgeFrame, null, out _) &&
                                    session.IsBlockedForUnconfirmedPartialTurn(holdFwdDelCmd, edgeFrame, null, out _) &&
                                    session.IsBlockedForUnconfirmedPartialTurn(optSendCmd, edgeFrame, null, out _);

        check(hasTier2PartialHeader &&
              tier1ByteIdentical &&
              allIrreversibleBlocked &&
              voiceEventFiredOnceOnlyForVoice &&
              urlBarAllowed &&
              webmailBlocked &&
              deceptiveTitleBlocked &&
              holdReturnBlocked &&
              altSendBlocked &&
              forwardDeleteBlocked,
            $"v1.79 #184/#185/#190: Tier2={hasTier2PartialHeader}/{tier1ByteIdentical}, blocked={allIrreversibleBlocked}, urlBar={urlBarAllowed}, webmail={webmailBlocked}, deceptiveTitle={deceptiveTitleBlocked}, holdReturn={holdReturnBlocked}, altS={altSendBlocked}, fwdDel={forwardDeleteBlocked}");
    }

    private static async Task TestInFlightRunNonPreemptiveAndPicturelessFailClosedAsync(Action<bool, string> check)
    {
        // 1. In-flight ordinary non-brake Final in Off/Shadow mode does NOT cancel SSE, marks plan dirty,
        //    and drains via single_track_drain with a fresh screenshot!
        var step1Entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseStep1 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bool step1Cancelled = false;
        var prompts = new ConcurrentQueue<string>();
        int call = 0;
        var model = new ScriptedModel(async (req, ct) =>
        {
            prompts.Enqueue(req.UserText);
            int c = Interlocked.Increment(ref call);
            if (c == 1)
            {
                step1Entered.TrySetResult();
                try { await releaseStep1.Task.WaitAsync(ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { step1Cancelled = true; throw; }
                return "say \"First step done\"\ndone\n";
            }
            return "say \"Updated goal done\"\ndone\n";
        });
        var telemetry = new RecordingTelemetry();
        var desktop = new ConfigurableDesktop(new ConcurrentQueue<string>());
        using var session = CreateSession(model, desktop, telemetry);
        session.OnVoiceSessionStarted();

        session.OnVoiceSpeechStarted("u-r1");
        Task<AgentTurnReport?> t1 = session.HandleVoiceFinalTranscriptAsync("打开浏览器", Near, "u-r1");
        await step1Entered.Task.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);

        // Ordinary non-brake follow-up while Turn 1 is streaming -> MUST NOT cancel Turn 1 SSE!
        session.OnVoiceSpeechStarted("u-r2");
        AgentTurnReport? followRes = await session.HandleVoiceFinalTranscriptAsync("再搜索天气", Near, "u-r2").ConfigureAwait(false);
        bool dirtyBeforeRelease = session.VoiceCoordinatorForTesting.IsPlanDirty;
        releaseStep1.TrySetResult();
        AgentTurnReport? r1 = await t1.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
        bool drainTriggered = telemetry.Events.Any(e =>
            e.Name == "continuation.input" &&
            e.Properties is not null &&
            Equals(e.Properties.GetValueOrDefault("trigger"), "single_track_drain"));
        bool clearedDirtyAfterCommit = !session.VoiceCoordinatorForTesting.IsPlanDirty;
        string[] sentPrompts = prompts.ToArray();
        bool secondGotUpdatedGoal = sentPrompts.Length == 2 &&
                                    sentPrompts[1].Contains("[Updated goal]", StringComparison.Ordinal) &&
                                    sentPrompts[1].Contains("再搜索天气", StringComparison.Ordinal);

        check(!step1Cancelled &&
              followRes is null &&
              dirtyBeforeRelease &&
              r1 is { Completed: true } &&
              drainTriggered &&
              clearedDirtyAfterCommit &&
              secondGotUpdatedGoal,
            $"v1.79 #183/#190: in-flight .run preserves SSE (cancelled={step1Cancelled}), triggers single_track_drain ({drainTriggered}), and clears dirty only on commit ({clearedDirtyAfterCommit})");

        // 2. Pictureless fail-closed negative control: if fresh capture fails during single_track_drain,
        //    session fails closed (stopReason == "capture_failed", 0 pictureless LLM calls!)
        var stepEntered2 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseStep2 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int modelCalls2 = 0;
        var model2 = new ScriptedModel(async (_, ct) =>
        {
            if (Interlocked.Increment(ref modelCalls2) == 1)
            {
                stepEntered2.TrySetResult();
                await releaseStep2.Task.WaitAsync(ct).ConfigureAwait(false);
                return "say \"First\"\ndone\n";
            }
            return "say \"Should never run pictureless\"\ndone\n";
        });
        var failingDesktop = new ConfigurableDesktop(new ConcurrentQueue<string>());
        using var session2 = CreateSession(model2, failingDesktop);
        session2.OnVoiceSessionStarted();
        session2.OnVoiceSpeechStarted("u-pf1");
        Task<AgentTurnReport?> pfTask = session2.HandleVoiceFinalTranscriptAsync("打开设置", Near, "u-pf1");
        await stepEntered2.Task.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
        session2.OnVoiceSpeechStarted("u-pf2");
        _ = await session2.HandleVoiceFinalTranscriptAsync("再开蓝牙", Near, "u-pf2").ConfigureAwait(false);
        failingDesktop.FailNextCapture = true;
        releaseStep2.TrySetResult();
        AgentTurnReport? pfRep = await pfTask.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);

        check(pfRep is { Completed: false, StopReason: "capture_failed" } &&
              Volatile.Read(ref modelCalls2) == 1,
            $"v1.79 P0: hasGoalUpdate fails closed when fresh capture fails (stop={pfRep?.StopReason}, calls={modelCalls2})");
    }

    private static async Task TestPartialRedirectLocalCancelAndRetainedLedgerAsync(Action<bool, string> check)
    {
        // Active-mode partial returning .redirect -> 0ms local cancel (0 extra LLM calls!), retains 4-state ledger,
        // and subsequent confirmed Final receives [EffectLedger] cleanly!
        var clickEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseClick = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var prompts = new ConcurrentQueue<string>();
        int modelCalls = 0;
        var desktop = new ConfigurableDesktop(new ConcurrentQueue<string>())
        {
            OnClickEntered = clickEntered,
            ReleaseClick = releaseClick
        };
        var model = new ScriptedModel(req =>
        {
            prompts.Enqueue(req.UserText);
            return Task.FromResult(Interlocked.Increment(ref modelCalls) == 1
                ? "move 100,200\nclick\npress return\ndone\n"
                : "say \"Replaced cleanly\"\ndone\n");
        });

        using var session = CreateSession(model, desktop);
        session.VoiceRouterOverrideForTesting = (inp, _, _) => Task.FromResult(
            new VoiceRouterVerdict(
                inp.State == VoiceRouterState.Running && !inp.SpeechConfirmed
                    ? SemanticVoiceRouteDecision.Redirect
                    : SemanticVoiceRouteDecision.Run,
                new Dictionary<SemanticVoiceRouteDecision, double>(),
                0.0));
        session.OnVoiceSessionStarted();

        Task<AgentTurnReport> turn1 = session.SubmitTurnAsync("Draft mail", fromVoice: false);
        await clickEntered.Task.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);

        session.OnVoiceSpeechStarted("u-pred");
        session.OnVoicePartialTranscript("不对，打开", "u-pred", Near, identityVerified: true);
        await session.VoiceCoordinatorForTesting.WhenIdle.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
        releaseClick.TrySetResult();
        AgentTurnReport r1 = await turn1.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
        int callsAfterPartialRedirect = Volatile.Read(ref modelCalls);

        AgentTurnReport? r2 = await session.HandleVoiceFinalTranscriptAsync("不对，打开计算器", Near, "u-pred").ConfigureAwait(false);
        string[] sent = prompts.ToArray();
        bool r2GotLedger = sent.Length == 2 &&
                           sent[1].Contains("[EffectLedger]", StringComparison.Ordinal) &&
                           sent[1].Contains("click left", StringComparison.Ordinal);

        check(r1.Interrupted &&
              callsAfterPartialRedirect == 1 &&
              r2 is { Completed: true } &&
              r2GotLedger,
            $"v1.79 P0: partial .redirect does 0ms local cancel (0 LLM calls={callsAfterPartialRedirect == 1}) and retains 4-state [EffectLedger] ({r2GotLedger})");
    }

    private static async Task TestPostStopRevisionEmptyFinalOwnershipAndDoubleEscapeAsync(Action<bool, string> check)
    {
        // 1. Post-speechStopped partial revision (`Alice -> speechStopped -> Bob`) bumps FeedRevision without premature dispatch!
        var model = new ScriptedModel(_ => Task.FromResult("say \"OK\"\ndone\n"));
        using var session = CreateSession(model, new ConfigurableDesktop(new ConcurrentQueue<string>()));
        session.VoiceRouterOverrideForTesting = (_, _, _) => Task.FromResult(
            new VoiceRouterVerdict(SemanticVoiceRouteDecision.Wait, new Dictionary<SemanticVoiceRouteDecision, double>(), 0.0));
        session.OnVoiceSessionStarted();
        session.OnVoiceSpeechStarted("u-rev");
        session.OnVoicePartialTranscript("发给 Alice", "u-rev", Near, identityVerified: true);
        await session.VoiceCoordinatorForTesting.WhenIdle.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
        ulong revBeforeStop = session.VoiceCoordinatorForTesting.FeedRevision;
        session.OnVoiceSpeechStopped(Near, "u-rev", "发给 Alice");
        session.OnVoicePartialTranscript("发给 Bob", "u-rev", Near, identityVerified: true);
        bool postStopRevised = session.VoiceCoordinatorForTesting.FeedRevision > revBeforeStop &&
                               session.VoiceCoordinatorForTesting.PendingFeedText.Contains("Bob", StringComparison.Ordinal) &&
                               !session.HasActiveTurn;

        // 2. Strict Empty-Final ownership: stranger empty Final does NOT cancel owner's unconfirmed turn,
        //    whereas owner's empty Final DOES cancel the unconfirmed turn!
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var blockModel = new ScriptedModel(async (_, ct) =>
        {
            entered.TrySetResult();
            await release.Task.WaitAsync(ct).ConfigureAwait(false);
            return "say \"OK\"\ndone\n";
        });
        using var empSession = CreateSession(blockModel, new ConfigurableDesktop(new ConcurrentQueue<string>()));
        empSession.VoiceRouterOverrideForTesting = (inp, _, _) => Task.FromResult(
            new VoiceRouterVerdict(
                inp.State == VoiceRouterState.Idle ? SemanticVoiceRouteDecision.Run : SemanticVoiceRouteDecision.Wait,
                new Dictionary<SemanticVoiceRouteDecision, double>(),
                0.0));
        empSession.OnVoiceSessionStarted();
        empSession.OnVoiceSpeechStarted("u-owner");
        empSession.OnVoicePartialTranscript("打开画图", "u-owner", Near, identityVerified: true);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);

        // Stranger empty Final MUST NOT cancel u-owner's unconfirmed turn!
        _ = await empSession.HandleVoiceFinalTranscriptAsync("", Near, "u-stranger").ConfigureAwait(false);
        bool survivedStrangerEmpty = empSession.HasActiveTurn;

        // Owner's own empty Final MUST cancel u-owner's unconfirmed turn!
        _ = await empSession.HandleVoiceFinalTranscriptAsync("", Near, "u-owner").ConfigureAwait(false);
        bool cancelledByOwnerEmpty = !empSession.HasActiveTurn;
        release.TrySetResult();

        // 3. Double-Escape retires ALL feed + plan UIDs so late Final can NEVER resurrect!
        int deModelCalls = 0;
        var deEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var deRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var deModel = new ScriptedModel(async (_, ct) =>
        {
            Interlocked.Increment(ref deModelCalls);
            deEntered.TrySetResult();
            await deRelease.Task.WaitAsync(ct).ConfigureAwait(false);
            return "say \"OK\"\ndone\n";
        });
        using var deSession = CreateSession(deModel, new ConfigurableDesktop(new ConcurrentQueue<string>()));
        deSession.VoiceRouterOverrideForTesting = (inp, _, _) => Task.FromResult(
            new VoiceRouterVerdict(
                inp.State == VoiceRouterState.Idle ? SemanticVoiceRouteDecision.Run : SemanticVoiceRouteDecision.Wait,
                new Dictionary<SemanticVoiceRouteDecision, double>(),
                0.0));
        deSession.OnVoiceSessionStarted();
        deSession.OnVoiceSpeechStarted("u-de-initial");
        deSession.OnVoicePartialTranscript("打开计算器", "u-de-initial", Near, identityVerified: true);
        await deEntered.Task.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);

        var tok = deSession.BeginEmergencyInterruptSynchronously("double_escape");
        await deSession.CompleteEmergencyInterruptAsync(tok, "double_escape").ConfigureAwait(false);
        deRelease.TrySetResult();

        // Late Final for u-de-initial MUST NOT resurrect!
        AgentTurnReport? resurrected = await deSession.HandleVoiceFinalTranscriptAsync("打开计算器", Near, "u-de-initial").ConfigureAwait(false);
        bool doubleEscapeNoResurrect = tok.HadActiveWork && resurrected is null && Volatile.Read(ref deModelCalls) == 1;

        check(postStopRevised &&
              survivedStrangerEmpty &&
              cancelledByOwnerEmpty &&
              doubleEscapeNoResurrect,
            $"v1.79 P0/P1: post-stop revision ({postStopRevised}), strict empty-Final ownership ({survivedStrangerEmpty}/{cancelledByOwnerEmpty}), Double-Escape non-resurrection ({doubleEscapeNoResurrect})");
    }

    private static async Task TestPostAwaitBystanderDowngradeAnonymousStopAndCompletedAnchorAsync(Action<bool, string> check)
    {
        // 1. Post-await bystander downgrade: UID starts as Owner, flips to Other during async router await ->
        //    verdict downgraded to Ambient and 0 turns execute!
        var routeEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseRoute = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int executedRuns = 0;
        var fakeHost = new SimpleFakeHost { SpeakerAdmissionActive = true };
        fakeHost.Speakers["u-flip"] = LiveSpeakerHint.Owner;

        using var flipCoord = new SingleTrackVoiceCoordinator(
            fakeHost,
            async (_, _, ct) =>
            {
                routeEntered.TrySetResult();
                await releaseRoute.Task.WaitAsync(ct).ConfigureAwait(false);
                return new VoiceRouterVerdict(SemanticVoiceRouteDecision.Run, new Dictionary<SemanticVoiceRouteDecision, double>(), 2.0);
            });
        fakeHost.OnRun = () => Interlocked.Increment(ref executedRuns);

        flipCoord.IngestFinal("打开设置", "u-flip");
        await routeEntered.Task.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
        fakeHost.Speakers["u-flip"] = LiveSpeakerHint.Other; // Bystander reclassified mid-await!
        releaseRoute.TrySetResult();
        await flipCoord.WhenIdle.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
        bool bystanderBlocked = Volatile.Read(ref executedRuns) == 0 && flipCoord.AmbientBuffer.ActiveCount() == 1;

        // 2. Anonymous `.stop` SegmentKey isolation: stale anonymous Stop retires ONLY its snapshotted anonymous
        //    segment while preserving a younger anonymous utterance that arrived during await!
        var anonEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var anonRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var anonHost = new SimpleFakeHost { State = VoiceRouterState.Running, TurnEpoch = 10 };
        var anonRanGoals = new ConcurrentQueue<string>();
        anonHost.OnRunGoal = g => anonRanGoals.Enqueue(g);
        int anonCall = 0;
        using var anonCoord = new SingleTrackVoiceCoordinator(
            anonHost,
            async (_, _, ct) =>
            {
                if (Interlocked.Increment(ref anonCall) == 1)
                {
                    anonEntered.TrySetResult();
                    await anonRelease.Task.WaitAsync(ct).ConfigureAwait(false);
                    return new VoiceRouterVerdict(SemanticVoiceRouteDecision.Stop, new Dictionary<SemanticVoiceRouteDecision, double>(), 2.0);
                }
                return new VoiceRouterVerdict(SemanticVoiceRouteDecision.Run, new Dictionary<SemanticVoiceRouteDecision, double>(), 1.0);
            });
        anonCoord.IngestFinal("不需要继续做了", null);
        await anonEntered.Task.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
        anonHost.State = VoiceRouterState.Idle;
        anonCoord.IngestFinal("打开日历", null); // Younger anonymous utterance!
        anonRelease.TrySetResult();
        await anonCoord.WhenIdle.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
        bool anonYoungerPreserved = anonRanGoals.Contains("打开日历", StringComparer.Ordinal);

        // 3. Completed-anchor deduplication: identical literal trailing Final after executed partial turn is suppressed,
        //    while case revision ("open ABC" -> "open abc") runs cleanly!
        int dedupCalls = 0;
        var firstDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var dedupModel = new ScriptedModel(req =>
        {
            int c = Interlocked.Increment(ref dedupCalls);
            return Task.FromResult(c == 1 ? "move 10,10\nclick\n" : "say \"Done\"\ndone\n");
        });
        using var dedupSession = CreateSession(dedupModel, new ConfigurableDesktop(new ConcurrentQueue<string>()));
        dedupSession.VoiceTurnCompleted += _ => firstDone.TrySetResult();
        dedupSession.VoiceRouterOverrideForTesting = (inp, _, _) => Task.FromResult(
            new VoiceRouterVerdict(SemanticVoiceRouteDecision.Run, new Dictionary<SemanticVoiceRouteDecision, double>(), 0.0));
        dedupSession.OnVoiceSessionStarted();
        dedupSession.OnVoiceSpeechStarted("u-dedup");
        dedupSession.OnVoicePartialTranscript("open ABC", "u-dedup", Near, identityVerified: true);
        await firstDone.Task.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
        int callsAfterPartialTurn = Volatile.Read(ref dedupCalls);

        // Identical literal Final -> suppressed (0 extra calls)!
        AgentTurnReport? suppressedDup = await dedupSession.HandleVoiceFinalTranscriptAsync("open ABC", Near, "u-dedup").ConfigureAwait(false);
        bool identicalSuppressed = suppressedDup is null && Volatile.Read(ref dedupCalls) == callsAfterPartialTurn;

        // Same-UID case revision ("open ABC" -> "open abc") after executed partial turn MUST NOT be suppressed!
        var secondDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        dedupSession.VoiceTurnCompleted += _ => secondDone.TrySetResult();
        dedupSession.OnVoiceSpeechStarted("u-case-same");
        dedupSession.OnVoicePartialTranscript("open ABC", "u-case-same", Near, identityVerified: true);
        await secondDone.Task.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
        int callsBeforeSameUidCaseFinal = Volatile.Read(ref dedupCalls);
        AgentTurnReport? caseRevised = await dedupSession.HandleVoiceFinalTranscriptAsync("open abc", Near, "u-case-same").ConfigureAwait(false);
        bool caseRevisionExecuted = caseRevised is { Completed: true } && Volatile.Read(ref dedupCalls) > callsBeforeSameUidCaseFinal;

        check(bystanderBlocked && anonYoungerPreserved && identicalSuppressed && caseRevisionExecuted,
            $"v1.79 P0/P1: post-await bystander downgraded ({bystanderBlocked}), anonymous Stop preserves younger ({anonYoungerPreserved}), completed anchor suppresses identical ({identicalSuppressed}) and runs case revision ({caseRevisionExecuted})");
    }

    private static async Task TestRound1P0AndP1HardeningRegressionsAsync(Action<bool, string> check)
    {
        // 1. P0 #1: Muting during an unconfirmed partial turn revokes/interrupts it (never fails open!);
        //    muting during a confirmed turn leaves the confirmed turn running!
        var muteEnter = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var muteRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var muteCancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var muteTools = new ConcurrentQueue<string>();
        var muteModel = new ScriptedModel(async (_, ct) =>
        {
            muteEnter.TrySetResult();
            try { await muteRelease.Task.WaitAsync(ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { muteCancelled.TrySetResult(); throw; }
            return "press return\ndone\n";
        });
        using var muteSession = CreateSession(muteModel, new ConfigurableDesktop(muteTools));
        muteSession.VoiceRouterOverrideForTesting = (inp, _, _) => Task.FromResult(
            new VoiceRouterVerdict(
                inp.State == VoiceRouterState.Idle ? SemanticVoiceRouteDecision.Run : SemanticVoiceRouteDecision.Wait,
                new Dictionary<SemanticVoiceRouteDecision, double>(),
                0.0));
        muteSession.OnVoiceSessionStarted();
        muteSession.OnVoiceSpeechStarted("u-mute-unconf");
        muteSession.OnVoicePartialTranscript("发消息给张三", "u-mute-unconf", Near, identityVerified: true);
        await muteEnter.Task.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
        muteSession.OnVoiceMutedChanged(true);
        await muteCancelled.Task.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
        muteRelease.TrySetResult();
        bool muteCancelledUnconfirmed = !muteSession.HasActiveTurn && muteTools.IsEmpty;

        // 2. P0 #3: Revised Final ("发100" -> "发1000") while old partial step is streaming keeps #184 blocking
        //    the OLD step's `press return`, and allows `press return` ONLY once the revised dirty step runs!
        var revStep1Enter = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var revStep1Release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var revTurnDone = new TaskCompletionSource<AgentTurnReport>(TaskCreationOptions.RunContinuationsAsynchronously);
        var revTools = new ConcurrentQueue<string>();
        int revStepCount = 0;
        int pressCountWhenStep2Started = -1;
        var revModel = new ScriptedModel(async (req, ct) =>
        {
            int c = Interlocked.Increment(ref revStepCount);
            if (c == 1)
            {
                revStep1Enter.TrySetResult();
                await revStep1Release.Task.WaitAsync(ct).ConfigureAwait(false);
                return "move 100,200\nclick\npress return\ndone\n";
            }
            if (c == 2)
            {
                pressCountWhenStep2Started = revTools.Count(static t => string.Equals(t, "press", StringComparison.Ordinal));
                return "move 100,200\nclick\npress return\n";
            }
            return "say \"Sent 1000\"\ndone\n";
        });
        var revTel = new RecordingTelemetry();
        var revDesktop = new ConfigurableDesktop(revTools)
        {
            AppName = "Teams",
            WindowTitle = "Chat with Alice",
            FocusedUiSummary = "App: Teams | Window: Chat with Alice\nFocused: Edit \"Message compose box\""
        };
        using var revSession = CreateSession(revModel, revDesktop, revTel);
        revSession.VoiceTurnCompleted += rep => revTurnDone.TrySetResult(rep);
        revSession.VoiceRouterOverrideForTesting = (_, _, _) => Task.FromResult(
            new VoiceRouterVerdict(SemanticVoiceRouteDecision.Run, new Dictionary<SemanticVoiceRouteDecision, double>(), 0.0));
        revSession.OnVoiceSessionStarted();
        revSession.OnVoiceSpeechStarted("u-rev-100");
        revSession.OnVoicePartialTranscript("给 Alice 发 100", "u-rev-100", Near, identityVerified: true);
        await revStep1Enter.Task.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
        // Revised confirmed Final arrives BEFORE step 1 finishes streaming!
        _ = await revSession.HandleVoiceFinalTranscriptAsync("给 Alice 发 1000", Near, "u-rev-100").ConfigureAwait(false);
        revStep1Release.TrySetResult();
        AgentTurnReport revRep = await revTurnDone.Task.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
        // Old step's `press return` MUST be blocked by #184 (pressCountWhenStep2Started == 0),
        // and ONLY step 2 (confirmed revised goal!) executes `press` once!
        int pressExecCount = revTools.Count(static t => string.Equals(t, "press", StringComparison.Ordinal));
        bool revisedOldStepBlockedAndNewAllowed =
            revRep.Completed &&
            Volatile.Read(ref revStepCount) == 3 &&
            pressCountWhenStep2Started == 0 &&
            pressExecCount == 1 &&
            revDesktop.CaptureAfterInputCalls >= 1 &&
            string.Equals(revRep.EffectiveUserInput, "给 Alice 发 1000", StringComparison.Ordinal);
        string revDiag = $"comp={revRep.Completed},steps={revStepCount},s1Press={pressCountWhenStep2Started},totalPress={pressExecCount},caps={revDesktop.CaptureAfterInputCalls},eff='{revRep.EffectiveUserInput}'";

        // 3. P0 #2 + P1 #1 + P1 #2 + P1 #6 + P1 #8: Coordinator & Plan invariants:
        //    - Stale epoch NotifyActiveTurnCompleted does NOT clear Turn B's active plan
        //    - Empty Final with surviving Wait text does NOT wedge single-flight drain
        //    - Frozen PreflightTurnEpoch mismatch does NOT pollute Turn B's plan
        //    - AcceptingFollowUp == false defers follow-up B cleanly until NotifyActiveTurnCompleted
        //    - AcknowledgeDirtyDispatched rejects stale revision without corrupting LastDispatchedGoal
        var plan = new SingleTrackPlan();
        plan.Begin("goal 1", turnEpoch: 2, speechConfirmed: false, ["u1"]);
        plan.Complete(executedExternalOrVisual: true, hadHardRefusal: false, now: 10.0, expectedTurnEpoch: 1); // Stale epoch 1!
        bool staleEpochIgnored = plan.IsActive && !plan.SpeechConfirmed && plan.TurnEpoch == 2;
        plan.ApplyInFlightRun("goal 2", speechConfirmed: true, ["u1"]);
        bool staleAckRejected = !plan.AcknowledgeDirtyDispatched(expectedPlanRevision: plan.Revision - 1, dispatchedGoal: "stale") &&
                                plan.IsDirty &&
                                string.Equals(plan.LastDispatchedGoal, "goal 1", StringComparison.Ordinal);

        var coordHost = new SimpleFakeHost { State = VoiceRouterState.Running, TurnEpoch = 5, AcceptingFollowUp = false };
        var deferredRuns = new ConcurrentQueue<string>();
        coordHost.OnRunGoal = g => deferredRuns.Enqueue(g);
        using var coord = new SingleTrackVoiceCoordinator(
            coordHost,
            (_, _, _) => Task.FromResult(new VoiceRouterVerdict(SemanticVoiceRouteDecision.Run, new Dictionary<SemanticVoiceRouteDecision, double>(), 0.0)));
        coord.BindActiveTurnPlan("turn A", 5, speechConfirmed: true, ["u-a"]);
        // Stale Final with frozen PreflightTurnEpoch=4 MUST NOT pollute Turn 5's plan!
        _ = await coord.IngestFinalAndAwaitRouteAsync(
            "stale from turn 4", "u-stale4", new VoiceRouteTriggerContext("u-stale4", IsAuthoritativeFinal: true, PreflightTurnEpoch: 4)).ConfigureAwait(false);
        bool staleEpochNotPolluting = string.Equals(coord.ActivePlanGoal, "turn A", StringComparison.Ordinal);
        // Follow-up B while AcceptingFollowUp == false stays buffered, then drains cleanly on NotifyActiveTurnCompleted!
        coord.IngestFinal("follow up B", "u-b");
        await coord.WhenIdle.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
        bool bufferedWhileClosing = deferredRuns.IsEmpty && coord.PendingFeedText.Contains("follow up B", StringComparison.Ordinal);
        coordHost.State = VoiceRouterState.Idle;
        coordHost.AcceptingFollowUp = true;
        coord.NotifyActiveTurnCompleted(executedExternalOrVisual: true, hadHardRefusal: false, completedTurnEpoch: 5);
        await coord.WhenIdle.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
        bool drainedCleanlyAfterComplete = deferredRuns.Contains("follow up B", StringComparer.Ordinal);

        // Empty Final cancelling unconfirmed turn MUST NOT wedge subsequent drain!
        coordHost.State = VoiceRouterState.Running;
        coordHost.TurnEpoch = 6;
        coord.BindActiveTurnPlan("unconf 6", 6, speechConfirmed: false, ["u-unconf6"]);
        _ = await coord.IngestFinalAndAwaitRouteAsync(
            "", "u-unconf6", new VoiceRouteTriggerContext("u-unconf6", IsAuthoritativeFinal: true, PreflightTurnEpoch: 6)).ConfigureAwait(false);
        coordHost.State = VoiceRouterState.Idle;
        _ = await coord.IngestFinalAndAwaitRouteAsync(
            "after empty final", "u-after-empty", new VoiceRouteTriggerContext("u-after-empty", IsAuthoritativeFinal: true, PreflightTurnEpoch: 6)).ConfigureAwait(false);
        bool emptyFinalNotWedged = deferredRuns.Contains("after empty final", StringComparer.Ordinal);

        // 4. P0 #5: PTT unconfirmed partial starts turn (epoch E -> E+1), migrates held onset, accepts own Final!
        var pttEnter = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pttRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pttDone = new TaskCompletionSource<AgentTurnReport>(TaskCreationOptions.RunContinuationsAsynchronously);
        var pttModel = new ScriptedModel(async (_, ct) =>
        {
            pttEnter.TrySetResult();
            await pttRelease.Task.WaitAsync(ct).ConfigureAwait(false);
            return "say \"PTT OK\"\ndone\n";
        });
        using var pttSession = new AgentSession(
            pttModel, SkydiveWireProtocol.Default, new ConfigurableDesktop(new ConcurrentQueue<string>()),
            new StubOverlay(), NullTelemetrySink.Instance, new StubArchive(), new StubMemory(),
            new AgentSessionOptions { EnableInterCommandPacing = false, VoiceHoldEnabled = false, PushToTalkEnabled = true });
        pttSession.VoiceTurnCompleted += rep => pttDone.TrySetResult(rep);
        pttSession.VoiceRouterOverrideForTesting = (_, _, _) => Task.FromResult(
            new VoiceRouterVerdict(SemanticVoiceRouteDecision.Run, new Dictionary<SemanticVoiceRouteDecision, double>(), 0.0));
        pttSession.OnVoiceSessionStarted();
        pttSession.OnVoiceSpeechStarted("u-ptt1", pushToTalkHeld: true);
        pttSession.OnVoicePartialTranscript("打开备忘录", "u-ptt1", Near, identityVerified: true);
        await pttEnter.Task.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
        _ = await pttSession.HandleVoiceFinalTranscriptAsync("打开备忘录", Near, "u-ptt1").ConfigureAwait(false);
        bool pttConfirmedOwnFinal = pttSession.VoiceCoordinatorForTesting.IsPlanSpeechConfirmed;
        pttRelease.TrySetResult();
        _ = await pttDone.Task.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);

        // 5. P1 #3 + P1 #4: TranscriptionError retires pending partial from Feed; post-speechStopped partial "别发" still brakes!
        using var errSession = CreateSession(new ScriptedModel(_ => Task.FromResult("say \"OK\"\ndone\n")), new ConfigurableDesktop(new ConcurrentQueue<string>()));
        errSession.VoiceRouterOverrideForTesting = (_, _, _) => Task.FromResult(
            new VoiceRouterVerdict(SemanticVoiceRouteDecision.Wait, new Dictionary<SemanticVoiceRouteDecision, double>(), 0.0));
        errSession.OnVoiceSessionStarted();
        errSession.OnVoiceSpeechStarted("u-err1");
        errSession.OnVoicePartialTranscript("打开微信", "u-err1", Near, identityVerified: true);
        await errSession.VoiceCoordinatorForTesting.WhenIdle.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
        errSession.OnVoiceTranscriptionError("asr failed", "u-err1");
        bool errorRetiredFeed = string.IsNullOrEmpty(errSession.VoiceCoordinatorForTesting.PendingFeedText);

        var psEnter = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var psRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var psModel = new ScriptedModel(async (_, ct) =>
        {
            psEnter.TrySetResult();
            await psRelease.Task.WaitAsync(ct).ConfigureAwait(false);
            return "say \"Done\"\ndone\n";
        });
        using var psSession = CreateSession(psModel, new ConfigurableDesktop(new ConcurrentQueue<string>()));
        psSession.OnVoiceSessionStarted();
        Task<AgentTurnReport> psTurn = psSession.SubmitTurnAsync("发消息", fromVoice: false);
        await psEnter.Task.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
        psSession.OnVoiceSpeechStarted("u-ps-brake");
        psSession.OnVoiceSpeechStopped(Near, "u-ps-brake", "别");
        psSession.OnVoicePartialTranscript("别发", "u-ps-brake", Near, identityVerified: true);
        psRelease.TrySetResult();
        AgentTurnReport psRep = await psTurn.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
        bool postStopPartialBraked = psRep.Interrupted;

        check(muteCancelledUnconfirmed &&
              revisedOldStepBlockedAndNewAllowed &&
              staleEpochIgnored &&
              staleAckRejected &&
              staleEpochNotPolluting &&
              bufferedWhileClosing &&
              drainedCleanlyAfterComplete &&
              emptyFinalNotWedged &&
              pttConfirmedOwnFinal &&
              errorRetiredFeed &&
              postStopPartialBraked,
            $"v1.79 R1 hardening: muteUnconf={muteCancelledUnconfirmed}, revBlockOld={revisedOldStepBlockedAndNewAllowed}({revDiag}), staleEpoch={staleEpochIgnored}, staleAck={staleAckRejected}, frozenEpoch={staleEpochNotPolluting}, closingDefer={bufferedWhileClosing}/{drainedCleanlyAfterComplete}, emptyNotWedged={emptyFinalNotWedged}, pttMigrated={pttConfirmedOwnFinal}, errRetire={errorRetiredFeed}, postStopBrake={postStopPartialBraked}");

        // 6. R2 P0 #1 + P0 #2 + P1 #4:
        //    (a) Confirmed Turn A -> unconfirmed Partial B dirty step downgrades true -> false (gets Tier-2 header + #184 blocks press return!)
        //    (b) DirtyGoalSnapshot freezes SpeechConfirmed at Peek time (subsequent Final revision cannot retroactively mark old snapshot confirmed)
        //    (c) PeekDirtyGoalOrCloseFollowUp atomically blocks Running.Run even if postHost sampled AcceptingFollowUp == true!
        var r2Step1Enter = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var r2Step1Release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var r2Tools = new ConcurrentQueue<string>();
        var r2Reqs = new ConcurrentQueue<ModelTurnRequest>();
        int r2Step = 0;
        var r2Model = new ScriptedModel(async (req, ct) =>
        {
            r2Reqs.Enqueue(req);
            int c = Interlocked.Increment(ref r2Step);
            if (c == 1)
            {
                r2Step1Enter.TrySetResult();
                await r2Step1Release.Task.WaitAsync(ct).ConfigureAwait(false);
                return "say \"A done\"\ndone\n";
            }
            if (c == 2)
                return "move 100,200\nclick\npress return\ndone\n";
            return "say \"Deferred B\"\ndone\n";
        });
        var r2Desktop = new ConfigurableDesktop(r2Tools)
        {
            AppName = "Teams",
            WindowTitle = "Chat",
            FocusedUiSummary = "App: Teams | Window: Chat\nFocused: Edit \"Message compose box\""
        };
        using var r2Session = CreateSession(r2Model, r2Desktop);
        r2Session.VoiceRouterOverrideForTesting = (_, _, _) => Task.FromResult(
            new VoiceRouterVerdict(SemanticVoiceRouteDecision.Run, new Dictionary<SemanticVoiceRouteDecision, double>(), 0.0));
        r2Session.OnVoiceSessionStarted();
        // Start CONFIRMED Turn A:
        Task<AgentTurnReport> confirmedTurnA = r2Session.SubmitTurnAsync("打开 Teams", fromVoice: false);
        await r2Step1Enter.Task.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
        // Inject UNCONFIRMED Partial B during confirmed Turn A:
        r2Session.OnVoiceSpeechStarted("u-r2-unconf-b");
        r2Session.OnVoicePartialTranscript("再给老板发消息", "u-r2-unconf-b", Near, identityVerified: true);
        await r2Session.VoiceCoordinatorForTesting.WhenIdle.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
        r2Step1Release.TrySetResult();
        AgentTurnReport r2Rep = await confirmedTurnA.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
        ModelTurnRequest[] r2Sent = r2Reqs.ToArray();
        bool r2DowngradedTrueToFalse =
            r2Rep.Completed &&
            r2Sent.Length >= 2 &&
            !r2Sent[0].UserText.Contains(SingleTrackVoiceCoordinator.LivePartialTier2Header, StringComparison.Ordinal) &&
            r2Sent[1].UserText.Contains(SingleTrackVoiceCoordinator.LivePartialTier2Header, StringComparison.Ordinal) &&
            !r2Tools.Contains("press", StringComparer.Ordinal);

        // Frozen DirtyGoalSnapshot.SpeechConfirmed + VoiceGeneration + atomic PeekDirtyGoalOrCloseFollowUp:
        var snapPlan = new SingleTrackPlan();
        snapPlan.Begin("A", turnEpoch: 9, speechConfirmed: true, ["u-a"], voiceGeneration: 1);
        snapPlan.ApplyInFlightRun("B partial", speechConfirmed: false, ["u-b"], voiceGeneration: 7);
        SingleTrackPlan.DirtyGoalSnapshot? peekedB = snapPlan.PeekDirtyForDrain(9);
        snapPlan.ApplyInFlightRun("C final", speechConfirmed: true, ["u-b"], voiceGeneration: 8);
        bool frozenBitPreserved = peekedB is { SpeechConfirmed: false, VoiceGeneration: 7 } &&
                                  !snapPlan.AcknowledgeDirtyDispatched(peekedB.Value.PlanRevision, peekedB.Value.Goal, peekedB.Value.UtteranceIds);

        var atomicHost = new SimpleFakeHost { State = VoiceRouterState.Running, TurnEpoch = 11, AcceptingFollowUp = true };
        var atomicRuns = new ConcurrentQueue<string>();
        atomicHost.OnRunGoal = g => atomicRuns.Enqueue(g);
        var routerWaitEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var routerWaitRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int atomicRouteCalls = 0;
        using var atomicCoord = new SingleTrackVoiceCoordinator(
            atomicHost,
            async (_, _, ct) =>
            {
                if (Interlocked.Increment(ref atomicRouteCalls) == 1)
                {
                    routerWaitEntered.TrySetResult();
                    await routerWaitRelease.Task.WaitAsync(ct).ConfigureAwait(false);
                }
                return new VoiceRouterVerdict(SemanticVoiceRouteDecision.Run, new Dictionary<SemanticVoiceRouteDecision, double>(), 0.0);
            });
        atomicCoord.BindActiveTurnPlan("Turn 11", 11, speechConfirmed: true, ["u-11"]);
        atomicCoord.IngestFinal("late follow up", "u-12");
        await routerWaitEntered.Task.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
        // Simulate TOCTOU: host STILL reports AcceptingFollowUp=true on postHost, EXCEPT Turn 11 atomically called PeekDirtyGoalOrCloseFollowUp!
        SingleTrackPlan.DirtyGoalSnapshot? closedDirty = atomicCoord.PeekDirtyGoalOrCloseFollowUp(11, allowDirty: true);
        routerWaitRelease.TrySetResult();
        await atomicCoord.WhenIdle.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
        bool notSwallowedAfterClose = closedDirty is null &&
                                      atomicCoord.PendingFeedText.Contains("late follow up", StringComparison.Ordinal) &&
                                      atomicRuns.IsEmpty;
        atomicHost.State = VoiceRouterState.Idle;
        atomicCoord.NotifyActiveTurnCompleted(executedExternalOrVisual: true, hadHardRefusal: false, completedTurnEpoch: 11);
        await atomicCoord.WhenIdle.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
        bool reDrainedCleanly = atomicRuns.Contains("late follow up", StringComparer.Ordinal);

        check(r2DowngradedTrueToFalse && frozenBitPreserved && notSwallowedAfterClose && reDrainedCleanly,
            $"v1.79 R2 hardening: trueToFalse={r2DowngradedTrueToFalse}, frozenSnap={frozenBitPreserved}, atomicClose={notSwallowedAfterClose}/{reDrainedCleanly}");

        // 7. R3 P1 #2 + P1 #3:
        //    (a) Completed-turn Running.Run race: postHost sampled Running(epoch=15), Turn 15 calls NotifyActiveTurnCompleted(15)
        //        clearing _plan.IsActive BEFORE lock(_gate) -> B is NEVER swallowed into dead Plan 15, immediately re-routes from Idle!
        //    (b) Confirmed Turn A absorbs unconfirmed Partial B -> user mutes DURING B's SSE wait -> turn-level
        //        SpeechConfirmedForDispatchedGoal was already downgraded BEFORE SSE, so mute cancels B immediately (0 actions)!
        var r3Host = new SimpleFakeHost { State = VoiceRouterState.Running, TurnEpoch = 15, AcceptingFollowUp = true };
        var r3Runs = new ConcurrentQueue<string>();
        r3Host.OnRunGoal = g => r3Runs.Enqueue(g);
        var r3RouteEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var r3RouteRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int r3Calls = 0;
        using var r3Coord = new SingleTrackVoiceCoordinator(
            r3Host,
            async (_, _, ct) =>
            {
                if (Interlocked.Increment(ref r3Calls) == 1)
                {
                    r3RouteEntered.TrySetResult();
                    await r3RouteRelease.Task.WaitAsync(ct).ConfigureAwait(false);
                }
                return new VoiceRouterVerdict(SemanticVoiceRouteDecision.Run, new Dictionary<SemanticVoiceRouteDecision, double>(), 0.0);
            });
        r3Coord.BindActiveTurnPlan("Turn 15", 15, speechConfirmed: true, ["u-15"]);
        r3Coord.IngestFinal("surviving follow up", "u-16");
        await r3RouteEntered.Task.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
        // Turn 15 finishes & clears _plan BEFORE route 1 commits!
        r3Coord.NotifyActiveTurnCompleted(executedExternalOrVisual: true, hadHardRefusal: false, completedTurnEpoch: 15);
        r3Host.State = VoiceRouterState.Idle;
        r3RouteRelease.TrySetResult();
        await r3Coord.WhenIdle.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
        bool completedTurnRepassedCleanly = r3Runs.Contains("surviving follow up", StringComparer.Ordinal);

        var r3MuteStep1Enter = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var r3MuteStep1Release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var r3MuteStep2Enter = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var r3MuteStep2Cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var r3MuteTools = new ConcurrentQueue<string>();
        int r3MuteStep = 0;
        var r3MuteModel = new ScriptedModel(async (_, ct) =>
        {
            int c = Interlocked.Increment(ref r3MuteStep);
            if (c == 1)
            {
                r3MuteStep1Enter.TrySetResult();
                await r3MuteStep1Release.Task.WaitAsync(ct).ConfigureAwait(false);
                return "say \"A done\"\ndone\n";
            }
            r3MuteStep2Enter.TrySetResult();
            try { await Task.Delay(Timeout.InfiniteTimeSpan, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { r3MuteStep2Cancelled.TrySetResult(); throw; }
            return "move 10,10\nclick\ndone\n";
        });
        using var r3MuteSession = CreateSession(r3MuteModel, new ConfigurableDesktop(r3MuteTools));
        r3MuteSession.VoiceRouterOverrideForTesting = (_, _, _) => Task.FromResult(
            new VoiceRouterVerdict(SemanticVoiceRouteDecision.Run, new Dictionary<SemanticVoiceRouteDecision, double>(), 0.0));
        r3MuteSession.OnVoiceSessionStarted();
        Task<AgentTurnReport> r3ConfirmedA = r3MuteSession.SubmitTurnAsync("打开日历", fromVoice: false);
        await r3MuteStep1Enter.Task.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
        r3MuteSession.OnVoiceSpeechStarted("u-r3-b");
        r3MuteSession.OnVoicePartialTranscript("再删掉会议", "u-r3-b", Near, identityVerified: true);
        await r3MuteSession.VoiceCoordinatorForTesting.WhenIdle.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
        r3MuteStep1Release.TrySetResult();
        await r3MuteStep2Enter.Task.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
        // Mute DURING B's SSE wait -> MUST revoke & interrupt immediately with 0 actions!
        r3MuteSession.OnVoiceMutedChanged(true);
        await r3MuteStep2Cancelled.Task.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
        AgentTurnReport r3MuteRep = await r3ConfirmedA.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
        bool midSseMuteCancelledDirtyB = r3MuteRep.Interrupted && r3MuteTools.IsEmpty;

        check(completedTurnRepassedCleanly && midSseMuteCancelledDirtyB,
            $"v1.79 R3 hardening: completedRepass={completedTurnRepassedCleanly}, midSseMuteDirtyB={midSseMuteCancelledDirtyB}");

        // 8. R4 P1: Confirmed Turn A absorbs unconfirmed Partial B -> user mutes DURING InspectFocusedUiAsync
        //    before Step 2 SSE starts -> turn-level SpeechConfirmedForDispatchedGoal was ALREADY downgraded before
        //    InspectFocusedUiAsync AND voice generation is re-checked before StreamTurnAsync -> 0 Step-2 LLM calls, 0 actions!
        var r4Step1Enter = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var r4Step1Release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var r4Tools = new ConcurrentQueue<string>();
        int r4ModelCalls = 0;
        AgentSession? r4SessionRef = null;
        int r4InspectCalls = 0;
        var r4Desktop = new ConfigurableDesktop(r4Tools)
        {
            OnInspectFocusedUi = () =>
            {
                if (Interlocked.Increment(ref r4InspectCalls) == 2)
                {
                    // Mute + unmute right inside Step 2's InspectFocusedUiAsync!
                    r4SessionRef!.OnVoiceMutedChanged(true);
                    r4SessionRef!.OnVoiceMutedChanged(false);
                }
            }
        };
        var r4Model = new ScriptedModel(async (_, ct) =>
        {
            int c = Interlocked.Increment(ref r4ModelCalls);
            if (c == 1)
            {
                r4Step1Enter.TrySetResult();
                await r4Step1Release.Task.WaitAsync(ct).ConfigureAwait(false);
                return "say \"A done\"\ndone\n";
            }
            return "move 10,10\nclick\ndone\n";
        });
        using var r4Session = CreateSession(r4Model, r4Desktop);
        r4SessionRef = r4Session;
        r4Session.VoiceRouterOverrideForTesting = (_, _, _) => Task.FromResult(
            new VoiceRouterVerdict(SemanticVoiceRouteDecision.Run, new Dictionary<SemanticVoiceRouteDecision, double>(), 0.0));
        r4Session.OnVoiceSessionStarted();
        Task<AgentTurnReport> r4Turn = r4Session.SubmitTurnAsync("打开日历", fromVoice: false);
        await r4Step1Enter.Task.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
        r4Session.OnVoiceSpeechStarted("u-r4-b");
        r4Session.OnVoicePartialTranscript("再删掉会议", "u-r4-b", Near, identityVerified: true);
        await r4Session.VoiceCoordinatorForTesting.WhenIdle.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
        r4Step1Release.TrySetResult();
        AgentTurnReport r4Rep = await r4Turn.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
        bool midInspectMuteBlockedDirtyB = r4Rep.Interrupted && Volatile.Read(ref r4ModelCalls) == 1 && r4Tools.IsEmpty;

        check(midInspectMuteBlockedDirtyB,
            $"v1.79 R4 hardening: mute/unmute during InspectFocusedUiAsync cancels unconfirmed dirty B before SSE (interrupted={r4Rep.Interrupted}, calls={r4ModelCalls}, tools={r4Tools.Count})");
    }

    private static AgentSession CreateSession(IAgentModelClient model, IDesktopEnvironment desktop, ITelemetrySink? telemetry = null) =>
        new(
            model,
            SkydiveWireProtocol.Default,
            desktop,
            new StubOverlay(),
            telemetry ?? NullTelemetrySink.Instance,
            new StubArchive(),
            new StubMemory(),
            new AgentSessionOptions { EnableInterCommandPacing = false, VoiceHoldEnabled = false });

    private sealed class ScriptedModel : IAgentModelClient
    {
        private readonly Func<ModelTurnRequest, CancellationToken, Task<string>> _fn;
        private ulong _gen;
        public ScriptedModel(Func<ModelTurnRequest, Task<string>> fn) => _fn = (r, _) => fn(r);
        public ScriptedModel(Func<ModelTurnRequest, CancellationToken, Task<string>> fn) => _fn = fn;
        public ulong? ReserveResponseGeneration() => Interlocked.Increment(ref _gen);
        public async Task<ModelTurnOutcome> StreamTurnAsync(ModelTurnRequest request, Action<string> onTextDelta, CancellationToken ct)
        {
            string text = await _fn(request, ct).ConfigureAwait(false);
            onTextDelta(text);
            return new ModelTurnOutcome(text, "r1", "completed", CompletedCleanly: true, ResponseGeneration: Volatile.Read(ref _gen));
        }
        public void ResetConversation() { }
    }

    private sealed class ConfigurableDesktop(ConcurrentQueue<string> executedTools) : IDesktopEnvironment
    {
        public string AppName { get; set; } = "TestApp";
        public string WindowTitle { get; set; } = "TestWin";
        public string? FocusedUiSummary { get; set; }
        public bool FailNextCapture { get; set; }
        public int CaptureAfterInputCalls;
        public Action? OnInspectFocusedUi { get; set; }
        public TaskCompletionSource? OnClickEntered { get; set; }
        public TaskCompletionSource? ReleaseClick { get; set; }

        public string ActiveAppName => AppName;
        public string ActiveWindowTitle => WindowTitle;
        public IReadOnlyList<string> HeldInputs => [];
        public CursorSpeedPreset CursorSpeed { get; set; } = CursorSpeedPreset.Fast;
        public uint GetLastInputTick() => 1;
        public Task<bool> RestoreExternalFocusAsync(CancellationToken ct) => Task.FromResult(true);
        public Task<string> InspectFocusedUiAsync(CancellationToken ct)
        {
            OnInspectFocusedUi?.Invoke();
            return Task.FromResult(FocusedUiSummary ?? string.Empty);
        }
        public Task<CapturedFrame> CaptureAfterInputAsync(CancellationToken ct)
        {
            Interlocked.Increment(ref CaptureAfterInputCalls);
            return CaptureScreenAsync(highDetail: false, roiOnFullImage: null, ct);
        }
        public Task<CapturedFrame> CaptureScreenAsync(bool highDetail, PixelRect? roiOnFullImage, CancellationToken ct)
        {
            if (FailNextCapture)
            {
                FailNextCapture = false;
                throw new IOException("Simulated capture failure");
            }
            return Task.FromResult(new CapturedFrame(1, DateTimeOffset.UtcNow, [0xFF, 0xD8, 0xFF, 0xD9], 1000, 1000, new PixelRect(0, 0, 1000, 1000), 1, 1, AppName, WindowTitle, true));
        }
        public Task<(CapturedFrame Frame, bool Changed, bool Settled)> WaitForSettleAsync(CapturedFrame baseline, int maxWaitMs, CancellationToken ct) =>
            Task.FromResult((baseline, true, true));
        public async Task<ToolExecutionResult> ExecuteDesktopActionAsync(
            WireCommand command, CapturedFrame activeFrame, DesktopPixel? anchoredPixel, (double X, double Y)? anchoredImagePoint, CancellationToken ct)
        {
            executedTools.Enqueue(command.ToolName);
            if (command.Action is ClickAction && OnClickEntered is not null && ReleaseClick is not null)
            {
                OnClickEntered.TrySetResult();
                await ReleaseClick.Task.WaitAsync(ct).ConfigureAwait(false);
            }
            return ToolExecutionResult.Success("{\"ok\":true}", visualChange: true, mutatesDesktop: true);
        }
        public Task<int> ReleaseAllHeldInputsAsync() => Task.FromResult(0);
        public Task<IReadOnlyList<WindowDescriptor>> ListWindowsAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<WindowDescriptor>>([]);
    }

    private sealed class StubOverlay : IOverlayPresenter
    {
        public Task<ToolExecutionResult> ApplyOverlayAsync(WireCommand command, CapturedFrame? activeFrame, CancellationToken ct) =>
            Task.FromResult(ToolExecutionResult.Success("{\"ok\":true}"));
        public Task ShowAgentCursorAsync(DesktopPixel pixel, bool clickPulse, CancellationToken ct) => Task.CompletedTask;
        public Task HideAgentCursorAsync(CancellationToken ct) => Task.CompletedTask;
        public string DescribeVisibleOverlays() => "none";
    }

    private sealed class StubArchive : IScreenArchive
    {
        private int _seq;
        public int RecordFrame(byte[] jpegBytes, int width, int height, string app, string windowTitle, string trigger, string? note = null) => Interlocked.Increment(ref _seq);
        public IReadOnlyList<ArchivedFrameInfo> QueryList(string? filter = null) => [];
        public IReadOnlyList<FrameAttachment> RecallFrames(RecallScreenAction query) => [];
    }

    private sealed class StubMemory : IMemoryStore
    {
        public string ReadMemory(string? fileName = null) => string.Empty;
        public string PatchMemory(string fileName, string content, string mode) => string.Empty;
    }

    private sealed class RecordingTelemetry : ITelemetrySink
    {
        public bool KeepText => true;
        public string? TelemetryDirectory => null;
        public ConcurrentQueue<(string Name, IReadOnlyDictionary<string, object?>? Properties)> Events { get; } = new();
        public void RecordEvent(string eventName, int turnId = 0, IReadOnlyDictionary<string, object?>? properties = null) =>
            Events.Enqueue((eventName, properties));
        public string? SaveFrame(int turnId, int step, string tag, byte[] jpegBytes) => null;
        public string? GenerateHtmlReport() => null;
    }

    private sealed class SimpleFakeHost : ISingleTrackVoiceHost
    {
        public VoiceRouterState State { get; set; } = VoiceRouterState.Idle;
        public long TurnEpoch { get; set; } = 1;
        public bool AcceptingFollowUp { get; set; } = true;
        public bool SpeakerAdmissionActive { get; set; }
        public Dictionary<string, LiveSpeakerHint> Speakers { get; } = new(StringComparer.Ordinal);
        public Action? OnRun { get; set; }
        public Action<string>? OnRunGoal { get; set; }
        public SingleTrackHostState CaptureState() => new(State, TurnEpoch, null, null, false, SpeakerAdmissionActive, "Desktop", AcceptingFollowUp: AcceptingFollowUp);
        public LiveSpeakerHint GetLiveSpeakerHint(string? uid) => uid is not null && Speakers.TryGetValue(uid, out var h) ? h : LiveSpeakerHint.Unknown;
        public Task OnRunFromIdleAsync(string goal, IReadOnlyList<string> utteranceIds, bool speechConfirmed, long preAwaitEpoch, CancellationToken ct)
        {
            OnRun?.Invoke();
            OnRunGoal?.Invoke(goal);
            return Task.CompletedTask;
        }
        public Task OnRedirectConfirmedAsync(string replacementGoal, IReadOnlyList<string> utteranceIds, long preAwaitEpoch, CancellationToken ct) => Task.CompletedTask;
        public Task OnCancelPartialRedirectAsync(long preAwaitEpoch, CancellationToken ct) => Task.CompletedTask;
        public Task OnStopAsync(VoiceRouterState originState, long preAwaitEpoch, Guid? originReviewId, IReadOnlyList<string> retiredUtteranceIds, CancellationToken ct) => Task.CompletedTask;
        public Task OnConfirmPendingFinalAsync(string finalText, string? utteranceId, Guid reviewId, ActionReviewVoiceMatch deterministicMatch, CancellationToken ct) => Task.CompletedTask;
        public Task OnCancelUnconfirmedTurnAsync(long preAwaitEpoch, CancellationToken ct) => Task.CompletedTask;
    }
}
