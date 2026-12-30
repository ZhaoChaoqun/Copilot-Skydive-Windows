using System.Collections.Concurrent;
using System.Text.Json;

namespace Skydive.Core.Tests;

/// <summary>
/// Regression tests for Windows v1.23.0 (macOS North Star PR #108, PR #109, PR #110):
/// - PR #109: semantic overlay reconciliation (512/48/16 caps, cross-source key isolation),
///   1-point/zero-span ink dot geometry, and taskbar-safe FloatingLabelLayoutResolver clamping.
/// - PR #108: interrupted ink gesture sealing vs lone pen-down discard, inactiveInkTool diagnostics,
///   cross-display active canvas gesture migration, and provisional 3-stage VisualProgress handoff.
/// - PR #110: visible canvases &amp; desktop ink prompt guidance.
/// </summary>
internal static class V123OverlayInkCaptureTests
{
    public static async Task RunAsync(Action<bool, string> check)
    {
        // 1. PR #109: OverlayCollectionReconciler canonical z-order, 512/48/16 deterministic suffix cap & cross-source key isolation
        {
            var rawShapes = new List<(DrawnShapeSemanticKey Key, int Value)>();
            for (int i = 0; i < 600; i++)
                rawShapes.Add((DrawnShapeSemanticKey.Create($"s{i}", null, 1), i));
            // Update s100 at the end -> canonical z-order moves s100 to top, cap keeps latest 512
            rawShapes.Add((DrawnShapeSemanticKey.Create("s100", null, 1), 999));

            var reconciled1 = OverlayCollectionReconciler.Reconcile(rawShapes, static x => x.Key, OverlayCollectionReconciler.MaxDrawnShapes);
            var reconciled2 = OverlayCollectionReconciler.Reconcile(reconciled1, static x => x.Key, OverlayCollectionReconciler.MaxDrawnShapes);

            bool capAndIdempotent = reconciled1.Count == 512 &&
                                    reconciled1[^1].Key.ShapeId == "s100" &&
                                    reconciled1[^1].Value == 999 &&
                                    reconciled1.SequenceEqual(reconciled2);

            var kDraw = FloatingLabelSemanticKey.Create(FloatingLabelSource.Drawing, "same", null, 1);
            var kInk = FloatingLabelSemanticKey.Create(FloatingLabelSource.Ink, "same", null, 1);
            var crossSource = OverlayCollectionReconciler.Reconcile(
                new[] { (kDraw, "d"), (kInk, "i") },
                static x => x.Item1,
                OverlayCollectionReconciler.MaxFloatingLabels);

            check(capAndIdempotent && kDraw != kInk && crossSource.Count == 2 &&
                  OverlayCollectionReconciler.MaxDrawnShapes == 512 &&
                  OverlayCollectionReconciler.MaxFloatingLabels == 48 &&
                  OverlayCollectionReconciler.MaxGlassPlatters == 16,
                "v1.23 PR109: OverlayCollectionReconciler enforces 512/48/16 deterministic suffix caps, canonical z-order, and cross-source (Drawing vs Ink) key isolation");
        }

        // 2. PR #109: InkPenGeometryResolver 1-point & zero-span (<0.5) circular dots + centered screenBounds
        {
            var single = InkPenGeometryResolver.Resolve([(100.0, 200.0)], lineWidth: 6.0, scaleFactor: 1.0);
            var zeroSpan = InkPenGeometryResolver.Resolve([(100.0, 200.0), (100.2, 200.2)], lineWidth: 1.0, scaleFactor: 1.0);
            var path = InkPenGeometryResolver.Resolve([(100.0, 200.0), (105.0, 200.0)], lineWidth: 4.0, scaleFactor: 1.0);
            var dotBounds2x = InkPenGeometryResolver.ComputeScreenBounds([(100.0, 200.0)], lineWidth: 5.0, scaleFactor: 2.0);

            check(single.Kind == InkPenGeometryKind.Dot && Math.Abs(single.Diameter - 6.0) < 0.001 &&
                  zeroSpan.Kind == InkPenGeometryKind.Dot && Math.Abs(zeroSpan.Diameter - 2.0) < 0.001 &&
                  path.Kind == InkPenGeometryKind.Path &&
                  Math.Abs(dotBounds2x.Left - 95.0) < 0.001 && Math.Abs(dotBounds2x.Top - 195.0) < 0.001 &&
                  Math.Abs(dotBounds2x.Width - 10.0) < 0.001 && Math.Abs(dotBounds2x.Height - 10.0) < 0.001,
                "v1.23 PR109: InkPenGeometryResolver renders 1-point & zero-span strokes as dots (min diameter 2.0) with centered DPI-scaled screenBounds");
        }

        // 3. PR #109: FloatingLabelLayoutResolver & InkCloseHitTester clamp above bottom taskbar (rcWork) and intersect platter edges
        {
            var display = new OverlayRect(0, 0, 1920, 1080);
            var workArea = new OverlayRect(0, 0, 1920, 1032); // 48px bottom Windows taskbar
            var platter = new OverlayRect(1500, 880, 420, 180); // platter extending right to screen edge
            var layout = FloatingLabelLayoutResolver.ResolveLayout(
                text: "This is a long desktop annotation near the Windows taskbar that must lift above rcWork cleanly.",
                rawX: 1520,
                rawY: 1055,
                fontSize: 18,
                backgroundEnabled: true,
                anchorTopLeft: true,
                displayBounds: display,
                workAreaBounds: workArea,
                clampToDesktopInsets: true,
                topInset: 0,
                platterRects: [platter],
                scaleFactor: 1.0);

            var desc = new InkCloseLabelDescriptor("lbl_tb", "Bottom pill", 1520, 1055, 18, BackgroundEnabled: true, AnchorTopLeft: true, Source: FloatingLabelSource.Ink);
            var hitBounds = InkCloseHitTester.EstimatedLabelBounds(desc, display, scaleFactor: 1.0, workAreaBounds: workArea, platterBounds: [platter]);
            var closeCenter = InkCloseHitTester.CloseButtonCenter(hitBounds, display, scaleFactor: 1.0, workAreaBounds: workArea);

            check(layout.EstimatedRect.Bottom <= workArea.Bottom - 11.5 &&
                  layout.EstimatedRect.Right <= workArea.Right &&
                  hitBounds.Bottom <= workArea.Bottom - 11.5 &&
                  closeCenter.Y <= workArea.Bottom - 12.0,
                "v1.23 PR109: FloatingLabelLayoutResolver & InkCloseHitTester clamp desktop labels and hover-close button strictly inside taskbar-safe workArea");
        }

        // 4. PR #108: InkLayerEngine seals drawn paths, discards lone pen-downs, distinguishes inactiveInkTool, and migrates open canvas gestures
        {
            var ink = new InkLayerEngine(1280, 720) { ActiveDisplayHandle = 1 };

            // 4a. Lone pen-down is discarded on CancelActiveTools
            var loneDown = ink.Execute(new InkCommandRequest(InkToolKind.Pen, InkGestureKind.Down, [new InkPoint(100, 100)], Color: "red", Size: 4, Id: "lone1"));
            var loneCancel = ink.CancelActiveTools();
            bool loneDiscardedOk = loneDown.ActiveStroke is not null &&
                                   loneCancel.HadActiveGesture &&
                                   !loneCancel.HasCommittedStrokes &&
                                   loneCancel.SealedStrokes.Count == 0 &&
                                   loneCancel.DiscardedStrokeIds.Contains("lone1") &&
                                   ink.Strokes.Count == 0;

            // 4b. Multi-point active stroke is SEALED on CancelActiveTools
            ink.Execute(new InkCommandRequest(InkToolKind.Pen, InkGestureKind.Down, [new InkPoint(100, 100)], Color: "blue", Size: 4, Id: "drawn1"));
            ink.Execute(new InkCommandRequest(InkToolKind.Pen, InkGestureKind.Move, [new InkPoint(220, 180)], Color: "blue", Size: 4));
            var drawnCancel = ink.CancelActiveTools();
            bool drawnSealedOk = drawnCancel.HadActiveGesture &&
                                 drawnCancel.HasCommittedStrokes &&
                                 drawnCancel.SealedStrokes.Count == 1 &&
                                 drawnCancel.SealedStrokes[0].Id == "drawn1" &&
                                 ink.Strokes.Any(s => s.Id == "drawn1" && s.Points.Count == 2);

            // 4c. Transient position-only bg move cleared without false HadActiveGesture!
            ink.Execute(new InkCommandRequest(InkToolKind.Bg, InkGestureKind.Move, [new InkPoint(300, 300)]));
            var bgPosOnlyCancel = ink.CancelActiveTools();
            bool bgPosQuiet = !bgPosOnlyCancel.HadActiveGesture && bgPosOnlyCancel.HasCommittedStrokes;

            // 4d. Unified inactiveInkTool diagnostics across bg up & pen/eraser/selection move/up
            bool bgUpThrows = false;
            bool penUpThrowsActionable = false;
            bool wrongToolThrowsMismatch = false;
            try { ink.Execute(new InkCommandRequest(InkToolKind.Bg, InkGestureKind.Up, [])); }
            catch (AssistantException ex) { bgUpThrows = ex.Message.Contains("No active ink stroke to lift", StringComparison.Ordinal); }

            try { ink.Execute(new InkCommandRequest(InkToolKind.Pen, InkGestureKind.Up, [])); }
            catch (AssistantException ex) { penUpThrowsActionable = ex.Message.Contains("Start a new gesture with absolute coordinates", StringComparison.Ordinal); }

            ink.Execute(new InkCommandRequest(InkToolKind.Pen2, InkGestureKind.Down, [new InkPoint(150, 150)], CanvasId: "board1", Id: "open_mig"));
            try { ink.Execute(new InkCommandRequest(InkToolKind.Pen, InkGestureKind.Up, [])); }
            catch (AssistantException ex) { wrongToolThrowsMismatch = ex.Message.Contains("pen was not down; pen2 was active", StringComparison.Ordinal); }

            // 4e. MigrateCanvasInk migrates open active gesture across displays (Display 1 -> Display 2) with remapped coordinates!
            ink.MigrateCanvasInk("board1", new OverlayRect(100, 100, 200, 200), new OverlayRect(300, 200, 200, 200), toDisplayHandle: 2);
            bool leftDisplay1 = ink.ActiveTool is null;
            ink.ActiveDisplayHandle = 2;
            var migratedCommit = ink.Execute(new InkCommandRequest(InkToolKind.Pen2, InkGestureKind.Up, [new InkPoint(400, 300)]));
            bool migratedOk = leftDisplay1 &&
                              migratedCommit.CommittedStroke is { Id: "open_mig", Points.Count: 2 } &&
                              Math.Abs(migratedCommit.CommittedStroke.Points[0].X - 350.0) < 0.01 &&
                              Math.Abs(migratedCommit.CommittedStroke.Points[0].Y - 250.0) < 0.01;

            check(loneDiscardedOk && drawnSealedOk && bgPosQuiet && bgUpThrows && penUpThrowsActionable && wrongToolThrowsMismatch && migratedOk,
                "v1.23 PR108: InkLayerEngine seals drawn paths, discards lone pen-downs, clears transient state quietly, emits inactiveInkTool errors, and migrates open canvas gestures across displays");
        }

        // 5. PR #108: AgentSession VisualProgress prevents voice replay, preserves provisional handoff across rollback, clears on completion, and seals open ink ONLY on error abort
        {
            var observedUserTexts = new ConcurrentQueue<string>();
            var turn1Drew = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseTurn1 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var overlay = new V123TrackingOverlay();
            var model = new V123ScriptedModel(
                async (req, ct) =>
                {
                    observedUserTexts.Enqueue(req.UserText);
                    // Stream ink pen down + move (open gesture!) then block until voice barge-in interrupts!
                    return "ink pen down 100,100\nink pen move 200,200\n";
                },
                (req, _) =>
                {
                    observedUserTexts.Enqueue(req.UserText);
                    throw new IOException("Transient transport drop before commit");
                },
                (req, _) =>
                {
                    observedUserTexts.Enqueue(req.UserText);
                    return Task.FromResult("say \"Finished after rollback\"\ndone\n");
                },
                (req, _) =>
                {
                    observedUserTexts.Enqueue(req.UserText);
                    return Task.FromResult("say \"Clean turn\"\ndone\n");
                });
            // Hold turn 1 inside step 2 (continuation) after step 1 drew pen down + move!
            model.SetTurnHook(1, async (req, ct) =>
            {
                observedUserTexts.Enqueue(req.UserText);
                turn1Drew.TrySetResult();
                await releaseTurn1.Task.WaitAsync(ct);
                return "done\n";
            });

            using var session = new AgentSession(
                model,
                SkydiveWireProtocol.Default,
                new V123Desktop(),
                overlay,
                new V123Telemetry(),
                new V123Archive(),
                new V123Memory(),
                new AgentSessionOptions { EnableInterCommandPacing = false, MaxStepsPerTurn = 4 });

            session.OnVoiceSessionStarted();
            session.OnVoiceSpeechStarted("u001");
            session.OnVoiceSpeechStopped(itemId: "u001");
            Task<AgentTurnReport?> t1 = session.HandleVoiceFinalTranscriptAsync("Draw a flower", itemId: "u001");
            await turn1Drew.Task.WaitAsync(TimeSpan.FromSeconds(3));

            // Voice barge-in while Turn 1 already drew -> PR #120 cooperative voice steering keeps Turn 1 alive,
            // MUST NOT coalesce/replay "Draw a flower", delivers one-shot "Interrupted drawing:", and on transport drop
            // rolls back while preserving provisional visual summary into Turn 3!
            session.VoiceRouterOverrideForTesting = (inp, _, _) => Task.FromResult(
                new VoiceRouterVerdict(
                    inp.State == VoiceRouterState.Running
                        ? SemanticVoiceRouteDecision.Redirect
                        : SemanticVoiceRouteDecision.Run,
                    new Dictionary<SemanticVoiceRouteDecision, double>(),
                    0.0));
            session.OnVoiceSpeechStarted("u002");
            session.OnVoiceSpeechStopped(itemId: "u002");
            var t2 = await session.HandleVoiceFinalTranscriptAsync("Make it bigger", itemId: "u002");
            session.VoiceRouterOverrideForTesting = null;
            releaseTurn1.TrySetResult();
            var t1Report = await t1;

            bool survivedRollback = !string.IsNullOrEmpty(session.PendingVisualSummaryForTesting);

            // Turn 3 succeeds -> receives surviving "Interrupted drawing:" and does NOT contain "Draw a flower" replay in user prompt,
            // then normal completion clears PendingVisualSummary so Turn 4 receives ZERO stale notice!
            session.OnVoiceSpeechStarted("u003");
            session.OnVoiceSpeechStopped(itemId: "u003");
            var t3 = await session.HandleVoiceFinalTranscriptAsync("Add petals", itemId: "u003");
            bool clearedAfterNormalDone = session.PendingVisualSummaryForTesting is null;

            var t4 = await session.SubmitTurnAsync("Thanks", fromVoice: false);

            var texts = observedUserTexts.ToArray();
            string turn2Prompt = texts.Length >= 3 ? texts[2] : string.Empty;
            string turn3Prompt = texts.Length >= 4 ? texts[3] : string.Empty;
            string turn4Prompt = texts.Length >= 5 ? texts[4] : string.Empty;

            bool noVoiceReplay = !turn2Prompt.Contains("[Earlier unexecuted voice]", StringComparison.OrdinalIgnoreCase) &&
                                 turn2Prompt.Contains("Make it bigger", StringComparison.Ordinal) &&
                                 !turn2Prompt.EndsWith("Draw a flower", StringComparison.Ordinal);
            bool deliveredToT2AndSurvivedToT3 =
                turn2Prompt.Contains("Interrupted drawing:", StringComparison.Ordinal) &&
                turn2Prompt.Contains("Drawing paused. Ink is preserved.", StringComparison.Ordinal) &&
                turn3Prompt.Contains("Interrupted drawing:", StringComparison.Ordinal);
            bool absentInT4 = !turn4Prompt.Contains("Interrupted drawing:", StringComparison.Ordinal);

            check(t2 is null && t1Report is not null && !t1Report.Completed && survivedRollback &&
                  t3 is { Completed: true } && clearedAfterNormalDone &&
                  t4 is { Completed: true } && noVoiceReplay && deliveredToT2AndSurvivedToT3 && absentInT4,
                "v1.23 PR108: VisualProgress prevents voice replay after drawing, preserves provisional handoff across rollback, and clears on normal completion");
        }

        // 6. PR #108 R1 P1: Runtime failure inside streamed liveOverlayChain short-circuits trailing `ink pen up`,
        //    seals open gesture at 2 pts (NOT 3!), and injects ink.gesture_paused recovery diagnostic!
        {
            var errOverlay = new V123TrackingOverlay();
            var contInputs = new List<string>();
            var errModel = new V123ScriptedModel(
                (_, _) => Task.FromResult("ink pen down 100,100\nink pen move 160,160\nink pen2 up\nink pen up 240,240\n"),
                (req, _) =>
                {
                    contInputs.Add(req.UserText);
                    return Task.FromResult("say \"Recovered\"\ndone\n");
                });
            using var errSession = new AgentSession(
                errModel,
                SkydiveWireProtocol.Default,
                new V123Desktop(),
                errOverlay,
                new V123Telemetry(),
                new V123Archive(),
                new V123Memory(),
                new AgentSessionOptions { EnableInterCommandPacing = false, MaxStepsPerTurn = 4 });
            var errReport = await errSession.SubmitTurnAsync("Sketch", fromVoice: false);
            bool trailingUpBlocked = errOverlay.CommittedStrokePointCount == 2;
            bool pausedNoticeDelivered = contInputs.Count == 1 &&
                                         contInputs[0].Contains("ink.gesture_paused", StringComparison.Ordinal) &&
                                         contInputs[0].Contains("No ink tool remains active", StringComparison.Ordinal) &&
                                         !errOverlay.HasActiveInkTool &&
                                         errOverlay.HasCommittedInkStrokes;
            check(errReport.Completed && trailingUpBlocked && pausedNoticeDelivered,
                "v1.23 PR108 R1 P1: liveOverlayChain short-circuits trailing ink commands after runtime failure, seals open gesture, and injects ink.gesture_paused");
        }

        {
            var model = new V123ScriptedModel((_, _) =>
                Task.FromResult("ink pen down id=trace 10,20\nclear id trace\nclear id miss\n"));
            using var session = new AgentSession(model, SkydiveWireProtocol.Default, new V123Desktop(),
                new V123TrackingOverlay(), new V123Telemetry(), new V123Archive(), new V123Memory(),
                new AgentSessionOptions { EnableInterCommandPacing = false, MaxStepsPerTurn = 3 });
            int confirmed = -1;
            model.SetTurnHook(1, (_, _) =>
            {
                confirmed = session.ActiveEffectLedgerForTesting?.ConfirmedCount ?? -1;
                return Task.FromResult("done\n");
            });
            var report = await session.SubmitTurnAsync("Remove the mark", fromVoice: false);
            check(report.Completed && confirmed == 2,
                $"Only the drawing and matching clear count as visual effects, not a miss (confirmed={confirmed})");
        }

        // 7. PR #110: System prompt directs model to check visible canvases/desktop ink & never click decorations/title bar
        {
            string prompt = SkydiveWireProtocol.Default.BuildSystemPrompt(
                ["move", "click", "canvas", "draw_shape", "label", "platter", "say", "done"], 1056, 704);
            check(prompt.Contains("floating canvases, glass platters, and committed desktop drawings", StringComparison.OrdinalIgnoreCase) &&
                  prompt.Contains("Check existing marks and text before drawing", StringComparison.OrdinalIgnoreCase) &&
                  prompt.Contains("never click your Canvas title bar", StringComparison.OrdinalIgnoreCase),
                "v1.23 PR110: BuildSystemPrompt instructs model that canvases & desktop ink are visible in screenshots and must not be clicked");
        }
    }

    private sealed class V123TrackingOverlay : IOverlayPresenter
    {
        private readonly InkLayerEngine _ink = new(1280, 720);
        public bool HasActiveInkTool => _ink.ActiveTool.HasValue;
        public bool HasCommittedInkStrokes => _ink.HasCommittedStrokes;
        public int CommittedStrokePointCount => _ink.Strokes.LastOrDefault()?.Points.Count ?? 0;
        public void CancelActiveInkTools() => _ = _ink.CancelActiveTools();
        public CancelActiveInkOutcome CancelActiveInkToolsWithOutcome()
        {
            var r = _ink.CancelActiveTools();
            return new CancelActiveInkOutcome(r.HadActiveGesture, r.HasCommittedStrokes);
        }

        public Task<ToolExecutionResult> ApplyOverlayAsync(WireCommand command, CapturedFrame? activeFrame, CancellationToken ct)
        {
            if (command.Action is ClearOverlayAction { TargetId: { } id } clear)
            {
                int removed = _ink.RemoveStrokeById(id, clear.CanvasId, null) ? 1 : 0;
                return Task.FromResult(ToolExecutionResult.Success(JsonSerializer.Serialize(new { ok = true, removed })));
            }
            if (command.Action is DrawShapeAction shape && InkLayerEngine.TryParsePenTool(shape.Kind, out var tool))
            {
                var pts = shape.InkPoints ?? shape.Points.Select(static p => new InkPoint(p.X, p.Y)).ToArray();
                var res = _ink.Execute(new InkCommandRequest(tool, shape.Gesture, pts, shape.Color, shape.StrokeWidth, shape.Speed, shape.Id, shape.Group, shape.CanvasId));
                return Task.FromResult(ToolExecutionResult.Success(JsonSerializer.Serialize(new { ok = true, summary = res.Summary })));
            }
            return Task.FromResult(ToolExecutionResult.Success("{\"ok\":true}"));
        }

        public Task ShowAgentCursorAsync(DesktopPixel pixel, bool clickPulse, CancellationToken ct) => Task.CompletedTask;
        public Task HideAgentCursorAsync(CancellationToken ct) => Task.CompletedTask;
        public string DescribeVisibleOverlays() => string.Empty;
    }

    private sealed class V123ScriptedModel(params Func<ModelTurnRequest, CancellationToken, Task<string>>[] steps) : IAgentModelClient
    {
        private readonly Dictionary<int, Func<ModelTurnRequest, CancellationToken, Task<string>>> _hooks = [];
        private int _callIdx;
        public void SetTurnHook(int callIndex, Func<ModelTurnRequest, CancellationToken, Task<string>> fn) => _hooks[callIndex] = fn;

        public async Task<ModelTurnOutcome> StreamTurnAsync(ModelTurnRequest request, Action<string> onTextDelta, CancellationToken ct)
        {
            int idx = Interlocked.Increment(ref _callIdx) - 1;
            Func<ModelTurnRequest, CancellationToken, Task<string>> fn = _hooks.TryGetValue(idx, out var hooked)
                ? hooked
                : steps[Math.Min(idx - _hooks.Keys.Count(k => k < idx), steps.Length - 1)];
            string wire = await fn(request, ct);
            onTextDelta(wire);
            return new ModelTurnOutcome(wire, $"resp-v123-{idx}", "completed", true);
        }

        public void ResetConversation() => _callIdx = 0;
    }

    private sealed class V123Desktop : IDesktopEnvironment
    {
        public string ActiveAppName => "TestApp";
        public string ActiveWindowTitle => "TestWindow";
        public IReadOnlyList<string> HeldInputs => [];
        public uint GetLastInputTick() => 1;
        public Task<bool> RestoreExternalFocusAsync(CancellationToken ct) => Task.FromResult(true);
        public Task<CapturedFrame> CaptureScreenAsync(bool highDetail, PixelRect? roiOnFullImage, CancellationToken ct) =>
            Task.FromResult(new CapturedFrame(1, DateTimeOffset.UtcNow, [0xFF, 0xD8, 0xFF, 0xD9], 1056, 704, new PixelRect(0, 0, 1920, 1080), 101, 1, ActiveAppName, ActiveWindowTitle));
        public Task<(CapturedFrame Frame, bool Changed, bool Settled)> WaitForSettleAsync(CapturedFrame baseline, int maxWaitMs, CancellationToken ct) =>
            Task.FromResult((baseline, true, true));
        public Task<ToolExecutionResult> ExecuteDesktopActionAsync(WireCommand command, CapturedFrame activeFrame, DesktopPixel? anchoredPixel, (double X, double Y)? anchoredImagePoint, CancellationToken ct) =>
            Task.FromResult(ToolExecutionResult.Success("{\"ok\":true}", visualChange: true, mutatesDesktop: true));
        public Task<int> ReleaseAllHeldInputsAsync() => Task.FromResult(0);
        public Task<IReadOnlyList<WindowDescriptor>> ListWindowsAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<WindowDescriptor>>([]);
    }

    private sealed class V123Telemetry : ITelemetrySink
    {
        private long _utt;
        public string? TelemetryDirectory => null;
        public string AllocateUtteranceId() => TelemetryLogger.FormatUtteranceId(Interlocked.Increment(ref _utt));
        public void RecordEvent(string eventName, int turnId, IReadOnlyDictionary<string, object?>? fields = null) { }
        public string? SaveFrame(int turnId, int step, string tag, byte[] jpegBytes) => null;
        public string? GenerateHtmlReport() => null;
    }

    private sealed class V123Archive : IScreenArchive
    {
        public int RecordFrame(byte[] jpeg, int w, int h, string app, string title, string trigger, string summary) => 1;
        public IReadOnlyList<ArchivedFrameInfo> QueryList(string? filter = null) => [];
        public IReadOnlyList<FrameAttachment> RecallFrames(RecallScreenAction query) => [];
    }

    private sealed class V123Memory : IMemoryStore
    {
        public string ReadMemory(string? fileName = null) => string.Empty;
        public string PatchMemory(string fileName, string content, string mode) => "ok";
    }
}
