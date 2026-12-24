using System.Buffers.Binary;
using System.Text;
using Skydive.Core;

namespace Skydive.Core.Tests;

/// <summary>
/// Deterministic unit tests for v1.17 Wave 1 North Star parity (macOS PR #57, #58, #59, #61, #65):
/// BlossomContour 6-petal rosette &amp; positive winding, BlossomFlexSpring underdamped recoil,
/// BlossomAcousticEngine dt-invariance &amp; 0.004 deadband, BlossomFrameCadence 0 FPS idle contract,
/// BlossomMoodWeights ~212ms settle, BlossomStatusPillModel, SubmittedInkCurve, GrowingComposerPolicy,
/// and VoiceCueSynthesizer RIFF/WAVE PCM16 synthesis.
/// </summary>
internal static class BlossomAndVoiceCueTests
{
    public static void Run(Action<bool, string> check)
    {
        TestBlossomContourRosetteWindingAndFlex(check);
        TestBlossomFlexSpringAndRestSnap(check);
        TestBlossomAcousticEngineDtInvarianceAndNoiseFloor(check);
        TestBlossomMoodWeightsAndZeroFpsCadence(check);
        TestBlossomStatusPillModelAndPresentation(check);
        TestSubmittedInkCurveNormalAndReduceMotion(check);
        TestGrowingComposerLayoutAndImePolicy(check);
        TestVoiceCueSynthesizerWavAndEnvOverrides(check);
        TestComposerFlightKinematicsAndTaskbarEdgeResolver(check);
        TestBlossomDragFlexMapper(check);
    }

    private static void TestBlossomContourRosetteWindingAndFlex(Action<bool, string> check)
    {
        // Pure 6-petal Blossom (progress = 1.0, diameter = 64 -> crown radius ~32, valley/crown ratio ~0.84)
        var blossomState = new BlossomSurfaceState(BlossomProgress: 1.0, BlossomDiameter: 64.0);
        var contour = new BlossomContour(blossomState);
        var pts = contour.SampleOutline();

        double maxR = 0.0;
        double minR = double.PositiveInfinity;
        bool positiveWinding = true;
        for (int i = 0; i < pts.Length; i++)
        {
            var a = pts[i];
            var b = pts[(i + 1) % pts.Length];
            double r = Math.Sqrt(a.X * a.X + a.Y * a.Y);
            if (r > maxR) maxR = r;
            if (r < minR) minR = r;
            // Cross product > 0 guarantees strictly counterclockwise star-shaped non-folding contour!
            if (a.X * b.Y - a.Y * b.X <= 0.0)
                positiveWinding = false;
        }
        double valleyRatio = minR / maxR;

        // Extreme shoulder flex (±1, ±1) preserves strict positive winding across capsule, mid-morph, and blossom!
        bool extremeFlexPositiveWinding = true;
        foreach (double prog in new[] { 0.0, 0.5, 1.0 })
        {
            var flexed = new BlossomContour(new BlossomSurfaceState(
                BlossomProgress: prog,
                CapsuleWidth: 320.0,
                CapsuleHeight: 48.0,
                BlossomDiameter: 64.0,
                Flex: new BlossomFlexState(1.0, 1.0, 1.0, 1.0)));
            var fpts = flexed.SampleOutline();
            for (int i = 0; i < fpts.Length; i++)
            {
                var a = fpts[i];
                var b = fpts[(i + 1) % fpts.Length];
                if (a.X * b.Y - a.Y * b.X <= 0.0)
                    extremeFlexPositiveWinding = false;
            }
            // FitScale encloses AA skirt inside 68x68 viewport when diameter=64
            double fit = flexed.FitScale(68.0, 68.0, fpts);
            if (fit is <= 0.0 or > 1.0)
                extremeFlexPositiveWinding = false;
        }

        // FlexedRoundedRectPoints preserves strict positive winding
        var rectPts = BlossomContour.FlexedRoundedRectPoints(308.0, 44.0, 22.0, new BlossomFlexState(0.8, -0.5, 0.6, -0.4));
        bool rectWinding = rectPts.Length == BlossomContour.Segments;
        for (int i = 0; i < rectPts.Length; i++)
        {
            var a = rectPts[i];
            var b = rectPts[(i + 1) % rectPts.Length];
            if (a.X * b.Y - a.Y * b.X <= 0.0)
                rectWinding = false;
        }

        check(pts.Length == 240 && Math.Abs(valleyRatio - 0.84) < 0.01 &&
              positiveWinding && extremeFlexPositiveWinding && rectWinding,
            "v1.17 PR58/61: BlossomContour 6-petal rosette (~0.84 valley ratio) & extreme shoulder flex keep strict det > 0 positive winding");
    }

    private static void TestBlossomFlexSpringAndRestSnap(Action<bool, string> check)
    {
        var spring = new BlossomFlexSpring();
        var target = new BlossomFlexState(0.7, 0.3, 0.8, -0.4);
        for (int i = 0; i < 30; i++)
            spring.Advance(target, 1.0 / 60.0);
        bool trackedPull = Math.Abs(spring.DisplacementX - 0.8) < 0.02 && Math.Abs(spring.DisplacementY - (-0.4)) < 0.02;

        // Release -> underdamped recoil overshoots zero then snaps strictly to rest (0 FPS)
        bool sawRecoilOvershoot = false;
        for (int i = 0; i < 90; i++)
        {
            spring.Advance(BlossomFlexState.Zero, 1.0 / 60.0);
            if (spring.DisplacementX < -0.005)
                sawRecoilOvershoot = true;
        }

        check(trackedPull && sawRecoilOvershoot && spring.IsAtRest && spring.State.IsZero,
            "v1.17 PR61: BlossomFlexSpring tracks active drag, exhibits PillBounce recoil on release, and snaps strictly to rest");
    }

    private static void TestBlossomAcousticEngineDtInvarianceAndNoiseFloor(Action<bool, string> check)
    {
        // Shared 0.004 noise-floor deadband keeps quiet-room jitter at strictly 0
        double belowFloor = BlossomAcousticEngine.TargetLevel(0.0039f, isVoiceActive: true, isWorking: false, isMuted: false, isDormant: false);
        double mutedZero = BlossomAcousticEngine.TargetLevel(0.8f, isVoiceActive: true, isWorking: false, isMuted: true, isDormant: false);
        double workingScaled = BlossomAcousticEngine.TargetLevel(0.5f, isVoiceActive: false, isWorking: true, isMuted: false, isDormant: false);
        double listeningFull = BlossomAcousticEngine.TargetLevel(0.5f, isVoiceActive: true, isWorking: false, isMuted: false, isDormant: false);

        // dt-invariance: 1 step of 0.10s MUST match 10 steps of 0.01s for both energies and integrated phase
        var coarse = new BlossomAcousticEngine();
        coarse.Step(0.10, 0.35f, isVoiceActive: true, isWorking: false);

        var fine = new BlossomAcousticEngine();
        for (int i = 0; i < 10; i++)
            fine.Step(0.01, 0.35f, isVoiceActive: true, isWorking: false);

        bool dtInvariant = Math.Abs(coarse.OuterRimEnergy - fine.OuterRimEnergy) < 1e-9 &&
                           Math.Abs(coarse.SpecularEnergy - fine.SpecularEnergy) < 1e-9 &&
                           Math.Abs(coarse.InteriorSwirlEnergy - fine.InteriorSwirlEnergy) < 1e-9 &&
                           Math.Abs(coarse.IntegratedPhase - fine.IntegratedPhase) < 1e-9;

        // Muted clears immediately without tail
        fine.Step(0.016, 0.5f, isVoiceActive: true, isWorking: false, isMuted: true);
        bool mutedCleared = fine.OuterRimEnergy == 0.0 && fine.SpecularEnergy == 0.0 && fine.InteriorSwirlEnergy == 0.0;

        check(belowFloor == 0.0 && mutedZero == 0.0 &&
              Math.Abs(workingScaled - 0.36 * listeningFull) < 1e-9 &&
              dtInvariant && mutedCleared,
            "v1.17 PR58: BlossomAcousticEngine enforces 0.004 noise-floor deadband, exact dt-invariant integration, and instant mute reset");
    }

    private static void TestBlossomMoodWeightsAndZeroFpsCadence(Action<bool, string> check)
    {
        var idleState = new BlossomSurfaceState(BlossomProgress: 0.0, IsDormant: true);
        var mutedState = new BlossomSurfaceState(BlossomProgress: 1.0, IsVoiceActive: true, IsMuted: true);
        var quietListen = new BlossomSurfaceState(BlossomProgress: 1.0, IsVoiceActive: true, VoiceLevel: 0.003f);
        var activeSpeak = new BlossomSurfaceState(BlossomProgress: 1.0, IsVoiceActive: true, VoiceLevel: 0.25f);
        var workingState = new BlossomSurfaceState(BlossomProgress: 1.0, IsWorking: true);

        bool pausedContract =
            BlossomFrameCadencePolicy.Resolve(idleState) == BlossomFrameCadence.Paused &&
            BlossomFrameCadencePolicy.Resolve(mutedState) == BlossomFrameCadence.Paused &&
            BlossomFrameCadencePolicy.Resolve(quietListen) == BlossomFrameCadence.Paused &&
            BlossomFrameCadencePolicy.Resolve(activeSpeak) == BlossomFrameCadence.Active &&
            BlossomFrameCadencePolicy.Resolve(workingState) == BlossomFrameCadence.Active &&
            BlossomFrameCadencePolicy.Resolve(quietListen, isMorphing: true) == BlossomFrameCadence.Interactive;

        // Mood weights settle within ~220ms (~14 frames @ 60fps)
        var mood = new BlossomMoodWeights(quietListen);
        var target = new BlossomMoodWeights(workingState);
        for (int i = 0; i < 15; i++)
            mood.Advance(target, 1.0 / 60.0);

        check(pausedContract && mood == target,
            "v1.17 PR58: BlossomFrameCadence enforces strict 0 FPS dormant/muted/quiet-room contract and mood settles within ~220ms");
    }

    private static void TestBlossomStatusPillModelAndPresentation(Action<bool, string> check)
    {
        var hiddenIdle = BlossomStatusPillPresentation.Resolve(BlossomHudSurfaceMode.IdleCapsule, false, "", false);
        var hiddenComp = BlossomStatusPillPresentation.Resolve(BlossomHudSurfaceMode.Composing, false, "", false);
        var listening = BlossomStatusPillPresentation.Resolve(BlossomHudSurfaceMode.ListeningBlossom, false, "", false);
        var mutedErr = BlossomStatusPillPresentation.Resolve(BlossomHudSurfaceMode.ListeningBlossom, isMuted: true, "", hasError: true);
        var workingDefault = BlossomStatusPillPresentation.Resolve(BlossomHudSurfaceMode.WorkingBlossom, false, "", false);

        var model = new BlossomStatusPillModel();
        bool setClick = model.SetCommandTaskTitle(new WireCommand(0, "click", "click", new ClickAction()));
        bool ignoredSleep = !model.SetCommandTaskTitle(new WireCommand(1, "sleep 500", "sleep", new SleepAction(500)));
        var workingClick = BlossomStatusPillPresentation.Resolve(BlossomHudSurfaceMode.WorkingBlossom, false, model.TaskTitle, false);

        string longFormatted = BlossomStatusPillModel.FormatTaskTitle("-   This is a very long first line that exceeds twenty eight chars\nSecond line");
        model.BeginResponseTurn();
        bool clearedOnTurn = model.TaskTitle == string.Empty;

        check(!hiddenIdle.IsVisible && !hiddenComp.IsVisible &&
              listening is { Mode: BlossomStatusPillMode.Listening, Label: "Listening", ShowsStopButton: true, ShowsUnmuteButton: false } &&
              mutedErr is { IsVisible: true, Mode: BlossomStatusPillMode.Muted, Label: "Muted", ShowsUnmuteButton: true, ShowsStopButton: true } &&
              workingDefault.Label == "Working" &&
              setClick && ignoredSleep && workingClick.Label == "Clicking" &&
              longFormatted.EndsWith('…') && longFormatted.Length <= BlossomStatusPillModel.MaxTaskTitleCharacters &&
              clearedOnTurn,
            "v1.17 PR59/65: BlossomStatusPillModel formats concise command labels, hides on Idle/Composing, and keeps Stop/Unmute visible on error");
    }

    private static void TestSubmittedInkCurveNormalAndReduceMotion(Action<bool, string> check)
    {
        var start = SubmittedInkCurve.Evaluate(0.0, reduceMotion: false);
        var mid = SubmittedInkCurve.Evaluate(0.140, reduceMotion: false);
        var end = SubmittedInkCurve.Evaluate(0.280, reduceMotion: false);

        var rmMid = SubmittedInkCurve.Evaluate(0.060, reduceMotion: true);
        var rmEnd = SubmittedInkCurve.Evaluate(0.120, reduceMotion: true);

        check(!start.IsFinished && start.Opacity == 1.0 && start.OffsetYDip == 0.0 &&
              !mid.IsFinished && mid.Opacity is > 0.0 and < 1.0 && mid.OffsetYDip < 0.0 && mid.BlurRadiusDip > 0.0 && mid.Scale < 1.0 &&
              end.IsFinished && end.Opacity == 0.0 &&
              !rmMid.IsFinished && rmMid.OffsetYDip == 0.0 && rmMid.BlurRadiusDip == 0.0 && rmMid.Scale == 1.0 &&
              rmEnd.IsFinished && rmEnd.Opacity == 0.0,
            "v1.17 PR57: SubmittedInkCurve evaluates 280ms upward ink dissolve and 120ms opacity-only Reduce Motion fallback");
    }

    private static void TestGrowingComposerLayoutAndImePolicy(Action<bool, string> check)
    {
        var empty = GrowingComposerPolicy.ComputeLayoutFromMeasurements(true, 0, 1, 18.0);
        var wideSingle = GrowingComposerPolicy.ComputeLayoutFromMeasurements(false, 260.0, 1, 18.0);
        var cappedWidth = GrowingComposerPolicy.ComputeLayoutFromMeasurements(false, 600.0, 3, 18.0);
        var scrollable5 = GrowingComposerPolicy.ComputeLayoutFromMeasurements(false, 600.0, 5, 18.0);

        bool layoutOk = empty is { WidthDip: 308.0, HeightDip: 44.0, IsScrollable: false, IsMultiline: false } &&
                        wideSingle.WidthDip is > 308.0 and <= 384.0 && wideSingle.HeightDip == 44.0 &&
                        cappedWidth is { WidthDip: 384.0, HeightDip: 80.0, VisibleLineCount: 3, IsScrollable: false, IsMultiline: true } &&
                        scrollable5 is { WidthDip: 384.0, HeightDip: 98.0, VisibleLineCount: 4, IsScrollable: true };

        bool imeOk =
            GrowingComposerPolicy.ResolveKeyAction(true, false, false, isImeComposing: true) == GrowingComposerKeyAction.PassThroughToIme &&
            GrowingComposerPolicy.ResolveKeyAction(false, true, false, isImeComposing: true) == GrowingComposerKeyAction.PassThroughToIme &&
            GrowingComposerPolicy.ResolveKeyAction(true, false, false, isImeComposing: false) == GrowingComposerKeyAction.Submit &&
            GrowingComposerPolicy.ResolveKeyAction(true, false, true, isImeComposing: false) == GrowingComposerKeyAction.InsertNewline &&
            GrowingComposerPolicy.ResolveKeyAction(false, true, false, isImeComposing: false) == GrowingComposerKeyAction.DismissPreservingDraft;

        check(layoutOk && imeOk,
            "v1.17 PR57: GrowingComposerPolicy clamps 308..384 DIP, grows 1..4 lines + scrolls at 5+, and guards CJK IME composition");
    }

    private static void TestVoiceCueSynthesizerWavAndEnvOverrides(Action<bool, string> check)
    {
        bool allWavsValid = true;
        foreach (VoiceCueKind cue in Enum.GetValues<VoiceCueKind>())
        {
            byte[] wav = VoiceCueSynthesizer.SynthesizeWav(cue);
            int expectedDataBytes = (int)Math.Round(cue.DurationSeconds() * VoiceCueSynthesizer.DefaultSampleRate) * 2;
            string riff = Encoding.ASCII.GetString(wav, 0, 4);
            string wave = Encoding.ASCII.GetString(wav, 8, 4);
            ushort format = BinaryPrimitives.ReadUInt16LittleEndian(wav.AsSpan(20, 2));
            ushort channels = BinaryPrimitives.ReadUInt16LittleEndian(wav.AsSpan(22, 2));
            uint sr = BinaryPrimitives.ReadUInt32LittleEndian(wav.AsSpan(24, 4));
            uint dataLen = BinaryPrimitives.ReadUInt32LittleEndian(wav.AsSpan(40, 4));

            // Ensure non-silent waveform with clean zero-crossing fade at edges
            short firstSample = BinaryPrimitives.ReadInt16LittleEndian(wav.AsSpan(44, 2));
            short lastSample = BinaryPrimitives.ReadInt16LittleEndian(wav.AsSpan(wav.Length - 2, 2));
            int peak = 0;
            for (int off = 44; off < wav.Length; off += 2)
                peak = Math.Max(peak, Math.Abs((int)BinaryPrimitives.ReadInt16LittleEndian(wav.AsSpan(off, 2))));

            if (riff != "RIFF" || wave != "WAVE" || format != 1 || channels != 1 || sr != 44100 ||
                dataLen != (uint)expectedDataBytes || wav.Length != 44 + expectedDataBytes ||
                firstSample != 0 || lastSample != 0 || peak < 1000)
            {
                allWavsValid = false;
            }
        }

        bool envOk = SkydiveEnvConfig.ResolveVoiceCueSoundsEnabled(_ => null) &&
                     !SkydiveEnvConfig.ResolveVoiceCueSoundsEnabled(k => k == SkydiveEnvConfig.VoiceCuesEnvVar ? "off" : null) &&
                     SkydiveEnvConfig.ResolveVoiceCueSoundsEnabled(k => k == SkydiveEnvConfig.VoiceCuesEnvVar ? "1" : null) &&
                     VoiceCueKind.StartListening.DurationMs() == 80 &&
                     Math.Abs(VoiceCueKind.StartListening.VisualMeterGuardSeconds() - 0.090) < 1e-6;

        check(allWavsValid && envOk,
            "v1.17 PR57/59: VoiceCueSynthesizer encodes valid 44.1kHz PCM16 mono RIFF/WAVE cues with zero-click edges and SKYDIVE_VOICE_CUES env support");
    }

    private static void TestComposerFlightKinematicsAndTaskbarEdgeResolver(Action<bool, string> check)
    {
        var screen = new OverlayRect(0, 0, 1440, 960);
        var bottomWork = new OverlayRect(0, 0, 1440, 912);
        var leftWork = new OverlayRect(64, 0, 1376, 960);
        var rightWork = new OverlayRect(0, 0, 1376, 960);
        var topWork = new OverlayRect(0, 48, 1440, 912);
        var autoHideWork = new OverlayRect(0, 0, 1440, 960);

        bool edgesOk =
            ComposerFlightTrajectory.ResolveTaskbarEdge(screen, bottomWork) == TaskbarEdge.Bottom &&
            ComposerFlightTrajectory.ResolveTaskbarEdge(screen, leftWork) == TaskbarEdge.Left &&
            ComposerFlightTrajectory.ResolveTaskbarEdge(screen, rightWork) == TaskbarEdge.Right &&
            ComposerFlightTrajectory.ResolveTaskbarEdge(screen, topWork) == TaskbarEdge.Top &&
            ComposerFlightTrajectory.ResolveTaskbarEdge(screen, autoHideWork) == TaskbarEdge.Bottom;

        var bottomAnchor = ComposerFlightTrajectory.ResolveTaskbarAnchor(screen, bottomWork);
        var carrier = ComposerFlightTrajectory.ComputeCarrierSize(308, 44, 68);
        bool anchorAndCarrierOk = Math.Abs(bottomAnchor.X - 720.0) < 0.5 &&
                                  bottomAnchor.Y > 912.0 && bottomAnchor.Y < 960.0 &&
                                  carrier.Width >= 372.0 && carrier.Height >= 220.0;

        var composerCenter = new OverlayPoint(720, 40);
        var toTaskbar = ComposerFlightTrajectory.Make(
            ComposerFlightDirection.ToTaskbar, composerCenter, screen, bottomWork);
        var s0 = toTaskbar.Sample(0.0, carrier.Width, carrier.Height);
        var sMid = toTaskbar.Sample(toTaskbar.DurationSeconds * 0.5, carrier.Width, carrier.Height);
        var sEnd = toTaskbar.Sample(toTaskbar.DurationSeconds, carrier.Width, carrier.Height);

        bool toTaskbarOk = Math.Abs(s0.CenterY - 40.0) < 0.01 &&
                           s0.ShutterStreakX == 0.0 && s0.ShutterStreakY == 0.0 && !s0.IsComplete &&
                           sMid.VelocityY > 100.0 &&
                           double.Hypot(sMid.ShutterStreakX, sMid.ShutterStreakY) > 1.0 &&
                           double.Hypot(sMid.ShutterStreakX, sMid.ShutterStreakY) <= ComposerFlightTrajectory.MaxShutterStreakDip + 1e-6 &&
                           Math.Abs(sEnd.CenterY - bottomAnchor.Y) < 0.01 &&
                           Math.Abs(sEnd.VelocityY) < 1e-6 &&
                           sEnd.ShutterStreakY == 0.0 && sEnd.IsComplete;

        // Mid-flight reversal preserves exact first-order launch velocity P'(0) == startVelocity without teleporting!
        var reversal = ComposerFlightTrajectory.Make(
            ComposerFlightDirection.FromTaskbar,
            composerCenter,
            screen,
            bottomWork,
            startCenterOverride: new OverlayPoint(sMid.CenterX, sMid.CenterY),
            startVelocityOverride: (sMid.VelocityX, sMid.VelocityY),
            startBlossomProgress: sMid.BlossomProgress,
            startScaleOverride: sMid.Scale,
            startOpacityOverride: sMid.Opacity);
        var revStart = reversal.Sample(0.0, carrier.Width, carrier.Height);
        var revEnd = reversal.Sample(reversal.DurationSeconds, carrier.Width, carrier.Height);
        bool reversalOk = reversal.DurationSeconds >= ComposerFlightTrajectory.MinReversalDurationSeconds &&
                          Math.Abs(revStart.CenterY - sMid.CenterY) < 0.01 &&
                          Math.Abs(revStart.VelocityY - reversal.StartVelocityY) < 1e-4 &&
                          Math.Abs(revEnd.CenterY - composerCenter.Y) < 0.01 &&
                          Math.Abs(revEnd.VelocityY) < 1e-6 &&
                          Math.Abs(revEnd.Scale - 1.0) < 1e-6 &&
                          revEnd.Opacity == 1.0 && revEnd.IsComplete;

        check(edgesOk && anchorAndCarrierOk && toTaskbarOk && reversalOk,
            "v1.18 PR61: ComposerFlightTrajectory resolves all Taskbar edges, preserves quintic Hermite reversal velocity, and clamps shutter streaks");
    }

    private static void TestBlossomDragFlexMapper(Action<bool, string> check)
    {
        var active = BlossomDragFlexMapper.FromDragStep(80, 24, 96, 96, 600, -400, reduceMotion: false);
        var reduced = BlossomDragFlexMapper.FromDragStep(80, 24, 96, 96, 600, -400, reduceMotion: true);
        var imp = BlossomDragFlexMapper.ComputeReleaseImpulse(1000, -800, reduceMotion: false);
        var impReduced = BlossomDragFlexMapper.ComputeReleaseImpulse(1000, -800, reduceMotion: true);

        bool ok = !active.IsZero && active.Magnitude <= BlossomDragFlexMapper.MaxPullDisplacement + 1e-6 &&
                  active.PullDisplacementX > 0.0 && active.PullDisplacementY > 0.0 && // -Y drag in WPF => +Y up in Blossom space
                  reduced.IsZero &&
                  imp.Vx > 0.0 && imp.Vy > 0.0 &&
                  impReduced == (0.0, 0.0);

        check(ok, "v1.18 PR61: BlossomDragFlexMapper maps WPF +Y-down drag velocities to bounded BlossomFlexState and respects Reduce Motion");
    }
}
