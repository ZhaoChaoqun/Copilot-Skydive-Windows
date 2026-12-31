namespace Skydive.Core.Tests;

internal static class V183ScreenFaceAnchorTrackingTests
{
    private sealed class DisposableProbe : IDisposable
    {
        public int DisposeCount { get; private set; }
        public void Dispose() => DisposeCount++;
    }

    public static async Task RunAsync(Action<bool, string> check)
    {
        TestDslParsingAndCanvasDisabling(check);
        TestInkLayerLatchingAndStreaming(check);
        TestCrossingFacesAndEdgeBoundsClamping(check);
        TestDpiDeadbandAndOcclusionReacquisition(check);
        await TestTrackerDormancySingleFlightBackoffAndRevocationAsync(check).ConfigureAwait(false);
        TestStableInstanceIdentityForMovedHoverCloseTargets(check);
        await TestR1P1InitialZeroRevisionAndConcurrentStopSerializationAsync(check).ConfigureAwait(false);
    }

    private static bool ThrowsAssistant(Action act)
    {
        try
        {
            act();
            return false;
        }
        catch (AssistantException)
        {
            return true;
        }
    }

    private static void TestDslParsingAndCanvasDisabling(Action<bool, string> check)
    {
        var box = SkydiveWireProtocol.ParseLine("box 100,100,220,220 color=red id=face_box track=face").Action as DrawShapeAction;
        var rect = SkydiveWireProtocol.ParseLine("rect 100,100,220,220 track_face=true").Action as DrawShapeAction;
        var fill = SkydiveWireProtocol.ParseLine("fill 100,100,220,220 color=gold track=face").Action as DrawShapeAction;
        var circle = SkydiveWireProtocol.ParseLine("circle 200 200 40 color=cyan track=face").Action as DrawShapeAction;
        var arc = SkydiveWireProtocol.ParseLine("arc 200 200 40 0 180 color=cyan track=face").Action as DrawShapeAction;
        var arrow = SkydiveWireProtocol.ParseLine("arrow 100 100 200 200 color=yellow track=face").Action as DrawShapeAction;
        var polyline = SkydiveWireProtocol.ParseLine("polyline 100,100 140,120 180,100 color=lime track=face").Action as DrawShapeAction;
        var pen = SkydiveWireProtocol.ParseLine("pen color=orange track=face 100,100 150,150").Action as DrawShapeAction;
        var inkPenDown = SkydiveWireProtocol.ParseLine("ink pen2 down color=red track=face id=halo 100,100").Action as DrawShapeAction;
        var label = SkydiveWireProtocol.ParseLine("label 300,200 color=white id=alice track=face : Alice").Action as LabelAction;
        var text1 = SkydiveWireProtocol.ParseLine("ink text1 white 22 300,200 id=bob track=face:Bob").Action as LabelAction;
        var partial = SkydiveWireProtocol.ParsePartialInkText1("ink text1 white 22 300,200 id=bob track=face:Bo");
        var jsonCircle = SkydiveWireProtocol.ParseAppActionJson("""{"command":"circle","cx":200,"cy":200,"r":30,"track":"face"}""").Action as DrawShapeAction;
        var jsonPoly = SkydiveWireProtocol.ParseAppActionJson("""{"command":"polyline","points":[{"x":10,"y":10},{"x":40,"y":40}],"track_face":true}""").Action as DrawShapeAction;
        var trackNone = SkydiveWireProtocol.ParseLine("label 300,200 track=none : Fixed").Action as LabelAction;

        var canvasBox = SkydiveWireProtocol.ParseLine("box 10,10,50,50 canvas=board1 track=face").Action as DrawShapeAction;
        var canvasLabel = SkydiveWireProtocol.ParseLine("label 10,10 canvas=board1 track=face : Note").Action as LabelAction;
        var canvasText1 = SkydiveWireProtocol.ParseLine("ink text1 white 20 10,10 canvas=board1 track=face:Note").Action as LabelAction;
        var canvasPartial = SkydiveWireProtocol.ParsePartialInkText1("ink text1 white 20 10,10 canvas=board1 track=face:No");
        var canvasJson = SkydiveWireProtocol.ParseAppActionJson("""{"command":"circle","cx":20,"cy":20,"r":10,"canvas":"board1","trackFace":true}""").Action as DrawShapeAction;

        bool badTrackRejected = ThrowsAssistant(() => SkydiveWireProtocol.ParseLine("box 10,10,50,50 track=hand"));
        bool platterRejected = ThrowsAssistant(() => SkydiveWireProtocol.ParseLine("platter 10 10 200 100 track=face"));
        string prompt = new SkydiveWireProtocol().BuildSystemPrompt(["label", "draw_shape"], 1280, 720, null);

        bool allDesktopParsed =
            box?.TrackFace == true && rect?.TrackFace == true && fill?.TrackFace == true &&
            circle?.TrackFace == true && arc?.TrackFace == true && arrow?.TrackFace == true &&
            polyline?.TrackFace == true && pen?.TrackFace == true &&
            inkPenDown is { TrackFace: true, Gesture: InkGestureKind.Down } &&
            label?.TrackFace == true && text1 is { TrackFace: true, IsInkText: true } &&
            partial?.TrackFace == true && jsonCircle?.TrackFace == true && jsonPoly?.TrackFace == true &&
            trackNone?.TrackFace == false;

        bool allCanvasDisabled =
            canvasBox?.TrackFace == false && canvasLabel?.TrackFace == false &&
            canvasText1?.TrackFace == false && canvasPartial?.TrackFace == false &&
            canvasJson?.TrackFace == false;

        check(allDesktopParsed && allCanvasDisabled && badTrackRejected && platterRejected && prompt.Contains("[track=face]"),
            "v1.83 #141: DSL parses track=face across desktop shapes/labels/ink/JSON, rejects platter/invalid track, disables on canvas, updates system prompt");
    }

    private static void TestInkLayerLatchingAndStreaming(Action<bool, string> check)
    {
        var engine = new InkLayerEngine { PictureSize = (1280, 720) };

        var down = engine.Execute(new InkCommandRequest(
            InkToolKind.Pen, InkGestureKind.Down, [new InkPoint(300, 300)], Color: "cyan", Id: "halo", TrackFace: true));
        var move = engine.Execute(new InkCommandRequest(
            InkToolKind.Pen, InkGestureKind.Move, [new InkPoint(340, 320)], TrackFace: false));
        var up = engine.Execute(new InkCommandRequest(
            InkToolKind.Pen, InkGestureKind.Up, [new InkPoint(380, 300)], TrackFace: false));

        var canvasDown = engine.Execute(new InkCommandRequest(
            InkToolKind.Pen, InkGestureKind.Down, [new InkPoint(100, 100)], CanvasId: "b1", TrackFace: true));

        Guid sid = Guid.NewGuid();
        var streaming = engine.BeginOrUpdateStreamingText1(sid, 400, 200, "Al", trackFace: true);
        var committed = engine.FinalizeStreamingText1(sid, 400, 200, "Alice");

        check(
            down.ActiveStroke?.TrackFace == true &&
            move.ActiveStroke?.TrackFace == true &&
            up.CommittedStroke?.TrackFace == true &&
            canvasDown.ActiveStroke?.TrackFace == false &&
            streaming.TrackFace &&
            committed.TrackFace,
            "v1.83 #141: InkLayerEngine latches TrackFace across pen Down/Move/Up, disables on canvas, and preserves across streaming text1 finalize");
    }

    private static void TestCrossingFacesAndEdgeBoundsClamping(Action<bool, string> check)
    {
        nint display = (nint)0x1001;
        var geom = new FaceDisplayGeometry(display, 1920, 1080, DpiScale: 1.5);

        var aLeft = new FaceAnchorTrackState(new FaceTrackedAnchorDescriptor(
            "left", display, ownerPid: 42, baseNormX: 0.25, baseNormY: 0.45,
            normBounds: new OverlayRect(0.20, 0.40, 0.10, 0.10), FaceAnchorTargetKind.DrawingLabel));
        var aRight = new FaceAnchorTrackState(new FaceTrackedAnchorDescriptor(
            "right", display, ownerPid: 42, baseNormX: 0.75, baseNormY: 0.45,
            normBounds: new OverlayRect(0.70, 0.40, 0.10, 0.10), FaceAnchorTargetKind.DrawingLabel));
        var states = new List<FaceAnchorTrackState> { aLeft, aRight };

        FaceAnchorMatcher.Step(states,
        [
            new DetectedFaceObservation(0.20, 0.40, 0.10, 0.14),
            new DetectedFaceObservation(0.70, 0.40, 0.10, 0.14)
        ], display, geom, now: 0.0);
        bool zeroJumpOnLock = aLeft.PublishedOffsetX == 0.0 && aRight.PublishedOffsetX == 0.0;

        double leftX = 0.20;
        double rightX = 0.70;
        double t = 0.0;
        for (int step = 1; step <= 14; step++)
        {
            t += 0.05;
            leftX += 0.04;
            rightX -= 0.04;
            FaceAnchorMatcher.Step(states,
            [
                new DetectedFaceObservation(leftX, 0.40, 0.10, 0.14),
                new DetectedFaceObservation(rightX, 0.40, 0.10, 0.14)
            ], display, geom, now: t);
        }

        var edgeBox = new FaceAnchorTrackState(new FaceTrackedAnchorDescriptor(
            "edge", display, ownerPid: 42, baseNormX: 0.93, baseNormY: 0.50,
            normBounds: new OverlayRect(0.88, 0.45, 0.10, 0.10), FaceAnchorTargetKind.DrawingShape));
        var edgeStates = new List<FaceAnchorTrackState> { edgeBox };
        FaceAnchorMatcher.Step(edgeStates, [new DetectedFaceObservation(0.86, 0.43, 0.10, 0.14)], display, geom, now: 1.0);
        for (int k = 1; k <= 8; k++)
            FaceAnchorMatcher.Step(edgeStates, [new DetectedFaceObservation(0.95, 0.43, 0.05, 0.14)], display, geom, now: 1.0 + k * 0.05);

        bool clampedInside = edgeBox.PublishedOffsetX >= -1.0 && edgeBox.PublishedOffsetX <= 0.02 * 1920 + 0.5;
        check(zeroJumpOnLock && aLeft.PublishedOffsetX > 300.0 && aRight.PublishedOffsetX < -300.0 && clampedInside,
            $"v1.83 #141: Crossing faces preserve identity (left={aLeft.PublishedOffsetX:F1}, right={aRight.PublishedOffsetX:F1}) and full NormBounds clamp inside display ({edgeBox.PublishedOffsetX:F1})");
    }

    private static void TestDpiDeadbandAndOcclusionReacquisition(Action<bool, string> check)
    {
        nint display = (nint)0x2001;
        var geom150 = new FaceDisplayGeometry(display, 1920, 1080, DpiScale: 1.5);
        var st = new FaceAnchorTrackState(new FaceTrackedAnchorDescriptor(
            "pill", display, null, 0.50, 0.40, null, FaceAnchorTargetKind.InkText));
        var list = new List<FaceAnchorTrackState> { st };

        FaceAnchorMatcher.Step(list, [new DetectedFaceObservation(0.45, 0.35, 0.10, 0.10)], display, geom150, now: 0.0);
        FaceAnchorMatcher.Step(list, [new DetectedFaceObservation(0.451, 0.35, 0.10, 0.10)], display, geom150, now: 0.05);
        bool deadbandSuppressed = st.PublishedOffsetX == 0.0;

        for (int i = 1; i <= 5; i++)
            FaceAnchorMatcher.Step(list, [new DetectedFaceObservation(0.53, 0.35, 0.10, 0.10)], display, geom150, now: 0.05 + i * 0.05);
        double heldOffset = st.PublishedOffsetX;

        FaceAnchorMatcher.Step(list, [], display, geom150, now: 1.0);
        FaceAnchorMatcher.Step(list, [], display, geom150, now: 2.0);
        bool briefOcclusionHeld = st.PublishedOffsetX == heldOffset && st.LockedFaceCenterX is not null && !FaceAnchorMatcher.ShouldUseProbeBackoff(list, display, 2.0);

        FaceAnchorMatcher.Step(list, [], display, geom150, now: 3.6);
        bool lockReleasedAt25 = st.PublishedOffsetX == heldOffset && st.LockedFaceCenterX is null && st.HasLockedOnce;
        bool backoffAt30 = FaceAnchorMatcher.ShouldUseProbeBackoff(list, display, 4.1);

        FaceAnchorMatcher.Step(list, [new DetectedFaceObservation(0.35, 0.35, 0.10, 0.10)], display, geom150, now: 4.5);
        bool reacquired = st.LockedFaceCenterX is not null && !FaceAnchorMatcher.ShouldUseProbeBackoff(list, display, 4.5) && st.PublishedOffsetX < heldOffset;

        check(deadbandSuppressed && heldOffset > 80.0 && briefOcclusionHeld && lockReleasedAt25 && backoffAt30 && reacquired,
            "v1.83 #141: DPI-scaled deadband suppresses jitter, brief occlusion holds lock, >=2.5s releases lock, >=3.0s enters 4fps backoff, and returning face reacquires");
    }

    private static async Task TestTrackerDormancySingleFlightBackoffAndRevocationAsync(Action<bool, string> check)
    {
        nint disp1 = (nint)0x101;
        nint disp2 = (nint)0x202;
        double now = 10.0;
        long authRev = 1;
        int streamEnableCalls = 0;
        int streamDisableCalls = 0;
        nint activeStreamDisp = 0;

        TaskCompletionSource<IReadOnlyList<DetectedFaceObservation>>? pendingDetector = null;
        int detectorCalls = 0;
        IReadOnlyList<DetectedFaceObservation> nextFaces = [new DetectedFaceObservation(0.45, 0.45, 0.10, 0.10)];

        using var tracker = new FaceAnchorTracker(
            detector: async (frame, ct) =>
            {
                detectorCalls++;
                if (pendingDetector is { } gate)
                    return await gate.Task.ConfigureAwait(false);
                return nextFaces;
            },
            streamControl: (enabled, targetDisp, _) =>
            {
                if (enabled)
                {
                    streamEnableCalls++;
                    activeStreamDisp = targetDisp;
                }
                else
                {
                    streamDisableCalls++;
                    activeStreamDisp = 0;
                }
                return true;
            },
            nowProvider: () => now,
            authorizationRevisionProvider: () => authRev);

        var idlePayload = new DisposableProbe();
        await tracker.ProcessIncomingFrameAsync(new FaceTrackingFrameInput(disp1, 320, 240, now, idlePayload, authRev)).ConfigureAwait(false);
        bool dormantInitial = !tracker.IsTrackingActive && detectorCalls == 0 && idlePayload.DisposeCount == 1;

        var anchor1 = new FaceTrackedAnchorDescriptor("a1", disp1, 100, 0.50, 0.50, null, FaceAnchorTargetKind.DrawingLabel);
        var geom1 = new FaceDisplayGeometry(disp1, 1920, 1080, 1.0);
        tracker.ReconcileAnchors([anchor1], geom1);
        bool enabledOnAnchor = tracker.IsTrackingActive && streamEnableCalls == 1 && activeStreamDisp == disp1;

        var wrongDispPayload = new DisposableProbe();
        await tracker.ProcessIncomingFrameAsync(new FaceTrackingFrameInput(disp2, 320, 240, now, wrongDispPayload, authRev)).ConfigureAwait(false);
        bool wrongDispIgnored = detectorCalls == 0 && wrongDispPayload.DisposeCount == 1;

        var p1 = new DisposableProbe();
        await tracker.ProcessIncomingFrameAsync(new FaceTrackingFrameInput(disp1, 320, 240, now, p1, authRev)).ConfigureAwait(false);
        bool lockedCleanly = detectorCalls == 1 && p1.DisposeCount == 1;

        pendingDetector = new TaskCompletionSource<IReadOnlyList<DetectedFaceObservation>>(TaskCreationOptions.RunContinuationsAsynchronously);
        now += 0.1;
        var inFlightPayload = new DisposableProbe();
        Task inFlightTask = tracker.ProcessIncomingFrameAsync(new FaceTrackingFrameInput(disp1, 320, 240, now, inFlightPayload, authRev));

        now += 0.1;
        var droppedPayload = new DisposableProbe();
        await tracker.ProcessIncomingFrameAsync(new FaceTrackingFrameInput(disp1, 320, 240, now, droppedPayload, authRev)).ConfigureAwait(false);
        bool singleFlightDropped = tracker.IsPhysicalDetectorInFlight && detectorCalls == 2 && droppedPayload.DisposeCount == 1;

        tracker.ReconcileAnchors([], geom1);
        bool clearMidFlightDormant = !tracker.IsTrackingActive && streamDisableCalls == 1 && tracker.IsPhysicalDetectorInFlight;

        pendingDetector.SetResult([new DetectedFaceObservation(0.75, 0.45, 0.10, 0.10)]);
        await inFlightTask.ConfigureAwait(false);
        bool staleDiscardedAfterFinish = !tracker.IsPhysicalDetectorInFlight && inFlightPayload.DisposeCount == 1 && tracker.GetCurrentOffsets().Count == 0;

        pendingDetector = null;
        tracker.ReconcileAnchors([anchor1], geom1);
        nextFaces = [];
        now += 0.2;
        await tracker.ProcessIncomingFrameAsync(new FaceTrackingFrameInput(disp1, 320, 240, now, null, authRev)).ConfigureAwait(false);
        now += 3.2;
        await tracker.ProcessIncomingFrameAsync(new FaceTrackingFrameInput(disp1, 320, 240, now, null, authRev)).ConfigureAwait(false);
        int callsBeforeThrottle = detectorCalls;
        now += 0.10;
        await tracker.ProcessIncomingFrameAsync(new FaceTrackingFrameInput(disp1, 320, 240, now, null, authRev)).ConfigureAwait(false);
        bool backoffThrottled = tracker.IsInProbeBackoffMode && detectorCalls == callsBeforeThrottle;

        authRev++;
        now += 0.50;
        var revokedPayload = new DisposableProbe();
        await tracker.ProcessIncomingFrameAsync(new FaceTrackingFrameInput(disp1, 320, 240, now, revokedPayload, captureRevision: authRev - 1)).ConfigureAwait(false);
        bool revokedDropped = detectorCalls == callsBeforeThrottle && revokedPayload.DisposeCount == 1;

        tracker.Stop();
        bool stoppedCleanly = !tracker.IsTrackingActive && streamDisableCalls == 2;

        check(
            dormantInitial && enabledOnAnchor && wrongDispIgnored && lockedCleanly &&
            singleFlightDropped && clearMidFlightDormant && staleDiscardedAfterFinish &&
            backoffThrottled && revokedDropped && stoppedCleanly,
            "v1.83 #141: FaceAnchorTracker enforces 0-FPS dormancy, multi-display isolation, decoupled single-flight clear race, 4fps backoff, auth-revocation drop, and deterministic disposal");
    }

    private static void TestStableInstanceIdentityForMovedHoverCloseTargets(Action<bool, string> check)
    {
        nint disp = (nint)0x3001;
        var displayBounds = new OverlayRect(0, 0, 1920, 1080);
        object itemInstance = new();
        object redrawnInstance = new();
        var index = new InkCloseHitTester.ShapeIndex();

        var beforeMove = new InkCloseShapeDescriptor(
            "face_box", null, new OverlayRect(100, 100, 100, 100), disp,
            IsPenStroke: false, OwnerPid: 55, Instance: itemInstance);
        var targetBefore = InkCloseHitTester.HitTest(
            new OverlayPoint(100, 150), [beforeMove], [], displayBounds, 1.0, shapeIndex: index);

        var afterMove = new InkCloseShapeDescriptor(
            "face_box", null, new OverlayRect(220, 140, 100, 100), disp,
            IsPenStroke: false, OwnerPid: 55, Instance: itemInstance);
        bool sameLiveAfterMove = targetBefore is not null && InkCloseHitTester.IsLiveShapeTarget(targetBefore, [afterMove], 1.0);
        var targetAfter = InkCloseHitTester.HitTest(
            new OverlayPoint(220, 190), [afterMove], [], displayBounds, 1.0, activeTarget: targetBefore, shapeIndex: index);
        bool sameIdentity = targetBefore is not null && targetAfter is not null &&
                            InkCloseHitTester.IsSameTarget(targetBefore, targetAfter) &&
                            targetAfter.Bounds.Left == 220;

        var redrawn = new InkCloseShapeDescriptor(
            "face_box", null, new OverlayRect(220, 140, 100, 100), disp,
            IsPenStroke: false, OwnerPid: 55, Instance: redrawnInstance);
        bool redrawnRejected = targetAfter is not null && !InkCloseHitTester.IsLiveShapeTarget(targetAfter, [redrawn], 1.0);

        check(sameLiveAfterMove && sameIdentity && redrawnRejected,
            "v1.83 #147: InkCloseHitTester preserves hover identity across live face-offset descriptors while rejecting redrawn same-ID instances");
    }

    private static async Task TestR1P1InitialZeroRevisionAndConcurrentStopSerializationAsync(Action<bool, string> check)
    {
        // R1 P1 #4: Initial CaptureRevision == 0 MUST be validated when revision advances 0 -> 1 mid-flight!
        nint disp = (nint)0x4001;
        long authRev = 0; // Initial DesktopRevision starts at 0!
        var gate = new TaskCompletionSource<IReadOnlyList<DetectedFaceObservation>>(TaskCreationOptions.RunContinuationsAsynchronously);
        bool? lastStreamEnabled = null;
        int streamCalls = 0;

        using var tracker = new FaceAnchorTracker(
            detector: (_, _) => gate.Task,
            streamControl: (enabled, _, _) =>
            {
                lastStreamEnabled = enabled;
                streamCalls++;
                return true;
            },
            nowProvider: () => 5.0,
            authorizationRevisionProvider: () => Volatile.Read(ref authRev));

        var anchor = new FaceTrackedAnchorDescriptor("z1", disp, 10, 0.50, 0.50, null, FaceAnchorTargetKind.DrawingShape);
        var geom = new FaceDisplayGeometry(disp, 1920, 1080, 1.0);
        tracker.ReconcileAnchors([anchor], geom);

        var p0 = new DisposableProbe();
        Task run0 = tracker.ProcessIncomingFrameAsync(new FaceTrackingFrameInput(disp, 320, 240, 5.0, p0, captureRevision: 0));
        // Desktop revision bumps 0 -> 1 mid-flight (e.g. WGC item closed or screen revoked):
        Interlocked.Increment(ref authRev);
        gate.SetResult([new DetectedFaceObservation(0.45, 0.45, 0.10, 0.10)]);
        await run0.ConfigureAwait(false);
        bool zeroRevRejectedMidFlight = p0.DisposeCount == 1 && tracker.GetTrackStatesSnapshot()[0].HasLockedOnce == false;

        // Pre-flight rev 0 packet is also dropped when current authRev == 1:
        var pStale = new DisposableProbe();
        await tracker.ProcessIncomingFrameAsync(new FaceTrackingFrameInput(disp, 320, 240, 6.0, pStale, captureRevision: 0)).ConfigureAwait(false);
        bool zeroRevRejectedPreFlight = pStale.DisposeCount == 1 && tracker.ProcessedFrameCount == 1;

        // R1 P1 #3: Concurrent ReconcileAnchors + Stop MUST serialize streamControl so final Stop wins cleanly!
        var raceTasks = new List<Task>();
        for (int iter = 0; iter < 50; iter++)
        {
            raceTasks.Add(Task.Run(() => tracker.ReconcileAnchors([anchor], geom)));
            raceTasks.Add(Task.Run(() => tracker.Stop()));
        }
        await Task.WhenAll(raceTasks).ConfigureAwait(false);
        tracker.Stop();
        bool stopWonDeterministically = !tracker.IsTrackingActive && lastStreamEnabled == false && streamCalls > 0;

        // R2 P1 #2: Rejected streamControl(true) while blocked MUST NOT poison _appliedStreamEnabled,
        // so subsequent re-authorization cleanly enables sampling!
        bool allowStream = false;
        int actualStreamEnabledCount = 0;
        using var reauthTracker = new FaceAnchorTracker(
            detector: (_, _) => Task.FromResult<IReadOnlyList<DetectedFaceObservation>>([]),
            streamControl: (enabled, _, _) =>
            {
                if (!enabled) return true;
                if (!allowStream) return false;
                actualStreamEnabledCount++;
                return true;
            },
            nowProvider: () => 10.0);
        reauthTracker.ReconcileAnchors([anchor], geom); // rejected because allowStream=false
        bool rejectedDidNotCount = actualStreamEnabledCount == 0;
        allowStream = true;
        reauthTracker.ReconcileAnchors([anchor], geom); // same display -> MUST now succeed!
        bool reauthSucceeded = actualStreamEnabledCount == 1;

        check(zeroRevRejectedMidFlight && zeroRevRejectedPreFlight && stopWonDeterministically && rejectedDidNotCount && reauthSucceeded,
            "v1.83 R1/R2 P1 #2/#3/#4: Initial CaptureRevision=0 strictly verified, concurrent Reconcile/Stop serialized, and rejected stream enable recovers on re-authorization");
    }
}
