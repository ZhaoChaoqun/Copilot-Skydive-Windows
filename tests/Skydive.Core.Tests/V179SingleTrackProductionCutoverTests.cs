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

        // Browser address-bar exemption vs browser webmail rejection:
        var enterCmd = new WireCommand(0, "press return", "press", new PressKeysAction("return", 1));
        var edgeFrame = new CapturedFrame(1, DateTimeOffset.UtcNow, [0xFF, 0xD8, 0xFF, 0xD9], 1000, 1000, new PixelRect(0, 0, 1000, 1000), 1, 1, "msedge", "New Tab - Microsoft Edge", true);
        bool urlBarAllowed = !session.IsBlockedForUnconfirmedPartialTurn(enterCmd, edgeFrame, "Edit \"Address and search bar\"", out _);
        bool webmailBlocked = session.IsBlockedForUnconfirmedPartialTurn(enterCmd, edgeFrame, "Document \"Compose email body\"", out _);

        check(hasTier2PartialHeader &&
              tier1ByteIdentical &&
              allIrreversibleBlocked &&
              voiceEventFiredOnceOnlyForVoice &&
              urlBarAllowed &&
              webmailBlocked,
            $"v1.79 #184/#185/#190: LivePartialTier2Header isolated to Tier-2 ({hasTier2PartialHeader}/{tier1ByteIdentical}), irreversible actions blocked ({allIrreversibleBlocked}), Edge URL bar exempt ({urlBarAllowed}), webmail blocked ({webmailBlocked}), VoiceTurnCompleted once ({voiceCompletedEvents.Count})");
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
        public TaskCompletionSource? OnClickEntered { get; set; }
        public TaskCompletionSource? ReleaseClick { get; set; }

        public string ActiveAppName => AppName;
        public string ActiveWindowTitle => WindowTitle;
        public IReadOnlyList<string> HeldInputs => [];
        public CursorSpeedPreset CursorSpeed { get; set; } = CursorSpeedPreset.Fast;
        public uint GetLastInputTick() => 1;
        public Task<bool> RestoreExternalFocusAsync(CancellationToken ct) => Task.FromResult(true);
        public Task<string> InspectFocusedUiAsync(CancellationToken ct) => Task.FromResult(FocusedUiSummary ?? string.Empty);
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
        public bool SpeakerAdmissionActive { get; set; }
        public Dictionary<string, LiveSpeakerHint> Speakers { get; } = new(StringComparer.Ordinal);
        public Action? OnRun { get; set; }
        public Action<string>? OnRunGoal { get; set; }
        public SingleTrackHostState CaptureState() => new(State, TurnEpoch, null, null, false, SpeakerAdmissionActive, "Desktop");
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
