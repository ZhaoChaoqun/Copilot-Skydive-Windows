using Skydive.Core;

namespace Skydive.Core.Tests;

/// <summary>
/// Focused v1.20 regression suite covering:
/// - Windows 11 reused SearchHost HWND foreground focus verification (live demo Turn 1/5 fix);
/// - Idempotent `hotkey search` reuse (Ctrl+A + Backspace instead of toggling Win+S closed), policy/held-input guards,
///   and per-key focus loss abort (macOS PR #80);
/// - `Escape` pass-through without clearing verification, `TextAction` keeping reused focus verification alive for
///   trailing `press return`, and clearing stale reused focus at continuation boundaries (macOS PR #80);
/// - `AgentSession.EvaluateUnverifiedTransitionAtDone` independent budgets (`SearchLauncherUnresolved`,
///   `TrailingSoftSleep`) + end-to-end `[Transition recheck]` prompt &amp; telemetry (macOS PR #80);
/// - `BlossomStatusPillLayout` tight contact-shadow-in-bounds invariants (macOS PR #79);
/// - Prompt guidance for `sleep+done`, Search idempotency, and `hotkey show_desktop`.
/// </summary>
internal static class V120SearchTransitionAndShadowTests
{
    public static async Task RunAsync(Action<bool, string> check)
    {
        TestWindows11ReusedSearchHostForegroundFocus(check);
        await TestIdempotentSearchReuseAndGuardsAsync(check);
        await TestEscapePassthroughAndReusedFocusScopingAsync(check);
        await TestTransitionRecheckBudgetsAndEndToEndAsync(check);
        TestBlossomStatusPillShadowInvariantsAndPromptGuidance(check);
    }

    private static void TestWindows11ReusedSearchHostForegroundFocus(Action<bool, string> check)
    {
        // Pre-warmed Windows 11 SearchHost HWND (9001) exists before Win+S (unfocused);
        // after Win+S, Windows 11 focuses that exact same HWND (9001) -> MUST PASS!
        var preUnfocused = new SearchLauncherWindowSnapshot(
            new HashSet<nint>(),
            new HashSet<nint>([9001]),
            QueryFocus: null);
        var postFocusedSameHwnd = new SearchLauncherWindowSnapshot(
            new HashSet<nint>(),
            new HashSet<nint>([9001]),
            QueryFocus: new SearchLauncherQueryFocus(9001));
        var postStillUnfocusedSameHwnd = new SearchLauncherWindowSnapshot(
            new HashSet<nint>(),
            new HashSet<nint>([9001]),
            QueryFocus: null);

        // Reused query focus (preSnapshot.QueryFocus != null): passes only if exact same window still holds focus.
        var preReused = new SearchLauncherWindowSnapshot(
            new HashSet<nint>(),
            new HashSet<nint>([9001]),
            QueryFocus: new SearchLauncherQueryFocus(9001));
        var postDifferentFocus = new SearchLauncherWindowSnapshot(
            new HashSet<nint>(),
            new HashSet<nint>([9001, 9002]),
            QueryFocus: new SearchLauncherQueryFocus(9002));
        var postLostFocus = new SearchLauncherWindowSnapshot(
            new HashSet<nint>(),
            new HashSet<nint>([9001]),
            QueryFocus: null);

        check(
            SessionCaptureCoordinator.IsSearchLauncherVisibleAfterHotkey(preUnfocused, postFocusedSameHwnd) &&
            !SessionCaptureCoordinator.IsSearchLauncherVisibleAfterHotkey(preUnfocused, postStillUnfocusedSameHwnd) &&
            !SessionCaptureCoordinator.IsSearchLauncherVisibleAfterHotkey(null, postFocusedSameHwnd) &&
            SessionCaptureCoordinator.IsSearchLauncherVisibleAfterHotkey(preReused, postFocusedSameHwnd) &&
            !SessionCaptureCoordinator.IsSearchLauncherVisibleAfterHotkey(preReused, postDifferentFocus) &&
            !SessionCaptureCoordinator.IsSearchLauncherVisibleAfterHotkey(preReused, postLostFocus),
            "v1.20 PR80+Win11: SearchHost reused-HWND foreground focus passes fresh Win+S, preSnapshot==null fails closed even when focused, and reused focus requires exact HWND match");
    }

    private static async Task TestIdempotentSearchReuseAndGuardsAsync(Action<bool, string> check)
    {
        var focusedSnap = new SearchLauncherWindowSnapshot(
            new HashSet<nint>(),
            new HashSet<nint>([9001]),
            QueryFocus: new SearchLauncherQueryFocus(9001));

        // 1. Happy path: already-focused Search executes Ctrl+A + Backspace instead of toggling Win+S, then types + submits.
        var desktop = new V120FakeDesktop
        {
            SnapshotProvider = () => (true, focusedSnap)
        };
        var model = new V120ScriptedModel(
            (_, _) => Task.FromResult("hotkey search\ntext Chrome\npress return\n"),
            (_, _) => Task.FromResult("say \"Opened Chrome\"\ndone\n"));

        using (var session = CreateSession(model, desktop, NullTelemetrySink.Instance))
        {
            var report = await session.SubmitTurnAsync("Open Chrome", fromVoice: false);
            bool replacedToggleWithClear = desktop.ExecutedRawLines.SequenceEqual(
                ["hotkey ctrl+a", "press backspace", "text Chrome", "press return"]);
            bool allStepsTargetBound = desktop.FocusedTargetHwnds.SequenceEqual([9001, 9001, 9001, 9001]);
            check(report.Completed && replacedToggleWithClear && allStepsTargetBound,
                "v1.20 PR80: idempotent hotkey search reuses focused Windows Search via ctrl+a + backspace and binds expectedTargetHwnd across ctrl+a, backspace, text, and press return");
        }

        int snapshots = 0;
        var freshSearch = new V120FakeDesktop
        {
            SnapshotProvider = () => (true, ++snapshots switch
            {
                1 => SearchLauncherWindowSnapshot.Empty,
                2 => focusedSnap,
                _ => focusedSnap with { QueryFocus = new SearchLauncherQueryFocus(9002) }
            })
        };
        var freshModel = new V120ScriptedModel(
            (_, _) => Task.FromResult("hotkey search\ntext Chrome\npress enter\n"),
            (_, _) => Task.FromResult("say \"Focus changed\"\ndone\n"));
        using (var session = CreateSession(freshModel, freshSearch, NullTelemetrySink.Instance))
        {
            await session.SubmitTurnAsync("Search for Chrome", false);
            check(freshSearch.ExecutedRawLines.SequenceEqual(["hotkey search", "text Chrome"]) &&
                  freshSearch.FocusedTargetHwnds.SequenceEqual([9001]),
                "Fresh Search pins the first verified query HWND and rejects a replacement query before Enter");
        }

        foreach (string launch in new[] { "press search", "hotkey lwin+s" })
        {
            var noQuery = new V120FakeDesktop { SnapshotProvider = () => (true, SearchLauncherWindowSnapshot.Empty) };
            var aliasModel = new V120ScriptedModel(
                (_, _) => Task.FromResult($"{launch}\ntext Notes\npress return\n"),
                (_, _) => Task.FromResult("say \"Blocked\"\ndone\n"));
            using var session = CreateSession(aliasModel, noQuery, NullTelemetrySink.Instance);
            await session.SubmitTurnAsync("Search for Notes", false);
            check(noQuery.ExecutedRawLines.SequenceEqual([launch]),
                $"Search alias {launch} cannot type or submit unless the query opens");
        }

        foreach (bool replaced in new[] { true, false })
        {
            int probes = 0;
            bool nextRound = false;
            var split = new V120FakeDesktop
            {
                SnapshotProvider = () => (true, ++probes == 1 ? SearchLauncherWindowSnapshot.Empty :
                    nextRound && replaced ? focusedSnap with { QueryFocus = new SearchLauncherQueryFocus(9002) } : focusedSnap)
            };
            var splitModel = new V120ScriptedModel(
                (_, _) => Task.FromResult("hotkey search\ntext Cal\n"),
                (_, _) =>
                {
                    nextRound = true;
                    return Task.FromResult(replaced ? "press return\n" : "hotkey ctrl+a\ntext Calendar\npress return\n");
                },
                (_, _) => Task.FromResult("say \"Done\"\ndone\n"));
            using var session = CreateSession(splitModel, split, NullTelemetrySink.Instance);
            await session.SubmitTurnAsync("Complete the search", false);
            check(replaced
                    ? split.ExecutedRawLines.SequenceEqual(["hotkey search", "text Cal"])
                    : split.FocusedTargetHwnds.SequenceEqual([9001, 9001, 9001, 9001]) && split.ExecutedRawLines[^1] == "press return",
                $"Search retains the verified query owner across continuations and refinement (replaced={replaced})");
        }

        // 2. Policy guard: CheckHotkeyPolicy blocking `search` must block reuse before emitting Ctrl+A!
        var blockedDesktop = new V120FakeDesktop
        {
            SnapshotProvider = () => (true, focusedSnap),
            HotkeyPolicyOverride = chord => chord.Equals("search", StringComparison.OrdinalIgnoreCase)
                ? ToolExecutionResult.Failure("qa.sandbox_blocked", "Blocked search in QA sandbox.")
                : null
        };
        var blockedModel = new V120ScriptedModel(
            (_, _) => Task.FromResult("hotkey search\ntext Secret\n"),
            (_, _) => Task.FromResult("say \"Blocked\"\ndone\n"));
        using (var session = CreateSession(blockedModel, blockedDesktop, NullTelemetrySink.Instance))
        {
            var report = await session.SubmitTurnAsync("Try search", fromVoice: false);
            check(report.Completed && blockedDesktop.ExecutedRawLines.Count == 0,
                "v1.20 PR80: idempotent hotkey search preserves CheckHotkeyPolicy/QA sandbox gate before substituting ctrl+a");
        }

        // 3. HeldInputs guard: active held inputs block idempotent Search reuse before emitting ctrl+a!
        var heldDesktop = new V120FakeDesktop
        {
            SnapshotProvider = () => (true, focusedSnap),
            HeldInputs = ["left"]
        };
        var heldModel = new V120ScriptedModel(
            (_, _) => Task.FromResult("hotkey search\ntext Secret\n"),
            (_, _) => Task.FromResult("say \"Blocked held\"\ndone\n"));
        using (var session = CreateSession(heldModel, heldDesktop, NullTelemetrySink.Instance))
        {
            var report = await session.SubmitTurnAsync("Search while holding mouse", fromVoice: false);
            check(report.Completed && heldDesktop.ExecutedRawLines.Count == 0,
                "v1.20 PR80: idempotent hotkey search blocks reuse while HeldInputs are active");
        }

        // 4. Mid-clear focus loss: Search loses focus between Ctrl+A and Backspace -> stops before Backspace and aborts trailing text!
        int snapCalls = 0;
        var lostFocusDesktop = new V120FakeDesktop
        {
            SnapshotProvider = () =>
            {
                snapCalls++;
                // Call 1: preflight; Call 2: before ctrl+a (still focused); Call 3+: focus lost!
                return snapCalls <= 2
                    ? (true, focusedSnap)
                    : (true, new SearchLauncherWindowSnapshot(new HashSet<nint>(), new HashSet<nint>([9001]), QueryFocus: null));
            }
        };
        var lostModel = new V120ScriptedModel(
            (_, _) => Task.FromResult("hotkey search\ntext Secret\n"),
            (_, _) => Task.FromResult("say \"Stopped safely\"\ndone\n"));
        using (var session = CreateSession(lostModel, lostFocusDesktop, NullTelemetrySink.Instance))
        {
            var report = await session.SubmitTurnAsync("Retype query", fromVoice: false);
            check(report.Completed &&
                  lostFocusDesktop.ExecutedRawLines.SequenceEqual(["hotkey ctrl+a"]) &&
                  lostFocusDesktop.FocusedTargetHwnds.SequenceEqual([9001]),
                "v1.20 PR80: idempotent hotkey search dispatches via ExecuteFocusedTargetKeyAsync(expectedHwnd), revalidates before Backspace, and stops on focus loss");
        }
    }

    private static async Task TestEscapePassthroughAndReusedFocusScopingAsync(Action<bool, string> check)
    {
        // 1. Escape passes through pending verification WITHOUT authorizing trailing text when Search failed to open!
        var closedSnap = SearchLauncherWindowSnapshot.Empty;
        var escDesktop = new V120FakeDesktop { SnapshotProvider = () => (true, closedSnap) };
        var escModel = new V120ScriptedModel(
            (_, _) => Task.FromResult("hotkey search\npress escape\ntext ShouldNotLeak\n"),
            (_, _) => Task.FromResult("say \"Escaped safely\"\ndone\n"));
        using (var session = CreateSession(escModel, escDesktop, NullTelemetrySink.Instance))
        {
            var report = await session.SubmitTurnAsync("Dismiss failed search", fromVoice: false);
            check(report.Completed && escDesktop.ExecutedRawLines.SequenceEqual(["hotkey search", "press escape"]),
                "v1.20 PR80: press escape passes through pending Search verification without authorizing trailing text");
        }

        // 2. Reused query focus keeps verification armed after `text` so trailing `press return` aborts if focus drops before submit!
        var focusedSnap = new SearchLauncherWindowSnapshot(
            new HashSet<nint>(),
            new HashSet<nint>([9001]),
            QueryFocus: new SearchLauncherQueryFocus(9001));
        int probeCount = 0;
        var submitGuardDesktop = new V120FakeDesktop
        {
            SnapshotProvider = () =>
            {
                probeCount++;
                // Calls 1..3: preflight + ctrl+a + backspace; Call 4: text verification (pass); Call 5+: return verification (lost focus!)
                return probeCount <= 4
                    ? (true, focusedSnap)
                    : (true, new SearchLauncherWindowSnapshot(new HashSet<nint>(), new HashSet<nint>([9001]), QueryFocus: null));
            }
        };
        var submitGuardModel = new V120ScriptedModel(
            (_, _) => Task.FromResult("hotkey search\ntext Notes\npress return\n"),
            (_, _) => Task.FromResult("say \"Submit aborted\"\ndone\n"));
        using (var session = CreateSession(submitGuardModel, submitGuardDesktop, NullTelemetrySink.Instance))
        {
            var report = await session.SubmitTurnAsync("Search Notes", fromVoice: false);
            check(
                report.Completed &&
                submitGuardDesktop.ExecutedRawLines.SequenceEqual(["hotkey ctrl+a", "press backspace", "text Notes"]),
                "v1.20 PR80: reused Search query focus remains armed after text so trailing press return aborts when focus drops");
        }

        // 3. Reused query focus is cleared at response boundary (next continuation batch can press keys freely in opened app).
        bool searchStillOpen = true;
        var boundaryDesktop = new V120FakeDesktop
        {
            SnapshotProvider = () => searchStillOpen
                ? (true, focusedSnap)
                : (true, SearchLauncherWindowSnapshot.Empty)
        };
        var boundaryModel = new V120ScriptedModel(
            (_, _) => Task.FromResult("hotkey search\ntext Notepad\n"),
            (_, _) =>
            {
                searchStillOpen = false;
                return Task.FromResult("press down\n");
            },
            (_, _) => Task.FromResult("say \"Done\"\ndone\n"));
        using (var session = CreateSession(boundaryModel, boundaryDesktop, NullTelemetrySink.Instance))
        {
            var report = await session.SubmitTurnAsync("Continue after reused search", fromVoice: false);
            check(
                report.Completed &&
                boundaryDesktop.ExecutedRawLines.Contains("press down"),
                "v1.20 PR80: stale reused Search query focus clears at response boundary instead of blocking next batch");
        }
    }

    private static async Task TestTransitionRecheckBudgetsAndEndToEndAsync(Action<bool, string> check)
    {
        var emptyChecked = new HashSet<AgentSession.TransitionRecheckKind>();

        // Pure evaluator: unresolved Search (no return) + done -> SearchLauncherUnresolved
        WireCommand[] searchNoReturn =
        [
            new(1, "hotkey search", "hotkey", new HotkeyAction("search")),
            new(2, "sleep 250", "sleep", new SleepAction(250, Hard: false)),
            new(3, "text 2048", "text", new TextAction("2048")),
            new(4, "done", "done", new DoneAction())
        ];
        var rSearch = AgentSession.EvaluateUnverifiedTransitionAtDone(
            searchNoReturn, emptyChecked, anyFailed: false, batchTruncated: false,
            hasSayReply: false, isExplicitCancelOrStopUtterance: false, () => false);

        // Pure evaluator: click + trailing soft sleep + done -> TrailingSoftSleep; hard sleep -> null; say reply -> null; cancel -> null
        WireCommand[] clickSoftSleepDone =
        [
            new(1, "click", "click", new ClickAction("left")),
            new(2, "sleep 800", "sleep", new SleepAction(800, Hard: false)),
            new(3, "done", "done", new DoneAction())
        ];
        WireCommand[] clickHardSleepDone =
        [
            new(1, "click", "click", new ClickAction("left")),
            new(2, "sleep 800 hard", "sleep", new SleepAction(800, Hard: true)),
            new(3, "done", "done", new DoneAction())
        ];
        var rSoft = AgentSession.EvaluateUnverifiedTransitionAtDone(
            clickSoftSleepDone, emptyChecked, false, false, false, false, () => false);
        var rHard = AgentSession.EvaluateUnverifiedTransitionAtDone(
            clickHardSleepDone, emptyChecked, false, false, false, false, () => false);
        var rWithSay = AgentSession.EvaluateUnverifiedTransitionAtDone(
            clickSoftSleepDone, emptyChecked, false, false, hasSayReply: true, false, () => false);
        var rCancel = AgentSession.EvaluateUnverifiedTransitionAtDone(
            clickSoftSleepDone, emptyChecked, false, false, false, isExplicitCancelOrStopUtterance: true, () => false);

        // Independent budgets: consuming SearchLauncherUnresolved still allows TrailingSoftSleep once, then neither!
        var searchConsumed = new HashSet<AgentSession.TransitionRecheckKind> { AgentSession.TransitionRecheckKind.SearchLauncherUnresolved };
        var rSearchSecond = AgentSession.EvaluateUnverifiedTransitionAtDone(
            searchNoReturn, searchConsumed, false, false, false, false, () => true);
        var rSoftStillAllowed = AgentSession.EvaluateUnverifiedTransitionAtDone(
            clickSoftSleepDone, searchConsumed, false, false, false, false, () => false);

        // Pure evaluator: hangup bypasses EvaluateUnverifiedTransitionAtDone
        WireCommand[] clickSoftSleepHangup =
        [
            new(1, "click", "click", new ClickAction("left")),
            new(2, "sleep 800", "sleep", new SleepAction(800, Hard: false)),
            new(3, "hangup", "done", new DoneAction(IsHangup: true))
        ];
        var rHangup = AgentSession.EvaluateUnverifiedTransitionAtDone(
            clickSoftSleepHangup, emptyChecked, false, false, false, false, () => false);
        bool hangupTerminates = !AgentSession.ShouldContinueAfterResponse(
            clickSoftSleepHangup, SkydiveWireProtocol.Default, anyFailed: false, batchTruncated: false);

        check(
            rSearch == AgentSession.TransitionRecheckKind.SearchLauncherUnresolved &&
            rSoft == AgentSession.TransitionRecheckKind.TrailingSoftSleep &&
            rHard is null &&
            rWithSay is null &&
            rCancel is null &&
            rHangup is null &&
            hangupTerminates &&
            rSearchSecond is null &&
            rSoftStillAllowed == AgentSession.TransitionRecheckKind.TrailingSoftSleep,
            "v1.20 PR80: EvaluateUnverifiedTransitionAtDone enforces independent per-turn budgets, bypasses hard sleep / say / hangup / explicit cancel, and hangup terminates cleanly");

        // End-to-end 1: `hold left + click + sleep 50 + done` releases HeldInputs on done, discards stale sleep attachment,
        // captures a fresh post-batch recheck frame (distinct capture count), and emits turn.unverified_transition_recheck!
        var events = new List<(string Event, Dictionary<string, object?> Fields)>();
        var desktop = new V120FakeDesktop { HeldInputs = ["left"] };
        var model = new V120ScriptedModel(
            (_, _) => Task.FromResult("move 100,100\nclick\nsleep 50\ndone\n"),
            (_, _) => Task.FromResult("say \"Verified\"\ndone\n"));
        using (var session = CreateSession(model, desktop, new V120Telemetry(events)))
        {
            var report = await session.SubmitTurnAsync("Open settings", fromVoice: false);
            bool loggedRecheck = events.Any(e => e.Event == "turn.unverified_transition_recheck" &&
                                                 Equals(e.Fields["reason"], "trailing_soft_sleep") &&
                                                 Equals(e.Fields["recheck_index"], 1));
            bool sentRecheckPrompt = model.UserTexts.Count >= 2 &&
                                     model.UserTexts[1].Contains("[Transition recheck]", StringComparison.Ordinal);
            bool attachedSingleFreshFrame = model.ImageCounts.Count >= 2 &&
                                            model.ImageCounts[1] == 1 &&
                                            desktop.CaptureCount >= 2 &&
                                            model.LastImageFirstBytes.Count >= 2 &&
                                            model.LastImageFirstBytes[1] != model.LastImageFirstBytes[0];
            bool releasedHeldOnDone = desktop.ReleaseAllCalls >= 1 && desktop.HeldInputs.Count == 0;
            check(report.Completed && loggedRecheck && sentRecheckPrompt && attachedSingleFreshFrame && releasedHeldOnDone,
                "v1.20 PR80: end-to-end sleep+done releases HeldInputs immediately, replaces pre-done attachments with 1 fresh recheck frame, and logs turn.unverified_transition_recheck");
        }

        // End-to-end 2: Windows 11 pre-warmed SearchHost (OverlayWindowHandles=[9001], QueryFocus=null after press return)
        // does NOT falsely fire SearchLauncherUnresolved on `hotkey search -> text App -> press return -> done`!
        int win11Probe = 0;
        var win11Events = new List<(string Event, Dictionary<string, object?> Fields)>();
        var win11Desktop = new V120FakeDesktop
        {
            SnapshotProvider = () =>
            {
                win11Probe++;
                // Call 1: preflight (unfocused pre-warmed 9001); Calls 2-3: focused during text & return; Call 4+: closed back to unfocused 9001!
                return win11Probe is 2 or 3
                    ? (true, new SearchLauncherWindowSnapshot(new HashSet<nint>(), new HashSet<nint>([9001]), new SearchLauncherQueryFocus(9001)))
                    : (true, new SearchLauncherWindowSnapshot(new HashSet<nint>(), new HashSet<nint>([9001]), QueryFocus: null));
            }
        };
        var win11Model = new V120ScriptedModel(
            (_, _) => Task.FromResult("hotkey search\ntext Calc\npress return\ndone\n"),
            (_, _) => Task.FromResult("say \"Opened\"\ndone\n"));
        using (var session = CreateSession(win11Model, win11Desktop, new V120Telemetry(win11Events)))
        {
            var report = await session.SubmitTurnAsync("Open Calc", fromVoice: false);
            bool noFalseSearchRecheck = !win11Events.Any(e => e.Event == "turn.unverified_transition_recheck" &&
                                                              Equals(e.Fields["reason"], "search_unresolved"));
            check(report.Completed && noFalseSearchRecheck,
                "v1.20 PR80+Win11: background pre-warmed SearchHost HWND after press return does not falsely fire search_unresolved transition recheck");
        }
    }

    private static void TestBlossomStatusPillShadowInvariantsAndPromptGuidance(Action<bool, string> check)
    {
        bool shadowWithinPad =
            BlossomStatusPillLayout.IsShadowWithinPadding() &&
            BlossomStatusPillLayout.PillShadowBottomReach == 7.5 &&
            BlossomStatusPillLayout.PillShadowHorizontalReach == 6.0 &&
            BlossomStatusPillLayout.PanelPadY == 12.0 &&
            BlossomStatusPillLayout.PanelPadX == 16.0 &&
            BlossomStatusPillLayout.GapBelowBlossom == 8.0 &&
            !BlossomStatusPillLayout.IsShadowWithinPadding(padX: 4.0, padY: 12.0) &&
            !BlossomStatusPillLayout.IsShadowWithinPadding(padX: 16.0, padY: 6.0);

        string prompt = SkydiveWireProtocol.Default.BuildSystemPrompt(
            SkydiveWireProtocol.Default.SupportedToolNames, 1056, 704);
        bool hasPromptRules =
            prompt.Contains("NEVER pair trailing `sleep` with `done`", StringComparison.Ordinal) &&
            prompt.Contains("one `press escape` clears a non-empty query", StringComparison.Ordinal) &&
            prompt.Contains("hotkey show_desktop", StringComparison.Ordinal) &&
            prompt.Contains("do not ask what to draw", StringComparison.Ordinal);

        check(shadowWithinPad && hasPromptRules,
            "v1.20 PR79+PR80: BlossomStatusPillLayout enforces shadow-in-bounds invariants and Windows prompt covers sleep+done, Search idempotency, and show_desktop");
    }

    private static AgentSession CreateSession(IAgentModelClient model, IDesktopEnvironment desktop, ITelemetrySink telemetry) =>
        new(
            model,
            SkydiveWireProtocol.Default,
            desktop,
            new V120NoopOverlay(),
            telemetry,
            new V120NoopArchive(),
            new V120NoopMemory(),
            new AgentSessionOptions
            {
                EnableInterCommandPacing = false,
                SearchLauncherVerificationTimeoutMs = 40,
                SearchLauncherVerificationPollIntervalMs = 10
            });

    private sealed class V120FakeDesktop : IDesktopEnvironment
    {
        public string ActiveAppName => "TestApp";
        public string ActiveWindowTitle => "TestWindow";
        public IReadOnlyList<string> HeldInputs { get; set; } = [];
        public Func<(bool Active, SearchLauncherWindowSnapshot? Snapshot)>? SnapshotProvider { get; set; }
        public Func<string, ToolExecutionResult?>? HotkeyPolicyOverride { get; set; }
        public List<string> ExecutedRawLines { get; } = [];
        public List<nint> FocusedTargetHwnds { get; } = [];
        public int CaptureCount { get; private set; }
        public int ReleaseAllCalls { get; private set; }

        public (bool Active, SearchLauncherWindowSnapshot? Snapshot) CaptureSearchLauncherSnapshot() =>
            SnapshotProvider is not null ? SnapshotProvider() : (false, null);

        public ToolExecutionResult? CheckHotkeyPolicy(string chord) => HotkeyPolicyOverride?.Invoke(chord);

        public Task<ToolExecutionResult> ExecuteFocusedTargetKeyAsync(
            WireCommand command,
            nint expectedTargetHwnd,
            CapturedFrame activeFrame,
            DesktopPixel? anchoredPixel,
            (double X, double Y)? anchoredImagePoint,
            CancellationToken ct)
        {
            FocusedTargetHwnds.Add(expectedTargetHwnd);
            return ExecuteDesktopActionAsync(command, activeFrame, anchoredPixel, anchoredImagePoint, ct);
        }

        public uint GetLastInputTick() => 1;
        public Task<bool> RestoreExternalFocusAsync(CancellationToken ct) => Task.FromResult(true);

        public Task<CapturedFrame> CaptureScreenAsync(bool highDetail, PixelRect? roiOnFullImage, CancellationToken ct)
        {
            int seq = ++CaptureCount;
            byte[] distinctJpeg = [(byte)(0x10 + seq), 0xD8, 0xFF, 0xD9];
            return Task.FromResult(new CapturedFrame(seq, DateTimeOffset.UtcNow, distinctJpeg, 1056, 704, new PixelRect(0, 0, 1920, 1080), 101, 1, ActiveAppName, ActiveWindowTitle));
        }

        public Task<(CapturedFrame Frame, bool Changed, bool Settled)> WaitForSettleAsync(
            CapturedFrame baseline, int maxWaitMs, CancellationToken ct) =>
            Task.FromResult((baseline, true, true));

        public Task<ToolExecutionResult> ExecuteDesktopActionAsync(
            WireCommand command, CapturedFrame activeFrame, DesktopPixel? anchoredPixel,
            (double X, double Y)? anchoredImagePoint, CancellationToken ct)
        {
            ExecutedRawLines.Add(command.RawLine);
            return Task.FromResult(ToolExecutionResult.Success("{\"ok\":true}", landedPixel: new DesktopPixel(100, 100), landedImagePoint: (100, 100)));
        }

        public Task<int> ReleaseAllHeldInputsAsync()
        {
            ReleaseAllCalls++;
            int count = HeldInputs.Count;
            HeldInputs = [];
            return Task.FromResult(count);
        }

        public Task<IReadOnlyList<WindowDescriptor>> ListWindowsAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<WindowDescriptor>>([]);
    }

    private sealed class V120ScriptedModel(params Func<ModelTurnRequest, CancellationToken, Task<string>>[] turns) : IAgentModelClient
    {
        private int _index;
        public List<string> UserTexts { get; } = [];
        public List<int> ImageCounts { get; } = [];
        public List<byte> LastImageFirstBytes { get; } = [];

        public async Task<ModelTurnOutcome> StreamTurnAsync(ModelTurnRequest request, Action<string> onTextDelta, CancellationToken ct)
        {
            UserTexts.Add(request.UserText);
            ImageCounts.Add(request.Images.Count);
            LastImageFirstBytes.Add(request.Images.Count > 0 && request.Images[^1].Jpeg.Length > 0 ? request.Images[^1].Jpeg[0] : (byte)0);
            int idx = Math.Min(_index++, turns.Length - 1);
            string text = await turns[idx](request, ct);
            onTextDelta(text);
            return new ModelTurnOutcome(text, $"resp-v120-{idx}", "completed", true);
        }

        public void ResetConversation() => _index = 0;
    }

    private sealed class V120Telemetry(List<(string Event, Dictionary<string, object?> Fields)> events) : ITelemetrySink
    {
        public string? TelemetryDirectory => null;
        public void RecordEvent(string eventName, int turnId, IReadOnlyDictionary<string, object?>? fields = null) =>
            events.Add((eventName, fields is null ? [] : new Dictionary<string, object?>(fields)));
        public string? SaveFrame(int turnId, int step, string tag, byte[] jpegBytes) => null;
        public string? GenerateHtmlReport() => null;
    }

    private sealed class V120NoopOverlay : IOverlayPresenter
    {
        public Task<ToolExecutionResult> ApplyOverlayAsync(WireCommand command, CapturedFrame? activeFrame, CancellationToken ct) =>
            Task.FromResult(ToolExecutionResult.Success("{\"ok\":true}"));
        public Task ShowAgentCursorAsync(DesktopPixel pixel, bool clickPulse, CancellationToken ct) => Task.CompletedTask;
        public Task HideAgentCursorAsync(CancellationToken ct) => Task.CompletedTask;
        public string DescribeVisibleOverlays() => string.Empty;
    }

    private sealed class V120NoopArchive : IScreenArchive
    {
        public int RecordFrame(byte[] jpeg, int w, int h, string app, string title, string trigger, string summary) => 1;
        public IReadOnlyList<ArchivedFrameInfo> QueryList(string? filter = null) => [];
        public IReadOnlyList<FrameAttachment> RecallFrames(RecallScreenAction query) => [];
    }

    private sealed class V120NoopMemory : IMemoryStore
    {
        public string ReadMemory(string? fileName = null) => string.Empty;
        public string PatchMemory(string fileName, string content, string mode) => "ok";
    }
}
