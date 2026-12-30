using System.Collections.Concurrent;

namespace Skydive.Core.Tests;

internal static class V180PermissionsOnboardingAndRouterWiringTests
{
    private static readonly SpeechUtteranceMetrics Near = new(0.05, 0.03, 400, 20);

    public static async Task RunAsync(Action<bool, string> check)
    {
        await TestPositiveEvidenceReadyGateAndGenerationFenceAsync(check).ConfigureAwait(false);
        await TestMicrophoneDenialHonestyRecoveryAndTextOnlySkipAsync(check).ConfigureAwait(false);
        TestAtomicPersistenceBypassAndQuietUpgradeMigration(check);
        await TestEditorFocusAndImeComposingBlocksUnconfirmedPartialIdleRunAsync(check).ConfigureAwait(false);
    }

    private static async Task TestPositiveEvidenceReadyGateAndGenerationFenceAsync(Action<bool, string> check)
    {
        // 1. P0 #1: Screen Unavailable (transient lock/display issue) MUST NEVER satisfy Ready (`CanComplete == false`)!
        var store = new InMemoryStore();
        using var coord = new PermissionOnboardingCoordinator(
            store,
            (_, _) => Task.FromResult(new LocalAccessProbeResult(
                LocalScreenProbeState.Unavailable,
                LocalMicrophoneProbeState.DeviceFoundUnverified,
                "屏幕暂不可用")));

        bool startsWelcome = coord.Snapshot.Step == OnboardingStep.Welcome && coord.Snapshot.ShouldPresentOnStartup;
        OnboardingSnapshot unavailableSnap = await coord.VerifyPermissionsAsync(includeScreen: true).ConfigureAwait(false);
        bool unavailableCannotComplete =
            unavailableSnap.Step == OnboardingStep.Permissions &&
            !unavailableSnap.CanComplete &&
            !coord.TryCompleteOnboarding(out _);

        // 2. Superseded generation fence: slow earlier probe returning Verified AFTER a newer Denied probe
        //    MUST be discarded and never overwrite Denied!
        var slowStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSlow = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int call = 0;
        using var raceCoord = new PermissionOnboardingCoordinator(
            new InMemoryStore(),
            async (_, ct) =>
            {
                int c = Interlocked.Increment(ref call);
                if (c == 1)
                {
                    slowStarted.TrySetResult();
                    await releaseSlow.Task.ConfigureAwait(false); // Deliberately ignore ct to test post-await generation fence!
                    return new LocalAccessProbeResult(LocalScreenProbeState.Verified, LocalMicrophoneProbeState.DeviceFoundUnverified, "stale ok");
                }
                return new LocalAccessProbeResult(LocalScreenProbeState.Denied, LocalMicrophoneProbeState.DeviceFoundUnverified, "denied");
            });

        Task<OnboardingSnapshot> slowTask = raceCoord.VerifyPermissionsAsync(includeScreen: true);
        await slowStarted.Task.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
        OnboardingSnapshot newerDenied = await raceCoord.VerifyPermissionsAsync(includeScreen: true).ConfigureAwait(false);
        releaseSlow.TrySetResult();
        _ = await slowTask.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
        OnboardingSnapshot finalAfterStale = raceCoord.Snapshot;
        bool staleDiscarded = newerDenied.ScreenState == LocalScreenProbeState.Denied &&
                              finalAfterStale.ScreenState == LocalScreenProbeState.Denied &&
                              !finalAfterStale.CanComplete;

        // 3. Positive WGC Verified + DeviceFoundUnverified enables Ready -> TryCompleteOnboarding persists & enters Running!
        var okStore = new InMemoryStore();
        using var okCoord = new PermissionOnboardingCoordinator(
            okStore,
            (_, _) => Task.FromResult(new LocalAccessProbeResult(
                LocalScreenProbeState.Verified,
                LocalMicrophoneProbeState.DeviceFoundUnverified,
                "ok")));
        OnboardingSnapshot readySnap = await okCoord.VerifyPermissionsAsync(includeScreen: true).ConfigureAwait(false);
        bool completed = okCoord.TryCompleteOnboarding(out OnboardingSnapshot runningSnap);
        bool positiveFlowOk = readySnap.Step == OnboardingStep.Ready &&
                              readySnap.CanComplete &&
                              completed &&
                              runningSnap.Step == OnboardingStep.Running &&
                              !runningSnap.ShouldPresentOnStartup &&
                              okStore.State is { Completed: true, VoiceSkippedForTextOnly: false };

        check(startsWelcome && unavailableCannotComplete && staleDiscarded && positiveFlowOk,
            $"v1.80 #138: positive WGC Ready gate (unavailBlocked={unavailableCannotComplete}), generation fence ({staleDiscarded}), Verified->Running ({positiveFlowOk})");
    }

    private static async Task TestMicrophoneDenialHonestyRecoveryAndTextOnlySkipAsync(Action<bool, string> check)
    {
        // P1 #3: Enumerating a default mic NEVER clears a confirmed WASAPI 0x80070005 denial;
        // ONLY ReportLiveMicrophoneCaptureStarted clears Denied -> CaptureVerified and recovers Running!
        var store = new InMemoryStore { State = new OnboardingPersistedState(1, Completed: true, VoiceSkippedForTextOnly: false) };
        int recoveryCount = 0;
        using var coord = new PermissionOnboardingCoordinator(
            store,
            (_, _) => Task.FromResult(new LocalAccessProbeResult(
                LocalScreenProbeState.Verified,
                LocalMicrophoneProbeState.DeviceFoundUnverified,
                "enum only")));
        coord.RecoveryRequested += _ => Interlocked.Increment(ref recoveryCount);

        OnboardingSnapshot revSnap = coord.ReportRuntimeRevocation(OnboardingPermissionKind.Microphone, "mic denied");
        bool enteredRecovery = revSnap.Step == OnboardingStep.Recovery &&
                               revSnap.MissingPermissions == OnboardingPermissionKind.Microphone &&
                               Volatile.Read(ref recoveryCount) == 1;

        // Re-verify returns DeviceFoundUnverified -> MUST keep MicrophoneState == Denied!
        OnboardingSnapshot afterEnum = await coord.VerifyPermissionsAsync(includeScreen: true).ConfigureAwait(false);
        bool enumDidNotClearDenial = afterEnum.MicrophoneState == LocalMicrophoneProbeState.Denied &&
                                     afterEnum.Step == OnboardingStep.Recovery &&
                                     afterEnum.MissingPermissions.HasFlag(OnboardingPermissionKind.Microphone);

        // Real CaptureStarted clears denial and recovers Running cleanly!
        OnboardingSnapshot afterLiveCap = coord.ReportLiveMicrophoneCaptureStarted();
        bool captureClearedDenial = afterLiveCap.MicrophoneState == LocalMicrophoneProbeState.CaptureVerified &&
                                    afterLiveCap.Step == OnboardingStep.Running &&
                                    afterLiveCap.MissingPermissions == OnboardingPermissionKind.None;

        // Text-only skip clears ONLY Microphone (leaves Screen untouched) and persists VoiceSkippedForTextOnly!
        var skipStore = new InMemoryStore();
        using var skipCoord = new PermissionOnboardingCoordinator(
            skipStore,
            (_, _) => Task.FromResult(new LocalAccessProbeResult(
                LocalScreenProbeState.Verified,
                LocalMicrophoneProbeState.Denied,
                "mic denied")));
        _ = await skipCoord.VerifyPermissionsAsync(includeScreen: true).ConfigureAwait(false);
        OnboardingSnapshot skipped = skipCoord.SkipVoiceForTextOnly();
        bool textOnlyWorks = skipped.VoiceSkippedForTextOnly &&
                             skipped.ScreenState == LocalScreenProbeState.Verified &&
                             skipped.Step == OnboardingStep.Ready &&
                             skipped.CanComplete &&
                             skipStore.State is { VoiceSkippedForTextOnly: true };

        // Conversation-only mode satisfies Screen via SkippedConversationOnly without requiring WGC
        skipCoord.ReportScreenAccessModeChanged(screenAccessEnabled: false);
        bool convOnlyOk = skipCoord.Snapshot.ScreenState == LocalScreenProbeState.SkippedConversationOnly;

        check(enteredRecovery && enumDidNotClearDenial && captureClearedDenial && textOnlyWorks && convOnlyOk,
            $"v1.80 #138: mic recovery ({enteredRecovery}), enum preserves Denied ({enumDidNotClearDenial}), CaptureStarted clears ({captureClearedDenial}), text-only skip ({textOnlyWorks}), convOnly ({convOnlyOk})");
    }

    private static void TestAtomicPersistenceBypassAndQuietUpgradeMigration(Action<bool, string> check)
    {
        // 1. Atomic FileOnboardingStateStore: minimal schema, zero orphan .tmp, corrupt JSON fails safely, Reset deletes only onboarding.json
        string tempDir = Path.Combine(Path.GetTempPath(), $"skydive-v180-onboard-{Guid.NewGuid():N}");
        string filePath = Path.Combine(tempDir, "onboarding.json");
        string unrelatedEnv = Path.Combine(tempDir, ".env");
        try
        {
            Directory.CreateDirectory(tempDir);
            File.WriteAllText(unrelatedEnv, "# dummy");
            var fileStore = new FileOnboardingStateStore(filePath);
            fileStore.Save(new OnboardingPersistedState(1, Completed: true, VoiceSkippedForTextOnly: true));
            string rawJson = File.ReadAllText(filePath);
            OnboardingPersistedState? loaded = fileStore.TryLoad();
            bool noTmpLeft = Directory.GetFiles(tempDir, "*.tmp").Length == 0;
            bool minimalSchema = loaded is { Version: 1, Completed: true, VoiceSkippedForTextOnly: true } &&
                                 !rawJson.Contains("ScreenDenied", StringComparison.OrdinalIgnoreCase) &&
                                 !rawJson.Contains("Granted", StringComparison.OrdinalIgnoreCase);

            // Reset clears ONLY onboarding.json, preserving .env!
            using var resetCoord = new PermissionOnboardingCoordinator(
                fileStore,
                (_, _) => Task.FromResult(new LocalAccessProbeResult(LocalScreenProbeState.Verified, LocalMicrophoneProbeState.DeviceFoundUnverified, "ok")));
            OnboardingSnapshot afterReset = resetCoord.ResetOnboarding();
            bool resetPreservedUserFiles = afterReset.Step == OnboardingStep.Welcome &&
                                           !File.Exists(filePath) &&
                                           File.Exists(unrelatedEnv);

            // Corrupt JSON fails cleanly to null -> Welcome (never crashes)
            File.WriteAllText(filePath, "{corrupt json");
            bool corruptSafe = fileStore.TryLoad() is null;

            // Existing user artifact migration: quiet Running without startup popup!
            File.Delete(filePath);
            bool detectedExisting = FileOnboardingStateStore.HasExistingUserArtifacts(tempDir);
            using var existingCoord = new PermissionOnboardingCoordinator(
                fileStore,
                (_, _) => Task.FromResult(new LocalAccessProbeResult(LocalScreenProbeState.Verified, LocalMicrophoneProbeState.DeviceFoundUnverified, "ok")),
                hasExistingUserArtifacts: () => FileOnboardingStateStore.HasExistingUserArtifacts(tempDir));
            bool quietUpgrade = detectedExisting &&
                                existingCoord.Snapshot.Step == OnboardingStep.Running &&
                                !existingCoord.Snapshot.ShouldPresentOnStartup;

            // 2. Bypassed coordinator (QA / SKYDIVE_SKIP_ONBOARDING=1 / test harness) NEVER touches store or raises RecoveryRequested!
            var guardStore = new ThrowingStore();
            int bypassedRecoveries = 0;
            using var bypassed = new PermissionOnboardingCoordinator(
                guardStore,
                (_, _) => Task.FromResult(new LocalAccessProbeResult(LocalScreenProbeState.Verified, LocalMicrophoneProbeState.DeviceFoundUnverified, "ok")),
                bypassRequested: true);
            bypassed.RecoveryRequested += _ => Interlocked.Increment(ref bypassedRecoveries);
            _ = bypassed.ReportRuntimeRevocation(OnboardingPermissionKind.Screen);
            _ = bypassed.ResetOnboarding();
            bool bypassIsolated = bypassed.Snapshot.IsBypassed &&
                                  !bypassed.Snapshot.ShouldPresentOnStartup &&
                                  Volatile.Read(ref bypassedRecoveries) == 0 &&
                                  SkydiveEnvConfig.ResolveSkipOnboarding(k => k == SkydiveEnvConfig.SkipOnboardingEnvVar ? "1" : null) &&
                                  !SkydiveEnvConfig.ResolveSkipOnboarding(_ => null);

            check(noTmpLeft && minimalSchema && resetPreservedUserFiles && corruptSafe && quietUpgrade && bypassIsolated,
                $"v1.80 #138: atomic store ({noTmpLeft}/{minimalSchema}), reset preserves .env ({resetPreservedUserFiles}), corrupt safe ({corruptSafe}), quiet upgrade ({quietUpgrade}), bypass isolated ({bypassIsolated})");
        }
        finally
        {
            try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    private static async Task TestEditorFocusAndImeComposingBlocksUnconfirmedPartialIdleRunAsync(Action<bool, string> check)
    {
        // #190 P1: When IsTextComposingProvider returns true (user typing / IME composing in HUD Draft),
        // an unconfirmed live Partial returning Idle.Run MUST NOT adopt a turn (0 LLM calls),
        // whereas once composing ends (or on an authoritative Final) the turn executes cleanly!
        int modelCalls = 0;
        var model = new SimpleModel(_ =>
        {
            Interlocked.Increment(ref modelCalls);
            return Task.FromResult("say \"OK\"\ndone\n");
        });
        using var session = new AgentSession(
            model,
            SkydiveWireProtocol.Default,
            new SimpleDesktop(),
            new SimpleOverlay(),
            NullTelemetrySink.Instance,
            new SimpleArchive(),
            new SimpleMemory(),
            new AgentSessionOptions { EnableInterCommandPacing = false, VoiceHoldEnabled = false });

        bool composing = true;
        session.IsTextComposingProvider = () => composing;
        session.VoiceRouterOverrideForTesting = (_, _, _) => Task.FromResult(
            new VoiceRouterVerdict(SemanticVoiceRouteDecision.Run, new Dictionary<SemanticVoiceRouteDecision, double>(), 0.0));

        session.OnVoiceSessionStarted();
        session.OnVoiceSpeechStarted("u-ime-1");
        session.OnVoicePartialTranscript("打开计算器", "u-ime-1", Near, identityVerified: true);
        await session.VoiceCoordinatorForTesting.WhenIdle.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
        bool blockedWhileComposing = Volatile.Read(ref modelCalls) == 0 && !session.HasActiveTurn;

        // Authoritative Final still runs cleanly!
        composing = false;
        AgentTurnReport? finalRep = await session.HandleVoiceFinalTranscriptAsync("打开计算器", Near, "u-ime-1").ConfigureAwait(false);
        bool ranOnFinal = finalRep is { Completed: true } && Volatile.Read(ref modelCalls) == 1;

        check(blockedWhileComposing && ranOnFinal,
            $"v1.80 #190: IsTextComposingProvider blocks unconfirmed Partial Idle.Run ({blockedWhileComposing}) and allows confirmed Final ({ranOnFinal})");

        // R1 P1 #4 + P1 #5 + P1 #6 + P1 #7 regressions:
        // (a) P1 #4: InvalidateScreenVerification revokes prior positive Verified evidence on display/session switch!
        var dispCoord = new PermissionOnboardingCoordinator(
            new InMemoryStore(),
            (_, _) => Task.FromResult(new LocalAccessProbeResult(LocalScreenProbeState.Verified, LocalMicrophoneProbeState.DeviceFoundUnverified, "ok")));
        _ = await dispCoord.VerifyPermissionsAsync(includeScreen: true).ConfigureAwait(false);
        bool readyBeforeSwitch = dispCoord.Snapshot.CanComplete;
        dispCoord.InvalidateScreenVerification();
        bool revokedAfterSwitch = dispCoord.Snapshot.ScreenState == LocalScreenProbeState.Unknown &&
                                  !dispCoord.Snapshot.CanComplete &&
                                  dispCoord.Snapshot.Step == OnboardingStep.Permissions;

        // (b) P1 #5: SkippedBusy preserves confirmed Microphone Denied & Recovery step (never overwrites with Unavailable)!
        var busyCoord = new PermissionOnboardingCoordinator(
            new InMemoryStore { State = new OnboardingPersistedState(1, Completed: true, VoiceSkippedForTextOnly: false) },
            (_, _) => Task.FromResult(new LocalAccessProbeResult(LocalScreenProbeState.Unknown, LocalMicrophoneProbeState.Unknown, "busy", SkippedBusy: true)));
        busyCoord.ReportRuntimeRevocation(OnboardingPermissionKind.Microphone, "denied");
        _ = await busyCoord.VerifyPermissionsAsync(includeScreen: true).ConfigureAwait(false);
        bool busyPreservedDenied = busyCoord.Snapshot.MicrophoneState == LocalMicrophoneProbeState.Denied &&
                                   busyCoord.Snapshot.Step == OnboardingStep.Recovery &&
                                   busyCoord.Snapshot.MissingPermissions.HasFlag(OnboardingPermissionKind.Microphone);

        // (c) R2 P1 #6: True post-postHost late IsTextComposing flip inside StartRunFromIdleAsync (returns false for
        //     IngestPartial CaptureState + preHost + postHost, then flips true on StartRunFromIdleAsync check!):
        //     - Case 1 (composing only): 0 LLM calls, NO bogus active Plan, AND earlier Wait + Partial segments stay intact in _feed!
        //     - Case 2 (composing + mute in the gap): _feed stays empty (ZERO resurrection after mute!)!
        int lateCalls = 0;
        int composingChecks = 0;
        using var lateSession = new AgentSession(
            new SimpleModel(_ => { Interlocked.Increment(ref lateCalls); return Task.FromResult("say \"OK\"\ndone\n"); }),
            SkydiveWireProtocol.Default,
            new SimpleDesktop(),
            new SimpleOverlay(),
            NullTelemetrySink.Instance,
            new SimpleArchive(),
            new SimpleMemory(),
            new AgentSessionOptions { EnableInterCommandPacing = false, VoiceHoldEnabled = false });
        // Calls: 1=IngestPartial.CaptureState, 2=preHost.CaptureState, 3=postHost.CaptureState -> all false;
        // call 4+ inside StartRunFromIdleAsync -> flips true (exercising the real transactional non-adoption path!)
        lateSession.IsTextComposingProvider = () => Interlocked.Increment(ref composingChecks) >= 4;
        lateSession.VoiceRouterOverrideForTesting = (_, _, _) => Task.FromResult(
            new VoiceRouterVerdict(SemanticVoiceRouteDecision.Run, new Dictionary<SemanticVoiceRouteDecision, double>(), 0.0));
        lateSession.OnVoiceSessionStarted();
        lateSession.OnVoiceSpeechStarted("u-late-ime");
        lateSession.OnVoicePartialTranscript("帮我查一下", "u-late-ime", Near, identityVerified: true);
        await lateSession.VoiceCoordinatorForTesting.WhenIdle.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
        bool lateRejectedAndRolledBack =
            Volatile.Read(ref composingChecks) >= 4 &&
            Volatile.Read(ref lateCalls) == 0 &&
            !lateSession.HasActiveTurn &&
            string.IsNullOrEmpty(lateSession.VoiceCoordinatorForTesting.ActivePlanGoal) &&
            lateSession.VoiceCoordinatorForTesting.PendingFeedText.Contains("帮我查一下", StringComparison.Ordinal);

        // Case 2: Mute simultaneously with late composing inside StartRunFromIdleAsync -> ZERO resurrection in _feed!
        int muteComposingChecks = 0;
        using var muteLateSession = new AgentSession(
            new SimpleModel(_ => Task.FromResult("say \"OK\"\ndone\n")),
            SkydiveWireProtocol.Default,
            new SimpleDesktop(),
            new SimpleOverlay(),
            NullTelemetrySink.Instance,
            new SimpleArchive(),
            new SimpleMemory(),
            new AgentSessionOptions { EnableInterCommandPacing = false, VoiceHoldEnabled = false });
        muteLateSession.IsTextComposingProvider = () =>
        {
            if (Interlocked.Increment(ref muteComposingChecks) == 4)
            {
                muteLateSession.OnVoiceMutedChanged(true);
                return true;
            }
            return Volatile.Read(ref muteComposingChecks) >= 4;
        };
        muteLateSession.VoiceRouterOverrideForTesting = (_, _, _) => Task.FromResult(
            new VoiceRouterVerdict(SemanticVoiceRouteDecision.Run, new Dictionary<SemanticVoiceRouteDecision, double>(), 0.0));
        muteLateSession.OnVoiceSessionStarted();
        muteLateSession.OnVoiceSpeechStarted("u-late-mute");
        muteLateSession.OnVoicePartialTranscript("不要复活这句话", "u-late-mute", Near, identityVerified: true);
        await muteLateSession.VoiceCoordinatorForTesting.WhenIdle.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
        bool lateMuteNoResurrect =
            !muteLateSession.HasActiveTurn &&
            string.IsNullOrEmpty(muteLateSession.VoiceCoordinatorForTesting.ActivePlanGoal) &&
            string.IsNullOrEmpty(muteLateSession.VoiceCoordinatorForTesting.PendingFeedText);

        // (d) P1 #7: settings.json and vfs/ directories are recognized as existing user artifacts!
        string migRoot1 = Path.Combine(Path.GetTempPath(), $"skydive-mig-settings-{Guid.NewGuid():N}");
        string migRoot2 = Path.Combine(Path.GetTempPath(), $"skydive-mig-vfs-{Guid.NewGuid():N}");
        bool recognizedCanonicalPaths;
        try
        {
            Directory.CreateDirectory(migRoot1);
            File.WriteAllText(Path.Combine(migRoot1, "settings.json"), "{}");
            Directory.CreateDirectory(Path.Combine(migRoot2, "vfs"));
            recognizedCanonicalPaths = FileOnboardingStateStore.HasExistingUserArtifacts(migRoot1) &&
                                       FileOnboardingStateStore.HasExistingUserArtifacts(migRoot2);
        }
        finally
        {
            try { if (Directory.Exists(migRoot1)) Directory.Delete(migRoot1, true); } catch { }
            try { if (Directory.Exists(migRoot2)) Directory.Delete(migRoot2, true); } catch { }
        }

        check(readyBeforeSwitch && revokedAfterSwitch && busyPreservedDenied && lateRejectedAndRolledBack && lateMuteNoResurrect && recognizedCanonicalPaths,
            $"v1.80 R1/R2 P1s: displayRevoke={readyBeforeSwitch}/{revokedAfterSwitch}, busyKeepsDenied={busyPreservedDenied}, lateImeTransactional={lateRejectedAndRolledBack}, lateMuteNoResurrect={lateMuteNoResurrect}, canonicalUpgradePaths={recognizedCanonicalPaths}");
    }

    private sealed class InMemoryStore : IOnboardingStateStore
    {
        public OnboardingPersistedState? State { get; set; }
        public OnboardingPersistedState? TryLoad() => State;
        public void Save(OnboardingPersistedState state) => State = state;
        public void Delete() => State = null;
    }

    private sealed class ThrowingStore : IOnboardingStateStore
    {
        public OnboardingPersistedState? TryLoad() => throw new InvalidOperationException("Bypassed coordinator must not read store.");
        public void Save(OnboardingPersistedState state) => throw new InvalidOperationException("Bypassed coordinator must not write store.");
        public void Delete() => throw new InvalidOperationException("Bypassed coordinator must not delete store.");
    }

    private sealed class SimpleModel(Func<ModelTurnRequest, Task<string>> fn) : IAgentModelClient
    {
        private ulong _gen;
        public ulong? ReserveResponseGeneration() => Interlocked.Increment(ref _gen);
        public async Task<ModelTurnOutcome> StreamTurnAsync(ModelTurnRequest request, Action<string> onTextDelta, CancellationToken ct)
        {
            string text = await fn(request).ConfigureAwait(false);
            onTextDelta(text);
            return new ModelTurnOutcome(text, "r1", "completed", CompletedCleanly: true, ResponseGeneration: Volatile.Read(ref _gen));
        }
        public void ResetConversation() { }
    }

    private sealed class SimpleDesktop : IDesktopEnvironment
    {
        public string ActiveAppName => "TestApp";
        public string ActiveWindowTitle => "TestWin";
        public IReadOnlyList<string> HeldInputs => [];
        public CursorSpeedPreset CursorSpeed { get; set; } = CursorSpeedPreset.Fast;
        public uint GetLastInputTick() => 1;
        public Task<bool> RestoreExternalFocusAsync(CancellationToken ct) => Task.FromResult(true);
        public Task<string> InspectFocusedUiAsync(CancellationToken ct) => Task.FromResult(string.Empty);
        public Task<CapturedFrame> CaptureScreenAsync(bool highDetail, PixelRect? roiOnFullImage, CancellationToken ct) =>
            Task.FromResult(new CapturedFrame(1, DateTimeOffset.UtcNow, [0xFF, 0xD8, 0xFF, 0xD9], 1000, 1000, new PixelRect(0, 0, 1000, 1000), 1, 1, "TestApp", "TestWin", true));
        public Task<(CapturedFrame Frame, bool Changed, bool Settled)> WaitForSettleAsync(CapturedFrame baseline, int maxWaitMs, CancellationToken ct) =>
            Task.FromResult((baseline, true, true));
        public Task<ToolExecutionResult> ExecuteDesktopActionAsync(WireCommand command, CapturedFrame activeFrame, DesktopPixel? anchoredPixel, (double X, double Y)? anchoredImagePoint, CancellationToken ct) =>
            Task.FromResult(ToolExecutionResult.Success("{\"ok\":true}", visualChange: true, mutatesDesktop: true));
        public Task<int> ReleaseAllHeldInputsAsync() => Task.FromResult(0);
        public Task<IReadOnlyList<WindowDescriptor>> ListWindowsAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<WindowDescriptor>>([]);
    }

    private sealed class SimpleOverlay : IOverlayPresenter
    {
        public Task<ToolExecutionResult> ApplyOverlayAsync(WireCommand command, CapturedFrame? activeFrame, CancellationToken ct) =>
            Task.FromResult(ToolExecutionResult.Success("{\"ok\":true}"));
        public Task ShowAgentCursorAsync(DesktopPixel pixel, bool clickPulse, CancellationToken ct) => Task.CompletedTask;
        public Task HideAgentCursorAsync(CancellationToken ct) => Task.CompletedTask;
        public string DescribeVisibleOverlays() => "none";
    }

    private sealed class SimpleArchive : IScreenArchive
    {
        private int _seq;
        public int RecordFrame(byte[] jpegBytes, int width, int height, string app, string windowTitle, string trigger, string? note = null) => Interlocked.Increment(ref _seq);
        public IReadOnlyList<ArchivedFrameInfo> QueryList(string? filter = null) => [];
        public IReadOnlyList<FrameAttachment> RecallFrames(RecallScreenAction query) => [];
    }

    private sealed class SimpleMemory : IMemoryStore
    {
        public string ReadMemory(string? fileName = null) => string.Empty;
        public string PatchMemory(string fileName, string content, string mode) => string.Empty;
    }
}
