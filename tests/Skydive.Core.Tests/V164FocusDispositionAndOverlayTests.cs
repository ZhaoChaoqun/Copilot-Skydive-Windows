using System.Collections.Concurrent;

namespace Skydive.Core.Tests;

internal static class V164FocusDispositionAndOverlayTests
{
    public static async Task RunAsync(Action<bool, string> check)
    {
        TestFocusDispositionClassifierMatrix(check);
        await TestWaitForTransientOverlayClearBoundsAndAbortsAsync(check);
        await TestAdaptiveSleepIgnoresPassiveOverlayFlickerAsync(check);
        await TestRapidPressStep1PassiveReverifyAndSamePidDifferentHwndAsync(check);
        await TestAgentSessionKeyboardPreflightOverlayRecoveryChildDriftImeAndTakeoverAsync(check);
    }

    private static void TestFocusDispositionClassifierMatrix(Action<bool, string> check)
    {
        var passiveEvidence = new FocusOverlayEvidence(EvidenceAvailable: true, CandidateIsInteractive: false, OriginalWindowUnchanged: true);
        var interactiveEvidence = new FocusOverlayEvidence(EvidenceAvailable: true, CandidateIsInteractive: true, OriginalWindowUnchanged: true);
        var changedOriginEvidence = new FocusOverlayEvidence(EvidenceAvailable: true, CandidateIsInteractive: false, OriginalWindowUnchanged: false);
        var missingEvidence = new FocusOverlayEvidence(EvidenceAvailable: false, CandidateIsInteractive: false, OriginalWindowUnchanged: true);
        var contradictoryEvidence = new FocusOverlayEvidence(EvidenceAvailable: true, CandidateIsInteractive: false, OriginalWindowUnchanged: true, ContradictoryEvidence: true);

        // 1. Sensitive & interactive Windows system processes (incl. TextInputHost IME & SystemSettingsBroker) -> ALWAYS InteractiveOrSensitive!
        string[] alwaysSensitive =
        [
            "consent.exe", "CredentialUIBroker", "LogonUI", "LockApp", "SecurityHealthSystray",
            "StartMenuExperienceHost", "SearchHost", "SearchApp", "SearchUI", "PickerHost",
            "UserOOBEBroker", "ScreenClippingHost", "TextInputHost", "InputApp",
            "SystemSettingsBroker", "1Password", "Bitwarden", "KeePassXC"
        ];
        bool allSensitiveClassified = alwaysSensitive.All(p =>
            FocusDispositionClassifier.Classify(new FocusAppIdentity(400, p, "Windows.UI.Core.CoreWindow", 0x4001), passiveEvidence) ==
            FocusDisposition.InteractiveOrSensitive &&
            FocusDispositionClassifier.IsNonRecordableSystemOverlay(p));

        // 2. ShellExperienceHost + verified OSD/toast class requires ALL 4 evidence conditions for PassiveOverlay
        var shellOsd = new FocusAppIdentity(500, "ShellExperienceHost.exe", "NativeHWNDHost", 0x5001);
        var shellToast = new FocusAppIdentity(500, "ShellExperienceHost", "Windows.UI.Core.CoreWindow", 0x5002);
        var shellUnknownClass = new FocusAppIdentity(500, "ShellExperienceHost", "ApplicationFrameWindow", 0x5003);
        var genericCoreWindow = new FocusAppIdentity(600, "Notepad", "Windows.UI.Core.CoreWindow", 0x6001);

        bool passiveMatrixOk =
            FocusDispositionClassifier.Classify(shellOsd, passiveEvidence) == FocusDisposition.PassiveOverlay &&
            FocusDispositionClassifier.Classify(shellToast, passiveEvidence) == FocusDisposition.PassiveOverlay &&
            FocusDispositionClassifier.Classify(shellOsd, interactiveEvidence) == FocusDisposition.InteractiveOrSensitive &&
            FocusDispositionClassifier.Classify(shellOsd, changedOriginEvidence) == FocusDisposition.InteractiveOrSensitive &&
            FocusDispositionClassifier.Classify(shellOsd, missingEvidence) == FocusDisposition.Unknown &&
            FocusDispositionClassifier.Classify(shellOsd, contradictoryEvidence) == FocusDisposition.Unknown &&
            FocusDispositionClassifier.Classify(shellOsd, new FocusOverlayEvidence(true, CandidateIsInteractive: null, OriginalWindowUnchanged: true)) == FocusDisposition.Unknown &&
            FocusDispositionClassifier.Classify(shellOsd, new FocusOverlayEvidence(true, CandidateIsInteractive: false, OriginalWindowUnchanged: null)) == FocusDisposition.Unknown &&
            FocusDispositionClassifier.Classify(shellUnknownClass, passiveEvidence) == FocusDisposition.InteractiveOrSensitive &&
            FocusDispositionClassifier.Classify(genericCoreWindow, passiveEvidence) == FocusDisposition.InteractiveOrSensitive &&
            !FocusDispositionClassifier.IsNonRecordableSystemOverlay("Notepad") &&
            FocusDispositionClassifier.IsNonRecordableSystemOverlay("ShellExperienceHost");

        // 3. Invalid PID / HWND or contradictory normal app (even with CandidateIsInteractive=true!) -> Unknown
        var interactiveContradictory = new FocusOverlayEvidence(EvidenceAvailable: true, CandidateIsInteractive: true, OriginalWindowUnchanged: true, ContradictoryEvidence: true);
        var normalFlippedObs = new ForegroundFocusObservation(
            new FocusAppIdentity(100, "Notepad", "Notepad", 0x1001),
            FocusDispositionClassifier.Classify(new FocusAppIdentity(100, "Notepad", "Notepad", 0x1001), interactiveContradictory),
            interactiveContradictory,
            ExpectedAppWindowHandle: 0x1001);
        bool unknownMatrixOk =
            FocusDispositionClassifier.Classify(new FocusAppIdentity(0, "Notepad", "Notepad", 0x1001), passiveEvidence) == FocusDisposition.Unknown &&
            FocusDispositionClassifier.Classify(new FocusAppIdentity(-1, "Notepad", "Notepad", 0x1001), passiveEvidence) == FocusDisposition.Unknown &&
            FocusDispositionClassifier.Classify(new FocusAppIdentity(100, "Notepad", "Notepad", 0), passiveEvidence) == FocusDisposition.Unknown &&
            FocusDispositionClassifier.Classify(new FocusAppIdentity(100, "Notepad", "Notepad", 0x1001), contradictoryEvidence) == FocusDisposition.Unknown &&
            normalFlippedObs.Disposition == FocusDisposition.Unknown &&
            !AdaptiveWaitController.IsFocusConfirmed(100, 0x1001, normalFlippedObs);

        check(allSensitiveClassified && passiveMatrixOk && unknownMatrixOk,
            "v1.64 #142: FocusDispositionClassifier enforces strict 3-state Windows passive/sensitive/unknown matrix including IME and SystemSettingsBroker");
    }

    private static async Task TestWaitForTransientOverlayClearBoundsAndAbortsAsync(Action<bool, string> check)
    {
        var epoch = new TurnEpochCoordinator();
        long ep = epoch.Advance();
        var desktop = new FocusTestDesktop();
        var wait = new AdaptiveWaitController(epoch, desktop, NullTelemetrySink.Instance, new AgentSessionOptions())
        {
            TransientOverlayReverifyPollIntervalMs = 10,
            TransientOverlayReverifyTimeoutMs = 90
        };

        var passiveObs = new ForegroundFocusObservation(
            new FocusAppIdentity(500, "ShellExperienceHost", "NativeHWNDHost", 0x5001),
            FocusDisposition.PassiveOverlay,
            new FocusOverlayEvidence(true, false, true),
            ExpectedAppWindowHandle: 0x1001);
        var confirmedObs = new ForegroundFocusObservation(
            new FocusAppIdentity(101, "Notepad", "Notepad", 0x1001),
            FocusDisposition.InteractiveOrSensitive,
            new FocusOverlayEvidence(true, true, true),
            ExpectedAppWindowHandle: 0x1001);
        var samePidOtherHwndObs = new ForegroundFocusObservation(
            new FocusAppIdentity(101, "Notepad", "Notepad", 0x1002),
            FocusDisposition.InteractiveOrSensitive,
            new FocusOverlayEvidence(true, true, false),
            ExpectedAppWindowHandle: 0x1002);
        var sensitiveObs = new ForegroundFocusObservation(
            new FocusAppIdentity(777, "CredentialUIBroker", "Credential Dialog Xaml Host", 0x7771),
            FocusDisposition.InteractiveOrSensitive,
            new FocusOverlayEvidence(true, true, false),
            ExpectedAppWindowHandle: 0);

        // 1. Immediate 0ms fail-closed on InteractiveOrSensitive mismatch (ZERO polls!)
        int sensitivePolls = 0;
        desktop.ObserveFocusOverride = (_, _) => { sensitivePolls++; return confirmedObs; };
        var (sensOk, sensFinal) = await wait.WaitForTransientOverlayClearIfNeededAsync(101, 0x1001, sensitiveObs, ep, CancellationToken.None);
        bool sensitiveImmediateFail = !sensOk && sensitivePolls == 0 && sensFinal.RawFrontmost.ProcessName == "CredentialUIBroker";

        // 2. Immediate 0ms fail-closed on same-PID different-HWND!
        int samePidPolls = 0;
        desktop.ObserveFocusOverride = (_, _) => { samePidPolls++; return confirmedObs; };
        var (samePidOk, _) = await wait.WaitForTransientOverlayClearIfNeededAsync(101, 0x1001, samePidOtherHwndObs, ep, CancellationToken.None);
        bool samePidDifferentHwndFail = !samePidOk && samePidPolls == 0;

        // 3. PassiveOverlay clears on 2nd poll -> confirmed!
        int recoverPolls = 0;
        desktop.ObserveFocusOverride = (_, _) => ++recoverPolls < 2 ? passiveObs : confirmedObs;
        var (recOk, recFinal) = await wait.WaitForTransientOverlayClearIfNeededAsync(101, 0x1001, passiveObs, ep, CancellationToken.None);
        bool passiveRecovered = recOk && recoverPolls == 2 && recFinal.RawFrontmost.WindowHandle == 0x1001;

        // 4. Persistent PassiveOverlay fails closed at bounded deadline
        desktop.ObserveFocusOverride = (_, _) => passiveObs;
        var (timeoutOk, _) = await wait.WaitForTransientOverlayClearIfNeededAsync(101, 0x1001, passiveObs, ep, CancellationToken.None);
        bool persistentOverlayFailsClosed = !timeoutOk;

        // 5. Mid-wait abort via shouldAbort (physical takeover / steering) or epoch advance stops immediately
        int abortPolls = 0;
        bool triggerAbort = false;
        desktop.ObserveFocusOverride = (_, _) => { if (++abortPolls >= 1) triggerAbort = true; return passiveObs; };
        var (abortedOk, _) = await wait.WaitForTransientOverlayClearIfNeededAsync(
            101, 0x1001, passiveObs, ep, CancellationToken.None, shouldAbort: () => triggerAbort);
        bool shouldAbortStopped = !abortedOk && abortPolls == 1;

        check(sensitiveImmediateFail && samePidDifferentHwndFail && passiveRecovered &&
              persistentOverlayFailsClosed && shouldAbortStopped,
            "v1.64 #142: WaitForTransientOverlayClearIfNeededAsync fails closed in 0ms on sensitive/same-PID-other-HWND, recovers on transient passive clear, and respects deadline/abort");
    }

    private static async Task TestAdaptiveSleepIgnoresPassiveOverlayFlickerAsync(Action<bool, string> check)
    {
        var epoch = new TurnEpochCoordinator();
        long ep = epoch.Advance();
        var desktop = new FocusTestDesktop { ActiveExternalProcessIdValue = 101 };
        var wait = new AdaptiveWaitController(epoch, desktop, NullTelemetrySink.Instance, new AgentSessionOptions());
        byte[] staticThumb = new byte[32 * 20];
        Array.Fill(staticThumb, (byte)80);

        // Passive overlay flickers during a 550ms adaptive sleep -> must NOT falsely trigger app_switch early exit!
        int pollCount = 0;
        desktop.ObserveFocusOverride = (expPid, _) =>
        {
            pollCount++;
            return new ForegroundFocusObservation(
                new FocusAppIdentity(500, "ShellExperienceHost", "NativeHWNDHost", 0x5001),
                FocusDisposition.PassiveOverlay,
                new FocusOverlayEvidence(true, false, true),
                ExpectedAppWindowHandle: 0x1001);
        };
        var passiveSleep = await wait.PerformAdaptiveSleepAsync(
            requestedMs: 520,
            hard: false,
            expectedEpoch: ep,
            ct: CancellationToken.None,
            streamSampleProvider: _ => ValueTask.FromResult<StreamThumbnailSample?>(new StreamThumbnailSample(1, 0, 0.0, staticThumb)),
            preActionBaselinePid: 101);
        bool passiveDidNotFalseSwitch = pollCount > 0 &&
                                        !passiveSleep.EarlyExited &&
                                        passiveSleep.ExitReason == SleepExitReason.Completed;

        // Hard sleep stays 100% literal without probing ObserveLiveForegroundFocus
        int hardPolls = 0;
        desktop.ObserveFocusOverride = (_, _) => { hardPolls++; return null; };
        var hardSleep = await wait.PerformAdaptiveSleepAsync(50, hard: true, ep, CancellationToken.None);
        bool hardStayedLiteral = hardPolls == 0 && hardSleep.ExitReason == SleepExitReason.Completed;

        check(passiveDidNotFalseSwitch && hardStayedLiteral,
            "v1.64 #142: AdaptiveWaitController.PerformAdaptiveSleepAsync ignores PassiveOverlay flicker without affecting literal hard sleeps");
    }

    private static async Task TestRapidPressStep1PassiveReverifyAndSamePidDifferentHwndAsync(Action<bool, string> check)
    {
        var epoch = new TurnEpochCoordinator();
        long ep = epoch.Advance();
        var desktop = new FocusTestDesktop { ActiveExternalProcessIdValue = 101 };
        var wait = new AdaptiveWaitController(epoch, desktop, NullTelemetrySink.Instance, new AgentSessionOptions())
        {
            TransientOverlayReverifyPollIntervalMs = 10,
            TransientOverlayReverifyTimeoutMs = 80
        };

        var batch = new List<WireCommand>
        {
            new(0, "press right", "press_keys", new PressKeysAction("right")),
            new(1, "press right", "press_keys", new PressKeysAction("right")),
            new(2, "press right", "press_keys", new PressKeysAction("right"))
        };
        var passiveObs = new ForegroundFocusObservation(
            new FocusAppIdentity(500, "ShellExperienceHost", "NativeHWNDHost", 0x5001),
            FocusDisposition.PassiveOverlay,
            new FocusOverlayEvidence(true, false, true),
            ExpectedAppWindowHandle: 0x1001);
        var appWin1 = new ForegroundFocusObservation(
            new FocusAppIdentity(101, "Game", "GameWnd", 0x1001),
            FocusDisposition.InteractiveOrSensitive,
            new FocusOverlayEvidence(true, true, true),
            ExpectedAppWindowHandle: 0x1001);
        var appWin2SamePid = new ForegroundFocusObservation(
            new FocusAppIdentity(101, "Game", "GameWnd", 0x1002),
            FocusDisposition.InteractiveOrSensitive,
            new FocusOverlayEvidence(true, true, false),
            ExpectedAppWindowHandle: 0x1002);

        // 1. Step 1 arrives under transient PassiveOverlay, clears on poll 2 -> proceeds with bound (101, 0x1001) and 0 executed steps counted during pause!
        var state = new AdaptiveWaitController.RapidPressBurstBatchState();
        int step1Calls = 0;
        desktop.ObserveFocusOverride = (_, _) => ++step1Calls < 2 ? passiveObs : appWin1;
        var (abort1, int1) = await wait.PrepareRapidPressPreStepAsync(
            state, batch[0], batch, 0, [], ep, CancellationToken.None,
            fallbackExpectedPid: 101, fallbackExpectedWindowHandle: 0x1001);
        bool step1Recovered = abort1 is null && !int1 &&
                              state.ConsecutiveRapidPressCount == 0 &&
                              state.RunInitialPid == 101 &&
                              state.RunInitialWindowHandle == 0x1001;

        // Simulate Step 1 executed via real RecordRapidPressPostStep while a transient PassiveOverlay OSD appears:
        // Codex R1 P2 #2: post-step MUST NOT immediately truncate the burst on transient PassiveOverlay (defer to Step 2 re-verify!)
        desktop.CurrentFocus = new LiveFocusIdentity(500, 0x5001, 1);
        desktop.ObserveFocusOverride = (_, _) => passiveObs;
        var postPassiveAbort = wait.RecordRapidPressPostStep(state, batch[0], batch, 0, [], StreamThumbnailBuffer.MonotonicNowSeconds());
        bool postPassiveDeferredToPreStep = postPassiveAbort is null;

        // 2. Step 2 sees SAME PID (101) but DIFFERENT HWND (0x1002) -> MUST abort immediately!
        desktop.ObserveFocusOverride = (_, _) => appWin2SamePid;
        var (abort2, int2) = await wait.PrepareRapidPressPreStepAsync(
            state, batch[1], batch, 1, [], ep, CancellationToken.None);
        bool samePidOtherHwndAborted = abort2 is { Reason: RapidPressBurstAbortReason.ForegroundAppChanged } && !int2;

        // 3. Step 1 under persistent Unknown (Pid=0) with live ActiveExternalProcessId pointing at IME (888)
        //    MUST NOT synthesize recoveryPid from live foreground or confirm TextInputHost!
        var stateUnknown = new AdaptiveWaitController.RapidPressBurstBatchState();
        desktop.ActiveExternalProcessIdValue = 888;
        int imeStep1Calls = 0;
        desktop.ObserveFocusOverride = (_, _) => ++imeStep1Calls == 1
            ? new ForegroundFocusObservation(new FocusAppIdentity(0, string.Empty, string.Empty, 0), FocusDisposition.Unknown, new FocusOverlayEvidence(false), 0)
            : new ForegroundFocusObservation(new FocusAppIdentity(888, "TextInputHost", "Windows.UI.Core.CoreWindow", 0x8881), FocusDisposition.InteractiveOrSensitive, new FocusOverlayEvidence(true, true, true), 0x8881);
        var (abortUnknown, intUnknown) = await wait.PrepareRapidPressPreStepAsync(
            stateUnknown, batch[0], batch, 0, [], ep, CancellationToken.None);
        bool step1UnknownAborted = abortUnknown is { Reason: RapidPressBurstAbortReason.ForegroundAppChanged, ExecutedInBurst: 0 } && !intUnknown;

        check(step1Recovered && postPassiveDeferredToPreStep && samePidOtherHwndAborted && step1UnknownAborted,
            "v1.64 #142: PrepareRapidPressPreStepAsync protects Step 1 passive/unknown/IME focus, defers post-step passive OSD to pre-step re-verify, and aborts same-PID different-HWND switches");
    }

    private static async Task TestAgentSessionKeyboardPreflightOverlayRecoveryChildDriftImeAndTakeoverAsync(Action<bool, string> check)
    {
        var baseFocus = new LiveFocusIdentity(101, 0x1001, 1) with { KeyboardControl = new(5001, 101, 8) };
        var childChangedFocus = new LiveFocusIdentity(101, 0x1001, 1) with { KeyboardControl = new(5002, 101, 8) };
        var toastFocus = new LiveFocusIdentity(500, 0x5001, 1) with { KeyboardControl = new(5500, 500, 8) };

        var passiveToastObs = new ForegroundFocusObservation(
            new FocusAppIdentity(500, "ShellExperienceHost", "NativeHWNDHost", 0x5001),
            FocusDisposition.PassiveOverlay,
            new FocusOverlayEvidence(true, false, true),
            ExpectedAppWindowHandle: 0x1001);
        var restoredAppObs = new ForegroundFocusObservation(
            new FocusAppIdentity(101, "Notepad", "Notepad", 0x1001),
            FocusDisposition.InteractiveOrSensitive,
            new FocusOverlayEvidence(true, true, true),
            ExpectedAppWindowHandle: 0x1001);
        var imeObs = new ForegroundFocusObservation(
            new FocusAppIdentity(888, "TextInputHost", "Windows.UI.Core.CoreWindow", 0x8881),
            FocusDisposition.InteractiveOrSensitive,
            new FocusOverlayEvidence(true, true, true),
            ExpectedAppWindowHandle: 0);

        // Case 1: Transient PassiveOverlay flickers between command 1 and command 2, clears with SAME KeyboardControl -> dispatches cleanly!
        bool passiveRecoveredOk;
        {
            var desktop = new FocusTestDesktop { CurrentFocus = baseFocus, ActiveExternalProcessIdValue = 101 };
            int obsCalls = 0;
            desktop.OnExecute = cmd =>
            {
                if (cmd.Action is TextAction)
                    desktop.CurrentFocus = toastFocus; // Passive toast appears before Return!
            };
            desktop.ObserveFocusOverride = (_, _) =>
            {
                obsCalls++;
                if (obsCalls == 1)
                    return passiveToastObs;
                desktop.CurrentFocus = baseFocus; // Toast clears with SAME control 5001!
                return restoredAppObs;
            };
            var model = new ScriptedModel(
                (_, _) => Task.FromResult("text Hello\npress return\n"),
                (_, _) => Task.FromResult("done\n"));
            using var session = CreateSession(model, desktop);
            var report = await session.SubmitTurnAsync("Type and send", fromVoice: false);
            passiveRecoveredOk = report.Completed &&
                                 desktop.ExecutedTools.SequenceEqual(["text", "press"]) &&
                                 obsCalls >= 2;
        }

        // Case 2: Transient PassiveOverlay clears, BUT child KeyboardControl changed (5001 -> 5002) -> MUST STILL BLOCK with ZERO Return!
        bool childControlDriftStillBlocked;
        {
            var desktop = new FocusTestDesktop { CurrentFocus = baseFocus, ActiveExternalProcessIdValue = 101 };
            int obsCalls = 0;
            desktop.OnExecute = cmd =>
            {
                if (cmd.Action is TextAction)
                    desktop.CurrentFocus = toastFocus;
            };
            desktop.ObserveFocusOverride = (_, _) =>
            {
                obsCalls++;
                if (obsCalls == 1)
                    return passiveToastObs;
                desktop.CurrentFocus = childChangedFocus; // Different child control 5002!
                return restoredAppObs;
            };
            var model = new ScriptedModel(
                (_, _) => Task.FromResult("text Hello\npress return\n"),
                (_, _) => Task.FromResult("done\n"));
            using var session = CreateSession(model, desktop);
            await session.SubmitTurnAsync("Child control changed during toast", fromVoice: false);
            childControlDriftStillBlocked = obsCalls >= 2 &&
                                            desktop.ExecutedTools.SequenceEqual(["text"]) &&
                                            !desktop.ExecutedTools.Contains("press");
        }

        // Case 3: Sensitive / IME overlay (`TextInputHost`) -> immediate 0ms fail-closed with `sensitive_overlay_active` and ZERO Return!
        bool imeBlockedImmediately;
        {
            var desktop = new FocusTestDesktop { CurrentFocus = baseFocus, ActiveExternalProcessIdValue = 101 };
            var telemetry = new RecordingTelemetry();
            int obsCalls = 0;
            desktop.OnExecute = cmd =>
            {
                if (cmd.Action is TextAction)
                    desktop.CurrentFocus = new LiveFocusIdentity(888, 0x8881, 1) with { KeyboardControl = new(8801, 888, 8) };
            };
            desktop.ObserveFocusOverride = (_, _) => { obsCalls++; return imeObs; };
            var model = new ScriptedModel(
                (_, _) => Task.FromResult("text Hello\npress return\n"),
                (_, _) => Task.FromResult("done\n"));
            using var session = CreateSession(model, desktop, telemetry);
            await session.SubmitTurnAsync("IME popup blocks Return", fromVoice: false);
            imeBlockedImmediately = obsCalls == 1 &&
                                    !desktop.ExecutedTools.Contains("press") &&
                                    telemetry.Events.Any(e =>
                                        e.Name == "keyboard.target_guard_blocked" &&
                                        e.Fields.TryGetValue("reason", out var r) &&
                                        string.Equals(r?.ToString(), "sensitive_overlay_active", StringComparison.Ordinal));
        }

        // Case 4: Physical input takeover during PassiveOverlay wait -> aborts wait cleanly with ZERO keystrokes!
        bool physicalTakeoverAbortedWait;
        {
            var physical = new PhysicalInputGate(new(0, 0, 0));
            var desktop = new FocusTestDesktop
            {
                CurrentFocus = baseFocus,
                ActiveExternalProcessIdValue = 101,
                PhysicalInput = physical
            };
            desktop.OnExecute = cmd =>
            {
                if (cmd.Action is TextAction)
                    desktop.CurrentFocus = toastFocus;
            };
            int obsCalls = 0;
            desktop.ObserveFocusOverride = (_, _) =>
            {
                if (++obsCalls == 1)
                    physical.ObserveKey(0x41, true, modifier: false); // User hits a key during overlay wait!
                return passiveToastObs;
            };
            var model = new ScriptedModel(
                (_, _) => Task.FromResult("text Hello\npress return\n"),
                (_, _) => Task.FromResult("done\n"));
            using var session = CreateSession(model, desktop);
            await session.SubmitTurnAsync("Takeover during overlay wait", fromVoice: false);
            physicalTakeoverAbortedWait = !desktop.ExecutedTools.Contains("press");
        }

        // Case 5 (Codex R1 P1 #1): No trusted original HWND (observedWindow == 0, no coupledTarget) + Unknown initial focus
        // MUST fail closed immediately (`unconfirmed_target_ownership`) without waiting and accepting arbitrary window B!
        bool noTrustedHwndBlockedImmediately;
        {
            var desktop = new FocusTestDesktop
            {
                CurrentFocus = default, // Pid=0, WindowHandle=0 -> observedWindow == 0 & preCommandFocus invalid!
                ActiveExternalProcessIdValue = 0,
                PhysicalInput = new PhysicalInputGate(new(0, 0, 0)),
                ObserverReady = true
            };
            var telemetry = new RecordingTelemetry();
            int obsCalls = 0;
            desktop.ObserveFocusOverride = (_, _) => ++obsCalls == 1
                ? new ForegroundFocusObservation(new FocusAppIdentity(0, string.Empty, string.Empty, 0), FocusDisposition.Unknown, new FocusOverlayEvidence(false), 0)
                : new ForegroundFocusObservation(new FocusAppIdentity(202, "ArbitraryB", "WndB", 0x2002), FocusDisposition.InteractiveOrSensitive, new FocusOverlayEvidence(true, true, true), 0x2002);
            var model = new ScriptedModel(
                (_, _) => Task.FromResult("text NeverSendToB\n"),
                (_, _) => Task.FromResult("done\n"));
            using var session = CreateSession(model, desktop, telemetry);
            await session.SubmitTurnAsync("No trusted HWND", fromVoice: false);
            noTrustedHwndBlockedImmediately = obsCalls == 1 &&
                                              !desktop.ExecutedTools.Contains("text") &&
                                              telemetry.Events.Any(e =>
                                                  e.Name == "keyboard.target_guard_blocked" &&
                                                  e.Fields.TryGetValue("reason", out var r) &&
                                                  string.Equals(r?.ToString(), "unconfirmed_target_ownership", StringComparison.Ordinal));
        }

        // Case 6 (Codex R2 P1): First rapid `press right` with NO trusted original HWND (observedWindow == 0)
        // under `Unknown -> ArbitraryWindowB` MUST fail closed immediately with ZERO keystrokes dispatched!
        bool rapidPressNoTrustedHwndBlocked;
        {
            var desktop = new FocusTestDesktop
            {
                CurrentFocus = default, // observedWindow == 0!
                ActiveExternalProcessIdValue = 0
            };
            int obsCalls = 0;
            desktop.ObserveFocusOverride = (_, _) =>
            {
                obsCalls++;
                if (obsCalls == 1)
                    return new ForegroundFocusObservation(new FocusAppIdentity(0, string.Empty, string.Empty, 0), FocusDisposition.Unknown, new FocusOverlayEvidence(false), 0);
                desktop.CurrentFocus = new LiveFocusIdentity(202, 0x2002, 1) with { KeyboardControl = new(2201, 202, 8) };
                desktop.ActiveExternalProcessIdValue = 202;
                return new ForegroundFocusObservation(new FocusAppIdentity(202, "ArbitraryB", "WndB", 0x2002), FocusDisposition.InteractiveOrSensitive, new FocusOverlayEvidence(true, true, true), 0x2002);
            };
            var model = new ScriptedModel(
                (_, _) => Task.FromResult("press right\n"),
                (_, _) => Task.FromResult("done\n"));
            using var session = CreateSession(model, desktop);
            await session.SubmitTurnAsync("Rapid press right with no trusted HWND", fromVoice: false);
            rapidPressNoTrustedHwndBlocked = obsCalls == 1 && !desktop.ExecutedTools.Contains("press");
        }

        check(passiveRecoveredOk && childControlDriftStillBlocked && imeBlockedImmediately &&
              physicalTakeoverAbortedWait && noTrustedHwndBlockedImmediately && rapidPressNoTrustedHwndBlocked,
            $"v1.64 #142: AgentSession keyboard & rapid-press preflight enforces passive recovery, child-control drift, IME, takeover, and zero-dispatch on Unknown without trusted HWND (rec={passiveRecoveredOk}, child={childControlDriftStillBlocked}, ime={imeBlockedImmediately}, takeover={physicalTakeoverAbortedWait}, noHwnd={noTrustedHwndBlockedImmediately}, rapidNoHwnd={rapidPressNoTrustedHwndBlocked})");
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
            new AgentSessionOptions
            {
                EnableInterCommandPacing = false,
                EnableAutoCaptureOnTurnStart = true,
                SpeculativePartialAsrEnabled = false
            });

    private sealed class RecordingTelemetry : ITelemetrySink
    {
        public ConcurrentQueue<(string Name, Dictionary<string, object?> Fields)> Events { get; } = new();
        private int _uid;
        public string? TelemetryDirectory => null;
        public string AllocateUtteranceId() => $"u{Interlocked.Increment(ref _uid):000}";
        public string? SaveFrame(int turn, int step, string tag, byte[] jpeg) => null;
        public string? GenerateHtmlReport() => null;
        public void RecordEvent(string eventName, int turnId, IReadOnlyDictionary<string, object?>? fields = null) =>
            Events.Enqueue((eventName, fields is null ? new Dictionary<string, object?>() : new Dictionary<string, object?>(fields)));
    }

    private sealed class ScriptedModel(params Func<ModelTurnRequest, CancellationToken, Task<string>>[] steps) : IAgentModelClient
    {
        private int _index;
        public void ResetConversation() { }
        public async Task<ModelTurnOutcome> StreamTurnAsync(ModelTurnRequest request, Action<string> onTextDelta, CancellationToken ct)
        {
            int idx = Interlocked.Increment(ref _index) - 1;
            string wire = idx < steps.Length ? await steps[idx](request, ct).ConfigureAwait(false) : "done\n";
            onTextDelta(wire);
            return new ModelTurnOutcome(wire, null, "completed", true, null, (ulong)(idx + 1));
        }
    }

    private sealed class FocusTestDesktop : IDesktopEnvironment
    {
        public LiveFocusIdentity CurrentFocus { get; set; } = new(101, 0x1001, 1);
        public int ActiveExternalProcessIdValue { get; set; } = 101;
        public PhysicalInputGate? PhysicalInput { get; set; }
        public bool ObserverReady { get; set; }
        public bool? TryStartInputObservation(long turnEpoch) => ObserverReady ? true : null;
        public Func<int?, nint?, ForegroundFocusObservation?>? ObserveFocusOverride { get; set; }
        public Action<WireCommand>? OnExecute { get; set; }
        public ConcurrentQueue<string> ExecutedTools { get; } = new();

        public string ActiveAppName => "TestApp";
        public string ActiveWindowTitle => "TestWin";
        public int ActiveExternalProcessId => ActiveExternalProcessIdValue;
        public nint ActiveExternalWindowHandle => CurrentFocus.WindowHandle;
        public IReadOnlyList<string> HeldInputs => [];
        public bool TryCaptureLiveFocus(out LiveFocusIdentity focus) { focus = CurrentFocus with { KeyboardControl = null }; return focus.IsValid; }
        public bool TryCaptureKeyboardFocus(out LiveFocusIdentity focus) { focus = CurrentFocus; return focus.IsValid; }
        public ForegroundFocusObservation? ObserveLiveForegroundFocus(int? expectedPid = null, nint? expectedWindowHandle = null) =>
            ObserveFocusOverride?.Invoke(expectedPid, expectedWindowHandle);
        public uint GetLastInputTick() => 1;
        public Task<bool> RestoreExternalFocusAsync(CancellationToken ct) => Task.FromResult(true);
        public Task<CapturedFrame> CaptureScreenAsync(bool highDetail, PixelRect? roiOnFullImage, CancellationToken ct) =>
            Task.FromResult(new CapturedFrame(1, DateTimeOffset.UtcNow, [0xFF, 0xD8, 0xFF, 0xD9], 1280, 720, new PixelRect(0, 0, 1280, 720), CurrentFocus.DisplayHandle, CurrentFocus.WindowHandle, "TestApp", "TestWin"));
        public async Task<(CapturedFrame Frame, bool Changed, bool Settled)> WaitForSettleAsync(CapturedFrame baseline, int maxWaitMs, CancellationToken ct) =>
            (await CaptureScreenAsync(false, null, ct), false, true);
        public Task<ToolExecutionResult> ExecuteDesktopActionAsync(WireCommand command, CapturedFrame activeFrame, DesktopPixel? anchoredPixel, (double X, double Y)? anchoredImagePoint, CancellationToken ct)
        {
            ExecutedTools.Enqueue(command.ToolName);
            OnExecute?.Invoke(command);
            return Task.FromResult(ToolExecutionResult.Success("ok"));
        }
        public Task<int> ReleaseAllHeldInputsAsync() => Task.FromResult(0);
        public Task<IReadOnlyList<WindowDescriptor>> ListWindowsAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<WindowDescriptor>>([]);
    }

    private sealed class StubOverlay : IOverlayPresenter
    {
        public Task<ToolExecutionResult> ApplyOverlayAsync(WireCommand command, CapturedFrame? activeFrame, CancellationToken ct) => Task.FromResult(ToolExecutionResult.Success("ok"));
        public Task ShowAgentCursorAsync(DesktopPixel pixel, bool clickPulse, CancellationToken ct) => Task.CompletedTask;
        public Task HideAgentCursorAsync(CancellationToken ct) => Task.CompletedTask;
        public string DescribeVisibleOverlays() => string.Empty;
    }

    private sealed class StubArchive : IScreenArchive
    {
        public int RecordFrame(byte[] jpeg, int width, int height, string app, string windowTitle, string action, string hint) => 1;
        public IReadOnlyList<ArchivedFrameInfo> QueryList(string? filter = null) => [];
        public IReadOnlyList<FrameAttachment> RecallFrames(RecallScreenAction query) => [];
    }

    private sealed class StubMemory : IMemoryStore
    {
        public string ReadMemory(string? fileName = null) => string.Empty;
        public string PatchMemory(string fileName, string content, string mode) => string.Empty;
    }
}
