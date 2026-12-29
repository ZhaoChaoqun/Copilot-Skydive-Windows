using System.Runtime.CompilerServices;
using Skydive.Core;

namespace Skydive.Core.Tests;

internal static class V132InkClusterPlatterClearTests
{
    public static async Task RunAsync(Action<bool, string> check)
    {
        TestSpatialInkClustering(check);
        TestHitTestPriorityActiveTargetAndEdgeInset(check);
        TestDoubleEscapeDetector(check);
        TestInkLayerDesktopClearPreservingCanvas(check);
        await TestAgentSessionClearAndDoubleEscapeAsync(check);
    }

    private static void TestSpatialInkClustering(Action<bool, string> check)
    {
        var display = new OverlayRect(0, 0, 1920, 1080);

        // 1. Transitive Union-Find chaining within 36pt gap + distant stroke stays separate
        var s1 = new InkCloseShapeDescriptor(
            "ink_a", null, new OverlayRect(100, 100, 60, 4), DisplayHandle: 1, IsPenStroke: true,
            Points: [new OverlayPoint(100, 102), new OverlayPoint(160, 102)], StrokeWidth: 4);
        var s2 = new InkCloseShapeDescriptor(
            "ink_b", null, new OverlayRect(188, 100, 60, 4), DisplayHandle: 1, IsPenStroke: true,
            Points: [new OverlayPoint(188, 102), new OverlayPoint(248, 102)], StrokeWidth: 4); // gap = 28pt <= 36pt
        var s3 = new InkCloseShapeDescriptor(
            "ink_c", null, new OverlayRect(276, 100, 60, 4), DisplayHandle: 1, IsPenStroke: true,
            Points: [new OverlayPoint(276, 102), new OverlayPoint(336, 102)], StrokeWidth: 4); // gap from s2 = 28pt <= 36pt
        var farStroke = new InkCloseShapeDescriptor(
            "ink_far", null, new OverlayRect(600, 100, 60, 4), DisplayHandle: 1, IsPenStroke: true,
            Points: [new OverlayPoint(600, 102), new OverlayPoint(660, 102)], StrokeWidth: 4);

        var clusters = InkCloseHitTester.ClusterInkStrokes([s1, s2, s3, farStroke], scaleFactor: 1.0);
        bool chainOk = clusters.Count == 2 &&
                       clusters[0].StrokeIds.Count == 3 &&
                       clusters[0].StrokeIds.Contains("ink_a") &&
                       clusters[0].StrokeIds.Contains("ink_b") &&
                       clusters[0].StrokeIds.Contains("ink_c") &&
                       clusters[1].StrokeIds.Count == 1 &&
                       clusters[1].StrokeIds[0] == "ink_far";
        check(chainOk, "v1.32 PR#129: ClusterInkStrokes chains nearby pen strokes within 36pt via Union-Find while separating distant strokes");

        // 2. Parallel long diagonals whose AABBs overlap heavily yet exact polyline distance > 36pt MUST NOT merge!
        var diag1 = new InkCloseShapeDescriptor(
            "ink_d1", null, new OverlayRect(100, 100, 400, 400), DisplayHandle: 1, IsPenStroke: true,
            Points: [new OverlayPoint(100, 100), new OverlayPoint(500, 500)], StrokeWidth: 4);
        var diag2 = new InkCloseShapeDescriptor(
            "ink_d2", null, new OverlayRect(180, 100, 400, 400), DisplayHandle: 1, IsPenStroke: true,
            Points: [new OverlayPoint(180, 100), new OverlayPoint(580, 500)], StrokeWidth: 4); // perpendicular distance = 80/sqrt(2) ≈ 56.6pt > 36pt
        var diagClusters = InkCloseHitTester.ClusterInkStrokes([diag1, diag2], scaleFactor: 1.0);
        check(diagClusters.Count == 2,
            "v1.32 PR#129: ClusterInkStrokes uses exact segment-to-segment distance so overlapping-AABB parallel diagonals (>36pt apart) do NOT merge");

        // 3. Multi-display isolation: identical coordinates on Display 1 vs Display 2 NEVER merge
        var disp1Stroke = new InkCloseShapeDescriptor(
            "ink_m1", null, new OverlayRect(100, 100, 40, 4), DisplayHandle: 101, IsPenStroke: true,
            Points: [new OverlayPoint(100, 102), new OverlayPoint(140, 102)], StrokeWidth: 4);
        var disp2Stroke = new InkCloseShapeDescriptor(
            "ink_m2", null, new OverlayRect(100, 100, 40, 4), DisplayHandle: 202, IsPenStroke: true,
            Points: [new OverlayPoint(100, 102), new OverlayPoint(140, 102)], StrokeWidth: 4);
        var multiDispClusters = InkCloseHitTester.ClusterInkStrokes([disp1Stroke, disp2Stroke], scaleFactor: 1.0);
        check(multiDispClusters.Count == 2 &&
              multiDispClusters[0].DisplayHandle == 101 &&
              multiDispClusters[1].DisplayHandle == 202,
            "v1.32 PR#129: ClusterInkStrokes strictly isolates spatial pen clusters per display handle");

        // 4. Empty union-box corner of an L-shaped InkCluster MUST NOT false-hit!
        var lHoriz = new InkCloseShapeDescriptor(
            "ink_l1", null, new OverlayRect(100, 300, 220, 4), DisplayHandle: 1, IsPenStroke: true,
            Points: [new OverlayPoint(100, 302), new OverlayPoint(320, 302)], StrokeWidth: 4);
        var lVert = new InkCloseShapeDescriptor(
            "ink_l2", null, new OverlayRect(100, 100, 4, 200), DisplayHandle: 1, IsPenStroke: true,
            Points: [new OverlayPoint(102, 100), new OverlayPoint(102, 300)], StrokeWidth: 4);
        var emptyCornerHit = InkCloseHitTester.HitTest(new OverlayPoint(280, 130), [lHoriz, lVert], [], display);
        var onStrokeHit = InkCloseHitTester.HitTest(new OverlayPoint(220, 304), [lHoriz, lVert], [], display);
        check(emptyCornerHit is null &&
              onStrokeHit is { Kind: InkCloseTargetKind.InkCluster } &&
              onStrokeHit.CanonicalIds.Count == 2,
            "v1.32 PR#129: Hovering empty corner of L-shaped InkCluster returns null while hovering actual stroke hits the full cluster");

        var box = new InkCloseShapeDescriptor("frame", null, new OverlayRect(10, 10, 90, 90), DisplayHandle: 1);
        var named = new InkCloseShapeDescriptor("leaf", null, new OverlayRect(136, 50, 4, 4), DisplayHandle: 1,
            IsPenStroke: true, Points: [new(136, 50)]);
        var far = box with { Id = "tail", ScreenBounds = new OverlayRect(172, 10, 90, 90) };
        var mixed = InkCloseHitTester.ClusterInkStrokes([box, named, far, s1 with { Group = "explicit" },
            named with { Id = "ink_text_preview" }]);
        check(mixed is [{ StrokeIds: ["frame", "leaf", "tail"] }] &&
              InkCloseHitTester.HitTest(new(55, 55), [box, named, far], [], display)
                  is { Kind: InkCloseTargetKind.InkCluster, CanonicalIds.Count: 3 },
            "An explicitly named pen bridges two boxes at the inclusive 36 DIP gap without absorbing groups or text IDs");
        var outside = named with { ScreenBounds = new(172.1, 50, 4, 4), Points = [new(172.1, 50)] };
        check(InkCloseHitTester.ClusterInkStrokes([box, outside], 2).Count == 2 &&
              InkCloseHitTester.ClusterInkStrokes([box, outside with { ScreenBounds = new(172, 50, 4, 4), Points = [new(172, 50)] }], 2).Count == 1,
            "Mixed geometry measures the gap in screen pixels with the DIP scale applied once");
        var explicitOne = box with { Group = "tree" };
        var explicitTwo = far with { Group = "Tree", DisplayHandle = 2 };
        check(InkCloseHitTester.HitTest(new(40, 50), [explicitOne, explicitTwo], [], display)
                is { Kind: InkCloseTargetKind.ShapeGroup, CanonicalIds: ["frame"], DisplayHandle: 1 },
            "An explicit group never collects a matching group name from another display");
        var ring = new InkCloseShapeDescriptor("rim", null, new(200, 200, 400, 400), 1, Geometry: InkCloseGeometry.Circle);
        var inside = ring with { Id = "inside", ScreenBounds = new(370, 370, 60, 60) };
        var disk = inside with { IsFilled = true };
        check(InkCloseHitTester.ClusterInkStrokes([ring, inside, disk]).Count == 2 &&
              InkCloseHitTester.ClusterInkStrokes([ring with { IsFilled = true }, inside, disk]).Count == 1 &&
              InkCloseHitTester.HitTest(new(208, 208), [ring], [], display) is null &&
              InkCloseHitTester.HitTest(new(400, 400), [ring], [], display)?.Key == "id:rim",
            "Ring interiors and bounding-box corners do not join drawings, while the disk itself remains hoverable");
        var sameIdOtherPid = ring with { OwnerPid = 42 };
        check(InkCloseHitTester.ClusterInkStrokes([ring, sameIdOtherPid, inside with { OwnerPid = 41 }]).Count == 3 &&
              InkCloseHitTester.HitTest(new(400, 400), [ring, sameIdOtherPid], [], display)
                  is { OwnerPid: 42, CanonicalIds.Count: 1 } &&
              InkCloseHitTester.HitTest(new(40, 50), [explicitOne, explicitTwo with { DisplayHandle = 1, OwnerPid = 42 }], [], display)
                  is { OwnerPid: null, CanonicalIds: ["frame"] },
            "An unbound shape is not a wildcard owner for spatial or explicit groups, including same-ID overlays");

        var index = new InkCloseHitTester.ShapeIndex();
        var nearby = named with { ScreenBounds = new(155, 50, 4, 4), Points = [new(155, 50)] };
        var cluster = InkCloseHitTester.HitTest(new(55, 55), [box, nearby], [], display, 2, shapeIndex: index)!;
        check(cluster.CanonicalIds.Count == 2 &&
              InkCloseHitTester.HitTest(new(55, 55), [box, nearby], [], display, 1, shapeIndex: index)?.CanonicalIds.Count == 1 &&
              InkCloseHitTester.HitTest(new(55, 55), [box, named], [], display, 1, shapeIndex: index)?.CanonicalIds.Count == 2 &&
              InkCloseHitTester.IsLiveShapeTarget(cluster, [box, nearby], 2) &&
              !InkCloseHitTester.IsLiveShapeTarget(cluster, [box, nearby with { }], 2),
            "A reused hover index follows DPI and scene changes; identical replacement does not inherit an old click");

        var rightHalf = new InkCloseShapeDescriptor("right", null, new(250, 250, 300, 300), Geometry: InkCloseGeometry.Arc)
            { StartAngle = 90, EndAngle = -90 };
        var crossing = new InkCloseShapeDescriptor("shaft", null, new(50, 398, 700, 4), Geometry: InkCloseGeometry.Path,
            Points: [new(50, 400), new(750, 400)]);
        var facing = rightHalf with { Id = "left", ScreenBounds = new(500, 300, 200, 200), EndAngle = 270 };
        check(InkCloseHitTester.ClusterInkStrokes([rightHalf, crossing]).Count == 1 &&
              InkCloseHitTester.ClusterInkStrokes([rightHalf, facing]).Count == 1 &&
              InkCloseHitTester.ClusterInkStrokes([rightHalf, facing with { EndAngle = -90 }]).Count == 2 &&
              InkCloseHitTester.PointHitsShape(new(550, 400), rightHalf, 1) &&
              !InkCloseHitTester.PointHitsShape(new(250, 400), rightHalf, 1),
            "Signed arcs join crossing segments and facing arcs between endpoints but exclude the opposite sweep");
    }

    private static void TestHitTestPriorityActiveTargetAndEdgeInset(Action<bool, string> check)
    {
        var display = new OverlayRect(0, 0, 1920, 1080);
        var workArea = new OverlayRect(0, 0, 1920, 1032);

        // 1. 22pt VisibleEdgeInset clamping near top-right & bottom-right taskbar edges
        var topRightCenter = InkCloseHitTester.CloseButtonCenter(new OverlayRect(1905, 2, 15, 15), display, 1.0, workArea);
        var bottomRightCenter = InkCloseHitTester.CloseButtonCenter(new OverlayRect(1905, 1040, 15, 15), display, 1.0, workArea);
        check(topRightCenter.X <= display.Right - 22.0 + 1e-6 &&
              topRightCenter.Y >= display.Top + 22.0 - 1e-6 &&
              bottomRightCenter.Y <= workArea.Bottom - 22.0 + 1e-6,
            "v1.32 PR#129: CloseButtonCenter clamps with 22pt VisibleEdgeInset inside workArea ∩ displayBounds");

        // 2. Platter priority vs enclosed label vs standalone adjacent label
        var platter = new InkClosePlatterDescriptor("card_1", new OverlayRect(400, 200, 300, 160), DisplayHandle: 1);
        var enclosedLabel = new InkCloseLabelDescriptor("lbl_in", "Inside card", 420, 230, 18, true, true, DisplayHandle: 1, FloatingLabelSource.Drawing);
        var standaloneLabel = new InkCloseLabelDescriptor("ink_text_1", "Standalone pill", 708, 230, 18, true, true, DisplayHandle: 1, FloatingLabelSource.Ink);

        var hitEnclosed = InkCloseHitTester.HitTest(
            new OverlayPoint(435, 240), [], [enclosedLabel, standaloneLabel], display, 1.0, workArea,
            platterBounds: [platter.ScreenBounds], platters: [platter]);
        var hitStandalone = InkCloseHitTester.HitTest(
            new OverlayPoint(715, 240), [], [enclosedLabel, standaloneLabel], display, 1.0, workArea,
            platterBounds: [platter.ScreenBounds], platters: [platter]);
        var hitPlatterSlop = InkCloseHitTester.HitTest(
            new OverlayPoint(392, 280), [], [enclosedLabel, standaloneLabel], display, 1.0, workArea,
            platterBounds: [platter.ScreenBounds], platters: [platter]);

        check(hitEnclosed is { Kind: InkCloseTargetKind.Platter } && hitEnclosed.CanonicalIds[0] == "card_1" &&
              hitStandalone is { Kind: InkCloseTargetKind.Label } && hitStandalone.CanonicalIds[0] == "ink_text_1" &&
              hitPlatterSlop is { Kind: InkCloseTargetKind.Platter } && hitPlatterSlop.CanonicalIds[0] == "card_1",
            "v1.32 PR#129: HitTest promotes platter-enclosed labels to owning Platter while preserving standalone labels adjacent to platter slop");

        // 3. Priority 0: visible activeTarget closeRect wins over a higher z-order stroke directly on top of the × button,
        //    and fails closed once activeTarget is removed from live overlays!
        var baseStroke = new InkCloseShapeDescriptor(
            "ink_base", null, new OverlayRect(200, 200, 100, 4), DisplayHandle: 1, IsPenStroke: true,
            Points: [new OverlayPoint(200, 202), new OverlayPoint(300, 202)], StrokeWidth: 4);
        var baseHit = InkCloseHitTester.HitTest(new OverlayPoint(250, 202), [baseStroke], [], display)!;
        var baseCloseCenter = InkCloseHitTester.CloseButtonCenter(baseHit.Bounds, display);

        var overlappingTopStroke = new InkCloseShapeDescriptor(
            "ink_top_dot", null, new OverlayRect(baseCloseCenter.X - 4, baseCloseCenter.Y - 4, 8, 8), DisplayHandle: 1, IsPenStroke: true,
            Points: [baseCloseCenter], StrokeWidth: 6);
        var pinnedHit = InkCloseHitTester.HitTest(
            baseCloseCenter, [baseStroke, overlappingTopStroke], [], display, activeTarget: baseHit);
        var staleHit = InkCloseHitTester.HitTest(
            baseCloseCenter, [overlappingTopStroke], [], display, activeTarget: baseHit);

        check(pinnedHit is { Kind: InkCloseTargetKind.InkCluster } && pinnedHit.Key == baseHit.Key &&
              staleHit is { Kind: InkCloseTargetKind.InkCluster } && staleHit.Key != baseHit.Key,
            "v1.32 PR#129: Priority-0 activeTarget pins visible closeRect against higher z-order strokes and drops cleanly when stale");

        // 4. R1 P2 #1 & #2: Unshown virtual closeRect NEVER phantom-hits when activeTarget is null,
        //    a lone vector named "ink_box" still has a ShapeGroup target and its full interior remains hoverable.
        // Probe inside closeRect (radius 18pt from baseCloseCenter) yet strictly outside 16pt stroke hover slop!
        var farInsideCloseRect = new OverlayPoint(baseCloseCenter.X + 14.0, baseCloseCenter.Y - 14.0);
        var activeHitsOuterClose = InkCloseHitTester.HitTest(farInsideCloseRect, [baseStroke], [], display, activeTarget: baseHit);
        var phantomClusterHit = InkCloseHitTester.HitTest(farInsideCloseRect, [baseStroke], [], display, activeTarget: null);
        var platterCloseFar = InkCloseHitTester.CloseButtonCenter(platter.ScreenBounds, display, 1.0, workArea);
        var farOutsidePlatterSlop = new OverlayPoint(platterCloseFar.X + 14.0, platterCloseFar.Y - 14.0);
        var phantomPlatterHit = InkCloseHitTester.HitTest(
            farOutsidePlatterSlop, [], [], display, 1.0, workArea, platters: [platter], activeTarget: null);

        var inkNamedBox = new InkCloseShapeDescriptor(
            "ink_box", null, new OverlayRect(100, 500, 200, 120), DisplayHandle: 1, IsPenStroke: false,
            Points: [new OverlayPoint(100, 500), new OverlayPoint(300, 620)], StrokeWidth: 3);
        var boxClusterCheck = InkCloseHitTester.ClusterInkStrokes([inkNamedBox], 1.0);
        var boxOffDiagonalHit = InkCloseHitTester.HitTest(new OverlayPoint(280, 515), [inkNamedBox], [], display);

        check(activeHitsOuterClose is { Kind: InkCloseTargetKind.InkCluster } &&
              phantomClusterHit is null &&
              phantomPlatterHit is null &&
              boxClusterCheck is [{ StrokeIds: ["ink_box"] }] &&
              boxOffDiagonalHit is { Kind: InkCloseTargetKind.ShapeGroup, Key: "id:ink_box" },
            "v1.32 PR#129 R1: Unshown closeRect never phantom-hits without activeTarget; non-pen 'ink_box' stays ShapeGroup and hits full interior bounds");
    }

    private static void TestDoubleEscapeDetector(Action<bool, string> check)
    {
        double now = 10.0;
        var det = new DoubleEscapeDetector(() => now);

        bool first = det.RecordEscapeDown(nowOverride: now);
        now = 10.40;
        bool secondWithinWindow = det.RecordEscapeDown(nowOverride: now);
        check(!first && secondWithinWindow,
            "v1.32 PR#129: DoubleEscapeDetector fires on second Escape within 650ms window");

        // Auto-repeat & modified & synthetic ignored; timeout re-arms
        now = 20.0;
        bool p1 = det.RecordEscapeDown(nowOverride: now);
        bool rep = det.RecordEscapeDown(isRepeat: true, nowOverride: 20.10);
        bool synth = det.RecordEscapeDown(isSynthetic: true, nowOverride: 20.12);
        bool tooLate = det.RecordEscapeDown(nowOverride: 20.75); // > 0.65s → re-arms
        bool afterRearm = det.RecordEscapeDown(nowOverride: 21.05); // 0.30s after re-arm → fires
        check(!p1 && !rep && !synth && !tooLate && afterRearm,
            "v1.32 PR#129: DoubleEscapeDetector ignores repeat & synthetic keys and re-arms after 650ms timeout");

        // Composing suppresses 150ms echo window
        now = 30.0;
        _ = det.RecordEscapeDown(nowOverride: now);
        bool duringCompose = det.RecordEscapeDown(isComposing: true, nowOverride: 30.10);
        bool echo1 = det.RecordEscapeDown(nowOverride: 30.18); // inside 150ms echo window
        bool echo2 = det.RecordEscapeDown(nowOverride: 30.22); // still inside 150ms echo window
        bool postWindow1 = det.RecordEscapeDown(nowOverride: 30.30);
        bool postWindow2 = det.RecordEscapeDown(nowOverride: 30.50);
        check(!duringCompose && !echo1 && !echo2 && !postWindow1 && postWindow2,
            "v1.32 PR#129: DoubleEscapeDetector suppresses 150ms echo window after composing Escape and recovers cleanly");
    }

    private static void TestInkLayerDesktopClearPreservingCanvas(Action<bool, string> check)
    {
        var engine = new InkLayerEngine(1280, 720);
        var preserved = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "board1" };

        // Background tint alone counts as desktop active tool state
        engine.Execute(new InkCommandRequest(InkToolKind.Bg, InkGestureKind.On, [], Color: "yellow"));
        bool hasBgOnly = engine.HasDesktopInkOrActiveTools(preserved);

        // Add desktop stroke + desktop text + canvas stroke + canvas text + in-flight canvas drawn stroke
        engine.Execute(new InkCommandRequest(InkToolKind.Pen, InkGestureKind.Stroke, [new InkPoint(100, 100), new InkPoint(200, 120)], Id: "ink_desk_1"));
        engine.Execute(new InkCommandRequest(InkToolKind.Pen, InkGestureKind.Stroke, [new InkPoint(100, 100), new InkPoint(200, 120)], Id: "ink_canvas_1", CanvasId: "board1"));
        engine.CommitFormalText1(120, 150, "Desktop note", explicitCanvasId: null);
        engine.CommitFormalText1(120, 150, "Canvas note", explicitCanvasId: "board1");
        engine.Execute(new InkCommandRequest(InkToolKind.Pen, InkGestureKind.Down, [new InkPoint(300, 300)], Id: "ink_canvas_active", CanvasId: "board1"));
        engine.Execute(new InkCommandRequest(InkToolKind.Pen, InkGestureKind.Move, [new InkPoint(340, 340)], Id: "ink_canvas_active", CanvasId: "board1"));

        var res = engine.ClearDesktopInkAndResetTools(preserved);
        bool afterClearEmptyDesktop = !engine.HasDesktopInkOrActiveTools(preserved);
        bool canvasStrokesPreserved = engine.Strokes.Any(s => s.Id == "ink_canvas_1") &&
                                      engine.Strokes.Any(s => s.Id == "ink_canvas_active") &&
                                      !engine.Strokes.Any(s => s.Id == "ink_desk_1");
        bool canvasTextPreserved = engine.Texts.Any(t => t.CanvasId == "board1") &&
                                   !engine.Texts.Any(t => string.IsNullOrWhiteSpace(t.CanvasId));
        var secondClear = engine.ClearDesktopInkAndResetTools(preserved);

        check(hasBgOnly && res.Changed && afterClearEmptyDesktop && canvasStrokesPreserved && canvasTextPreserved && !secondClear.Changed,
            "v1.32 PR#129: InkLayerEngine.ClearDesktopInkAndResetTools clears desktop strokes/texts/bg/tools while preserving open Canvas ink and sealing active Canvas paths");

        var first = engine.CommitFormalText1(100, 300, "Old");
        var second = engine.CommitFormalText1(260, 300, "Shared");
        var stream = engine.BeginOrUpdateStreamingText1(Guid.NewGuid(), 100, 300, new string('W', 48));
        bool bothStashed = engine.Texts.All(t => t.Id != first.Id && t.Id != second.Id);
        engine.RemoveTextsBySyncIds(new HashSet<string> { first.SyncId, stream.SyncId }, 0, exactDisplayMatch: true);
        check(bothStashed && engine.Texts.Contains(second) && !engine.Texts.Contains(first) &&
              !engine.CancelStreamingText1(stream.Id),
            "Pruning a card restores only the shared label hidden behind its preview, without waiting for cancellation");

        engine.ActiveDisplayHandle = 101;
        engine.Execute(new InkCommandRequest(InkToolKind.Pen, InkGestureKind.Down, [new InkPoint(10, 20)]));
        var active = engine.BeginOrUpdateStreamingText1(Guid.NewGuid(), 100, 300, "Active");
        engine.ClearDesktopInkAndResetTools(preserved, displayHandle: 0);
        check(engine.Texts.Contains(active) && engine.ActiveTool == InkToolKind.Pen &&
              engine.GetTexts(0) is [{ CanvasId: "board1" }],
            "Clearing the unbound desktop is not a wildcard for other displays' live previews and pen gestures");

        var selected = new InkLayerEngine();
        selected.Execute(new(InkToolKind.Pen, InkGestureKind.Stroke, [new(120, 120)], Id: "keep", OwnerPid: 1));
        selected.Execute(new(InkToolKind.Pen, InkGestureKind.Stroke, [new(250, 250)], Id: "remove", OwnerPid: 1));
        selected.Execute(new(InkToolKind.Selection, InkGestureKind.Down, [new(100, 100)]));
        selected.Execute(new(InkToolKind.Selection, InkGestureKind.Up, [new(300, 300)]));
        selected.Execute(new(InkToolKind.Selection, InkGestureKind.Down, [new(700, 500)]));
        selected.DismissDesktopStrokes(0, 1, new HashSet<string> { "remove" });
        check(selected.Selection.SelectedStrokeIds.SetEquals(["keep"]) && selected.ActiveTool == InkToolKind.Selection,
            "Dismissing one member during a new selection drag does not recompute unrelated selections against its unfinished rectangle");
        selected.CancelActiveTools();
        selected.Execute(new(InkToolKind.Pen, InkGestureKind.Down, [new(130, 140)], Id: "keep"));
        selected.DismissDesktopStrokes(0, 1, new HashSet<string> { "keep" });
        check(selected.Strokes.Count == 0 && selected.Selection.SelectedStrokeIds.Count == 0 &&
              selected.ActiveTool == InkToolKind.Pen,
            "An owner-specific dismissal preserves an unbound live pen with the same ID after a cancelled selection");
    }

    private static async Task TestAgentSessionClearAndDoubleEscapeAsync(Action<bool, string> check)
    {
        var model = new CapturingMockModel();
        var overlay = new MockClearableOverlay();
        var desktop = new MockClearDesktop();
        using var session = new AgentSession(
            model,
            SkydiveWireProtocol.Default,
            desktop,
            overlay,
            new NullTelemetrySink(),
            new MockArchive(),
            new MockMemory(),
            new AgentSessionOptions { EnableAutoCaptureOnTurnStart = false, SpeculativePartialAsrEnabled = false });

        // 1. No-op when desktop has no annotations
        bool emptyCleared = session.ClearDesktopAnnotationsByUser();
        var idleEmptyEsc = await session.HandleDoubleEscapeAsync(isTextComposing: false);
        check(!emptyCleared &&
              session.PendingUserClearedNoticeForTesting is null &&
              idleEmptyEsc == DoubleEscapeOutcome.NoOp,
            "v1.32 PR#129: ClearDesktopAnnotationsByUser and idle Double-Escape are silent no-ops when desktop is already clean");

        // 2. Composing Double-Escape is ignored even when annotations exist
        overlay.HasAnnotations = true;
        var composingEsc = await session.HandleDoubleEscapeAsync(isTextComposing: true);
        check(composingEsc == DoubleEscapeOutcome.IgnoredComposing && overlay.HasAnnotations,
            "v1.32 PR#129: HandleDoubleEscapeAsync returns IgnoredComposing while typing without clearing desktop annotations");

        // 3. Idle Double-Escape with annotations clears desktop & queues one-shot model notice
        var clearedEsc = await session.HandleDoubleEscapeAsync(isTextComposing: false);
        bool noticeQueued = string.Equals(session.PendingUserClearedNoticeForTesting, AgentSession.UserClearedAnnotationsNotice, StringComparison.Ordinal);

        await session.SubmitTurnAsync("Continue", fromVoice: false, CancellationToken.None);
        string turn1Prompt = model.CapturedUserTexts[0];
        bool consumedAfterTurn1 = session.PendingUserClearedNoticeForTesting is null;

        await session.SubmitTurnAsync("Next step", fromVoice: false, CancellationToken.None);
        string turn2Prompt = model.CapturedUserTexts[1];

        check(clearedEsc == DoubleEscapeOutcome.ClearedDesktopAnnotations &&
              !overlay.HasAnnotations &&
              noticeQueued &&
              turn1Prompt.Contains(AgentSession.UserClearedAnnotationsNotice, StringComparison.Ordinal) &&
              consumedAfterTurn1 &&
              !turn2Prompt.Contains(AgentSession.UserClearedAnnotationsNotice, StringComparison.Ordinal),
            "v1.32 PR#129: Idle Double-Escape clears desktop annotations and injects UserClearedAnnotationsNotice strictly once into the next turn header");

        // 4. Busy Double-Escape interrupts active turn ONLY and preserves desktop annotations!
        overlay.HasAnnotations = true;
        model.BlockNextTurn = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        model.TurnStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var busyTask = session.SubmitTurnAsync("Long task", fromVoice: false, CancellationToken.None);
        await model.TurnStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var busyEsc = await session.HandleDoubleEscapeAsync(isTextComposing: false);
        await busyTask.WaitAsync(TimeSpan.FromSeconds(5));
        check(busyEsc == DoubleEscapeOutcome.InterruptedActiveTurn &&
              overlay.HasAnnotations &&
              session.PendingUserClearedNoticeForTesting is null,
            "v1.32 PR#129: Busy Double-Escape interrupts active turn ONLY while preserving desktop annotations and not emitting clear notice");

        // 5. ResetSession clears any pending user-cleared notice
        overlay.HasAnnotations = true;
        _ = session.ClearDesktopAnnotationsByUser();
        bool queuedBeforeReset = session.PendingUserClearedNoticeForTesting is not null;
        session.ResetSession();
        check(queuedBeforeReset && session.PendingUserClearedNoticeForTesting is null,
            "v1.32 PR#129: ResetSession clears pending UserClearedAnnotationsNotice");

        // 6. R1 P1 #6: Failed/interrupted step BEFORE commit preserves UserClearedAnnotationsNotice,
        //    AND a mid-turn clear (revision R+1) is NOT consumed when the earlier step (which saw rev R) commits!
        overlay.HasAnnotations = true;
        _ = session.ClearDesktopAnnotationsByUser();
        model.ThrowOnce = true;
        try { await session.SubmitTurnAsync("Will fail", fromVoice: false, CancellationToken.None); }
        catch { }
        bool survivedFailedTurn = session.PendingUserClearedNoticeForTesting is not null;

        // Now trigger a mid-turn clear while step 0 is running so rev bumps R -> R+1 before commit!
        model.OnBeforeComplete = () =>
        {
            overlay.HasAnnotations = true;
            _ = session.ClearDesktopAnnotationsByUser();
        };
        await session.SubmitTurnAsync("Commits rev R while R+1 arrives mid-step", fromVoice: false, CancellationToken.None);
        bool revRPlus1Survived = session.PendingUserClearedNoticeForTesting is not null;
        await session.SubmitTurnAsync("Consumes rev R+1", fromVoice: false, CancellationToken.None);
        bool revRPlus1Delivered = model.CapturedUserTexts[^1].Contains(AgentSession.UserClearedAnnotationsNotice, StringComparison.Ordinal) &&
                                  session.PendingUserClearedNoticeForTesting is null;
        check(survivedFailedTurn && revRPlus1Survived && revRPlus1Delivered,
            $"v1.32 PR#129 R1 P1#6: Commit-time revisioned consumption preserves notice across failed turns and mid-step newer clears (survivedFail={survivedFailedTurn}, rPlus1Survived={revRPlus1Survived}, rPlus1Delivered={revRPlus1Delivered}, pendingAfter={session.PendingUserClearedNoticeForTesting is not null})");

        // 7. R2 P1 #1/#2/#3: Synchronous BeginEmergencyInterruptSynchronously snapshots busy state & revokes active permit immediately,
        //    and stale voice Final gated by entryStillValid=false is rejected inside _turnControlGate without preempting!
        overlay.HasAnnotations = true;
        model.BlockNextTurn = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        model.TurnStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var activeForSync = session.SubmitTurnAsync("Running task", fromVoice: false, CancellationToken.None);
        await model.TurnStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var emergencyToken = session.BeginEmergencyInterruptSynchronously("test_emergency");
        await session.CompleteEmergencyInterruptAsync(emergencyToken, "test_emergency");
        await activeForSync.WaitAsync(TimeSpan.FromSeconds(5));

        int callsBeforeStale = model.CapturedUserTexts.Count;
        var staleReport = await session.HandleVoiceFinalTranscriptAsync(
            "Late stale voice transcript",
            utteranceMetrics: null,
            itemId: "late_1",
            ct: CancellationToken.None,
            entryStillValid: () => false);
        check(emergencyToken.HadActiveWork &&
              overlay.HasAnnotations &&
              staleReport is null &&
              model.CapturedUserTexts.Count == callsBeforeStale,
            "v1.32 PR#129 R2/R3 P1#1-#5: BeginEmergencyInterruptSynchronously atomically detaches turn & preserves summaries while entryStillValid blocks late voice Finals");
    }

    private sealed class MockClearableOverlay : IOverlayPresenter
    {
        public bool HasAnnotations { get; set; }
        public bool HasDesktopAnnotations => HasAnnotations;

        public DesktopAnnotationsClearResult ClearDesktopAnnotationsPreservingCanvases()
        {
            if (!HasAnnotations)
                return new DesktopAnnotationsClearResult(false, Array.Empty<string>());
            HasAnnotations = false;
            return new DesktopAnnotationsClearResult(true, Array.Empty<string>());
        }

        public Task<ToolExecutionResult> ApplyOverlayAsync(WireCommand command, CapturedFrame? activeFrame, CancellationToken ct) =>
            Task.FromResult(ToolExecutionResult.Success("{}"));
        public Task ShowAgentCursorAsync(DesktopPixel pixel, bool clickPulse, CancellationToken ct) => Task.CompletedTask;
        public Task HideAgentCursorAsync(CancellationToken ct) => Task.CompletedTask;
        public string DescribeVisibleOverlays() => string.Empty;
    }

    private sealed class CapturingMockModel : IAgentModelClient
    {
        public List<string> CapturedUserTexts { get; } = [];
        public TaskCompletionSource<bool>? BlockNextTurn { get; set; }
        public TaskCompletionSource<bool>? TurnStarted { get; set; }
        public bool ThrowOnce { get; set; }
        public Action? OnBeforeComplete { get; set; }

        public Task<ModelTurnOutcome> StreamTurnAsync(
            ModelTurnRequest request,
            Action<string> onTextDelta,
            CancellationToken ct)
        {
            CapturedUserTexts.Add(request.UserText);
            return ExecuteAsync(onTextDelta, ct);
        }

        private async Task<ModelTurnOutcome> ExecuteAsync(Action<string> onTextDelta, CancellationToken ct)
        {
            if (ThrowOnce)
            {
                ThrowOnce = false;
                throw new InvalidOperationException("Simulated model step failure before commit");
            }
            var blocker = BlockNextTurn;
            if (blocker is not null)
            {
                BlockNextTurn = null;
                TurnStarted?.TrySetResult(true);
                await blocker.Task.WaitAsync(ct).ConfigureAwait(false);
            }
            var beforeComplete = OnBeforeComplete;
            if (beforeComplete is not null)
            {
                OnBeforeComplete = null;
                beforeComplete();
            }
            onTextDelta("say: Done\ndone\n");
            return new ModelTurnOutcome("say: Done\ndone\n", "resp_1", "completed", CompletedCleanly: true);
        }

        public void ResetConversation() { }
    }

    private sealed class MockArchive : IScreenArchive
    {
        private int _seq;
        public int RecordFrame(byte[] jpeg, int width, int height, string app, string windowTitle, string action, string hint) => Interlocked.Increment(ref _seq);
        public IReadOnlyList<ArchivedFrameInfo> QueryList(string? filter = null) => [];
        public IReadOnlyList<FrameAttachment> RecallFrames(RecallScreenAction query) => [];
    }

    private sealed class MockMemory : IMemoryStore
    {
        public string ReadMemory(string? fileName = null) => string.Empty;
        public string PatchMemory(string fileName, string content, string mode) => string.Empty;
    }

    private sealed class MockClearDesktop : IDesktopEnvironment
    {
        public string ActiveAppName => "TestApp";
        public string ActiveWindowTitle => "TestWindow";
        public int ActiveExternalProcessId => 4242;
        public IReadOnlyList<string> HeldInputs => Array.Empty<string>();
        public uint GetLastInputTick() => 0;
        public Task<bool> RestoreExternalFocusAsync(CancellationToken ct) => Task.FromResult(true);
        public Task<CapturedFrame> CaptureScreenAsync(bool highDetail, PixelRect? roiOnFullImage, CancellationToken ct) =>
            Task.FromResult(new CapturedFrame(1, DateTimeOffset.UtcNow, [0xFF, 0xD8], 1280, 720, new PixelRect(0, 0, 1920, 1080), 101, 0, "TestApp", "TestWindow", false));
        public Task<(CapturedFrame Frame, bool Changed, bool Settled)> WaitForSettleAsync(CapturedFrame baseline, int maxWaitMs, CancellationToken ct) =>
            Task.FromResult((baseline, false, true));
        public Task<ToolExecutionResult> ExecuteDesktopActionAsync(WireCommand command, CapturedFrame? activeFrame, DesktopPixel? anchoredPixel, (double X, double Y)? anchoredImagePoint, CancellationToken ct) =>
            Task.FromResult(ToolExecutionResult.Success("{}"));
        public Task<int> ReleaseAllHeldInputsAsync() => Task.FromResult(0);
        public Task<IReadOnlyList<WindowDescriptor>> ListWindowsAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<WindowDescriptor>>(Array.Empty<WindowDescriptor>());
    }
}
