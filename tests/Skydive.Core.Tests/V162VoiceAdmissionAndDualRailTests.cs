using System.Buffers.Binary;
using System.Net;
using System.Net.WebSockets;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Skydive.Core;

namespace Skydive.Core.Tests;

internal static class V162VoiceAdmissionAndDualRailTests
{
    public static async Task RunAsync(Action<bool, string> check)
    {
        TestEnvConfigAndModeParsing(check);
        TestRecentAmbientBufferAndTier2Formatting(check);
        TestActiveCallHintDetectorHeuristics(check);
        TestVoiceAdmissionPolicyInvariants(check);
        await TestVoiceSpeakerAudioTapAndRouteEpochIsolationAsync(check);
        await TestDualRailDiarizationClientAsync(check);
        await TestAgentSessionShadowActiveAndEphemeralAmbientAsync(check);
    }

    private static float[] MakeUnitVec(int index)
    {
        var v = new float[SpeakerEmbeddingMath.EmbeddingDimension];
        v[index % v.Length] = 1.0f;
        return v;
    }

    private static byte[] MakeSine24kPcmBytes(int durationMs, short amplitude = 8_000)
    {
        int samples = (VoiceLive.SampleRate * durationMs) / 1000;
        var bytes = new byte[samples * 2];
        for (int i = 0; i < samples; i++)
        {
            short val = (short)(amplitude * Math.Sin(2.0 * Math.PI * 360.0 * i / VoiceLive.SampleRate));
            BinaryPrimitives.WriteInt16LittleEndian(bytes.AsSpan(i * 2, 2), val);
        }
        return bytes;
    }

    private static void TestEnvConfigAndModeParsing(Action<bool, string> check)
    {
        string? Empty(string _) => null;
        check(
            SkydiveEnvConfig.ResolveSpeakerAdmissionMode(Empty) == SpeakerAdmissionRuntimeMode.Shadow &&
            SkydiveEnvConfig.ResolveVoiceInteractionMode(Empty) == VoiceInteractionMode.Personal &&
            !SkydiveEnvConfig.ResolvePushToTalkEnabled(Empty) &&
            !SkydiveEnvConfig.ResolveDualRailDiarizationEnabled(Empty) &&
            SkydiveEnvConfig.ResolveDualRailModel(Empty) == "mai-transcribe-2" &&
            SkydiveEnvConfig.ResolveDualRailEndpoint(Empty) is null &&
            SkydiveEnvConfig.ResolveDualRailKeywords(Empty).Count == 0,
            "v1.62 #139: EnvConfig defaults to shadow admission, personal mode, and Dual-Rail disabled");

        var env = new Dictionary<string, string?>
        {
            [SkydiveEnvConfig.SpeakerAdmissionModeEnvVar] = "ACTIVE",
            [SkydiveEnvConfig.VoiceInteractionModeEnvVar] = "meeting_assist",
            [SkydiveEnvConfig.DualRailDiarizationEnabledEnvVar] = "true",
            [SkydiveEnvConfig.DualRailModelEnvVar] = "mai-transcribe-2.5",
            [SkydiveEnvConfig.DualRailEndpointEnvVar] = "https://canada.cognitiveservices.azure.com",
            [SkydiveEnvConfig.DualRailKeywordsEnvVar] = "Skydive, Copilot\nTeams;  "
        };
        string? Read(string k) => env.TryGetValue(k, out string? v) ? v : null;

        check(
            SkydiveEnvConfig.ResolveSpeakerAdmissionMode(Read) == SpeakerAdmissionRuntimeMode.Active &&
            SkydiveEnvConfig.ResolveVoiceInteractionMode(Read) == VoiceInteractionMode.MeetingAssist &&
            !SkydiveEnvConfig.ResolvePushToTalkEnabled(Read) &&
            SkydiveEnvConfig.ResolveDualRailDiarizationEnabled(Read) &&
            SkydiveEnvConfig.ResolveDualRailModel(Read) == "mai-transcribe-2.5" &&
            SkydiveEnvConfig.ResolveDualRailEndpoint(Read) == "https://canada.cognitiveservices.azure.com" &&
            SkydiveEnvConfig.ResolveDualRailKeywords(Read).SequenceEqual(["Skydive", "Copilot", "Teams"]),
            "v1.62 #139: EnvConfig parses active admission, meeting_assist, and Dual-Rail settings");

        env[SkydiveEnvConfig.VoiceInteractionModeEnvVar] = "ptt";
        env[SkydiveEnvConfig.SpeakerAdmissionModeEnvVar] = "off";
        check(
            SkydiveEnvConfig.ResolveVoiceInteractionMode(Read) == VoiceInteractionMode.PushToTalk &&
            SkydiveEnvConfig.ResolvePushToTalkEnabled(Read) &&
            SkydiveEnvConfig.ResolveSpeakerAdmissionMode(Read) == SpeakerAdmissionRuntimeMode.Off,
            "v1.62 #139: PushToTalkEnabled stays derived from VoiceInteractionMode and supports off mode");
    }

    private static void TestRecentAmbientBufferAndTier2Formatting(Action<bool, string> check)
    {
        double now = 100.0;
        var buf = new RecentAmbientBuffer(ttlSeconds: 15.0, maxEntries: 6, nowProvider: () => now);
        for (int i = 0; i < 8; i++)
            buf.Append($"other_{i + 1}", AcousticProximityBand.Far, $"line\n\"quoted\"\t{i}", timestampMonotonicSeconds: 90.0 + i, nowMonotonicSeconds: 98.0);

        // Max 6 retained, sanitized (no newlines/quotes), chronological
        IReadOnlyList<AmbientUtteranceEntry> active = buf.GetActiveEntries(98.0);
        string? sec = buf.FormatTier2Section(98.0);
        bool capAndSanitizeOk =
            active.Count == 6 &&
            active[0].Text == "line 'quoted' 2" &&
            active[^1].Text == "line 'quoted' 7" &&
            sec is not null &&
            sec.Contains("[Recent ambient", StringComparison.Ordinal) &&
            sec.Contains("other_8 (far): \"line 'quoted' 7\"", StringComparison.Ordinal);

        // Live TTL pruning evicts entries > 15s old
        now = 113.0; // entries at 92..97 -> 92..97 age 21..16 -> ALL expired!
        bool expiredAll = buf.GetActiveCount(113.0) == 0 && buf.FormatTier2Section(113.0) is null;

        buf.Append("other_1", AcousticProximityBand.Mid, "中午吃什么？", 113.0, 113.0);
        buf.Clear();
        bool clearedOk = buf.GetActiveCount(113.0) == 0;

        // Tier-1 static prompt stays byte-identical in Off/Shadow (no Voice admission rules) and adds 3 rules ONLY in Active!
        string defaultPrompt = SkydiveWireProtocol.Default.BuildSystemPrompt(["click"], 1280, 720);
        string activePrompt = SkydiveWireProtocol.Default.BuildSystemPrompt(["click"], 1280, 720, null, null, null, includeVoiceAdmissionRules: true);
        bool staticRulesOk =
            !defaultPrompt.Contains("## Voice admission", StringComparison.Ordinal) &&
            activePrompt.Contains("## Voice admission", StringComparison.Ordinal) &&
            activePrompt.Contains("[Voice admission]", StringComparison.Ordinal) &&
            activePrompt.Contains("[Recent ambient]", StringComparison.Ordinal);

        check(capAndSanitizeOk && expiredAll && clearedOk && staticRulesOk,
            "v1.62 #139: RecentAmbientBuffer enforces 15s TTL/max-6/sanitization and static Tier-1 keeps 3 voice-admission rules");
    }

    private static void TestActiveCallHintDetectorHeuristics(Action<bool, string> check)
    {
        var teamsActive = ActiveCallHintDetector.Evaluate(new ActiveCallEnvironmentSnapshot(
            new HashSet<string>(["ms-teams"], StringComparer.OrdinalIgnoreCase),
            [new ActiveCallWindowSummary("ms-teams", "Design Sync Meeting | Microsoft Teams")]));
        var teamsIdleChat = ActiveCallHintDetector.Evaluate(new ActiveCallEnvironmentSnapshot(
            new HashSet<string>(["ms-teams"], StringComparer.OrdinalIgnoreCase),
            [new ActiveCallWindowSummary("ms-teams", "Chat | Microsoft Teams")]));
        var zoomActive = ActiveCallHintDetector.Evaluate(new ActiveCallEnvironmentSnapshot(
            new HashSet<string>(["Zoom"], StringComparer.OrdinalIgnoreCase),
            [new ActiveCallWindowSummary("Zoom", "Zoom Meeting")]));
        var zoomIdle = ActiveCallHintDetector.Evaluate(new ActiveCallEnvironmentSnapshot(
            new HashSet<string>(["Zoom"], StringComparer.OrdinalIgnoreCase),
            [new ActiveCallWindowSummary("Zoom", "Zoom Workplace")]));
        var weMeetMinimized = ActiveCallHintDetector.Evaluate(new ActiveCallEnvironmentSnapshot(
            new HashSet<string>(["WeMeetApp"], StringComparer.OrdinalIgnoreCase),
            [new ActiveCallWindowSummary("WeMeetApp", "腾讯会议 - 会议中", IsMinimized: true)]));
        var browserMeet = ActiveCallHintDetector.Evaluate(new ActiveCallEnvironmentSnapshot(
            new HashSet<string>(["msedge"], StringComparer.OrdinalIgnoreCase),
            [new ActiveCallWindowSummary("msedge", "Meet - abc-defg-hij - Google Meet - Microsoft Edge")]));
        var browserDocTab = ActiveCallHintDetector.Evaluate(new ActiveCallEnvironmentSnapshot(
            new HashSet<string>(["chrome"], StringComparer.OrdinalIgnoreCase),
            [new ActiveCallWindowSummary("chrome", "Q4 Meeting Notes - Notion - Google Chrome")]));
        var teamsCallsHistory = ActiveCallHintDetector.Evaluate(new ActiveCallEnvironmentSnapshot(
            new HashSet<string>(["ms-teams"], StringComparer.OrdinalIgnoreCase),
            [new ActiveCallWindowSummary("ms-teams", "Calls | Microsoft Teams")]));
        var googleMeetHelp = ActiveCallHintDetector.Evaluate(new ActiveCallEnvironmentSnapshot(
            new HashSet<string>(["chrome"], StringComparer.OrdinalIgnoreCase),
            [new ActiveCallWindowSummary("chrome", "Google Meet Help - Google Chrome")]));
        var googleMeetHomepage = ActiveCallHintDetector.Evaluate(new ActiveCallEnvironmentSnapshot(
            new HashSet<string>(["chrome"], StringComparer.OrdinalIgnoreCase),
            [new ActiveCallWindowSummary("chrome", "Google Meet - Google Chrome")]));
        var googleCalendarCall = ActiveCallHintDetector.Evaluate(new ActiveCallEnvironmentSnapshot(
            new HashSet<string>(["chrome"], StringComparer.OrdinalIgnoreCase),
            [new ActiveCallWindowSummary("chrome", "Call with Alice - Google Calendar - Google Chrome")]));
        var teamsBrowserCall = ActiveCallHintDetector.Evaluate(new ActiveCallEnvironmentSnapshot(
            new HashSet<string>(["chrome"], StringComparer.OrdinalIgnoreCase),
            [new ActiveCallWindowSummary("chrome", "Call with Alice | Microsoft Teams - Google Chrome")]));

        var detector = new ActiveCallHintDetector(() => new ActiveCallEnvironmentSnapshot(
            new HashSet<string>(["ms-teams"], StringComparer.OrdinalIgnoreCase),
            [new ActiveCallWindowSummary("ms-teams", "Weekly Call | Microsoft Teams")]));

        check(
            teamsActive is { AppName: "Microsoft Teams", AutoSwitch: false, SuggestedMode: VoiceInteractionMode.MeetingAssist } &&
            teamsIdleChat is null &&
            teamsCallsHistory is null &&
            zoomActive is { AppName: "Zoom", AutoSwitch: false } &&
            zoomIdle is null &&
            weMeetMinimized is null &&
            browserMeet is { AppName: "Browser Meeting", AutoSwitch: false } &&
            teamsBrowserCall is { AppName: "Browser Meeting", AutoSwitch: false } &&
            browserDocTab is null &&
            googleMeetHelp is null &&
            googleMeetHomepage is null &&
            googleCalendarCall is null &&
            detector.DetectSuggestion(VoiceInteractionMode.Personal) is { AutoSwitch: false } &&
            detector.DetectSuggestion(VoiceInteractionMode.MeetingAssist) is null &&
            detector.DetectSuggestion(VoiceInteractionMode.PushToTalk) is null,
            "v1.62 #139: ActiveCallHintDetector detects active calls with AutoSwitch=false and rejects idle hubs/Calls history/help/homepage/Calendar/minimized/generic tabs");
    }

    private static void TestVoiceAdmissionPolicyInvariants(Action<bool, string> check)
    {
        var policy = new VoiceAdmissionPolicy();
        var nearMetrics = new AcousticProximityMetrics(20.0, 0.05, 0.005, 8.0, AcousticProximityBand.Near);
        var farMetrics = new AcousticProximityMetrics(5.0, 0.01, 0.005, 1.0, AcousticProximityBand.Far);

        var highOwner = new SpeakerMatchResult(SpeakerLabel.Owner, 0.85f, SpeakerMatchConfidence.High, true, 1_600, AudioDeviceBucket.BuiltInMic, nearMetrics, false);
        var highOtherFar = new SpeakerMatchResult(SpeakerLabel.Other(1), 0.15f, SpeakerMatchConfidence.High, true, 1_800, AudioDeviceBucket.BuiltInMic, farMetrics, false);
        var highOtherNear = new SpeakerMatchResult(SpeakerLabel.Other(1), 0.15f, SpeakerMatchConfidence.High, true, 1_800, AudioDeviceBucket.BuiltInMic, nearMetrics, false);
        var shortOther = new SpeakerMatchResult(SpeakerLabel.Other(1), 0.15f, SpeakerMatchConfidence.Low, true, 650, AudioDeviceBucket.BuiltInMic, nearMetrics, false);
        var uncalibrated = new SpeakerMatchResult(SpeakerLabel.Unknown, 0.0f, SpeakerMatchConfidence.Low, false, 2_000, AudioDeviceBucket.BuiltInMic, nearMetrics, false);
        var overlapOther = new SpeakerMatchResult(SpeakerLabel.Other(1), 0.15f, SpeakerMatchConfidence.High, true, 2_500, AudioDeviceBucket.BuiltInMic, nearMetrics, true);

        // 1. Hard Safety Invariant #1: Pure standalone urgent brake ALWAYS bypasses, while compound redirect
        //    from high-conf other_1 ("别发，改给玉林") NEVER bypasses admission (HasUrgentBrakePrefix=true -> brake-only!).
        var compoundOtherBrake = policy.EvaluateAddressee("别发，改给玉林", highOtherNear, [], VoiceInteractionMode.Personal, true, 100.0);
        bool brakeAlwaysBypasses =
            policy.EvaluateAddressee("停", highOtherFar, [], VoiceInteractionMode.Personal, false, 100.0).Kind == VoiceAdmissionDecisionKind.BrakeBypass &&
            policy.EvaluateAddressee("别发", highOtherFar, [], VoiceInteractionMode.PushToTalk, false, 100.0, isPushToTalkActive: false).Kind == VoiceAdmissionDecisionKind.BrakeBypass &&
            policy.EvaluateAddressee("don't send", highOtherFar, [], VoiceInteractionMode.MeetingAssist, false, 100.0).Kind == VoiceAdmissionDecisionKind.BrakeBypass &&
            compoundOtherBrake.Kind == VoiceAdmissionDecisionKind.IgnoreAmbient &&
            VoiceAdmissionPolicy.HasUrgentBrakePrefix("别发，改给玉林");

        // 2. Hard Safety Invariant #2: Soft-Tag-Only in Personal never hard-drops uncalibrated / short / low-conf / overlap / null!
        bool softTagNeverDrops =
            policy.EvaluateAddressee("随便说一句", null, [], VoiceInteractionMode.Personal, false, 100.0).ShouldExecute &&
            policy.EvaluateAddressee("打开记事本", uncalibrated, [], VoiceInteractionMode.Personal, false, 100.0).ShouldExecute &&
            policy.EvaluateAddressee("好的", shortOther, [], VoiceInteractionMode.Personal, false, 100.0).ShouldExecute &&
            policy.EvaluateAddressee("聊聊", overlapOther, [], VoiceInteractionMode.Personal, false, 100.0).ShouldExecute;

        // 3. High-conf non-owner handling
        var otherChatter = policy.EvaluateAddressee("中午去吃什么？", highOtherNear, [], VoiceInteractionMode.Personal, false, 100.0);
        var otherFarWake = policy.EvaluateAddressee("Hey Skydive open notepad", highOtherFar, [], VoiceInteractionMode.Personal, false, 100.0);
        var otherNearWake = policy.EvaluateAddressee("Hey Skydive open notepad", highOtherNear, [], VoiceInteractionMode.Personal, false, 100.0);

        // 4. High-conf Owner conversational reply vs ambiguous/desktop command/active turn
        var ambientQuestion = new AmbientUtteranceEntry("other_1", AcousticProximityBand.Near, "中午去吃什么？", 98.0);
        var ownerReply = policy.EvaluateAddressee("随便，吃日料吧", highOwner, [ambientQuestion], VoiceInteractionMode.Personal, false, 100.0);
        var ownerAmbiguous = policy.EvaluateAddressee("这个不错", highOwner, [ambientQuestion], VoiceInteractionMode.Personal, false, 100.0);
        var ownerDesktop = policy.EvaluateAddressee("帮我打开记事本", highOwner, [ambientQuestion], VoiceInteractionMode.Personal, false, 100.0);
        var ownerBusy = policy.EvaluateAddressee("随便", highOwner, [ambientQuestion], VoiceInteractionMode.Personal, hasActiveTurn: true, 100.0);

        // 5. Meeting Assist & Push-to-Talk (bare noun discussion stays ListenOnly; explicit verb admits!)
        var meetingChat = policy.EvaluateAddressee("我觉得方案二更稳妥", highOwner, [], VoiceInteractionMode.MeetingAssist, false, 100.0);
        var meetingNounDiscussion = policy.EvaluateAddressee("我们昨天讨论了这个文件的字体", uncalibrated, [], VoiceInteractionMode.MeetingAssist, false, 100.0);
        var meetingWake = policy.EvaluateAddressee("Skydive 总结一下刚才的讨论", highOwner, [], VoiceInteractionMode.MeetingAssist, false, 100.0);
        var meetingDirective = policy.EvaluateAddressee("放大这个文件的字体", highOwner, [], VoiceInteractionMode.MeetingAssist, false, 100.0);
        var pttUnheld = policy.EvaluateAddressee("打开记事本", highOwner, [], VoiceInteractionMode.PushToTalk, false, 100.0, isPushToTalkActive: false);
        var pttHeld = policy.EvaluateAddressee("打开记事本", highOwner, [], VoiceInteractionMode.PushToTalk, false, 100.0, isPushToTalkActive: true);

        check(
            brakeAlwaysBypasses && softTagNeverDrops &&
            otherChatter.Kind == VoiceAdmissionDecisionKind.IgnoreAmbient && otherChatter.AmbientEntry is { SpeakerTag: "other_1" } &&
            otherFarWake.Kind == VoiceAdmissionDecisionKind.IgnoreAmbient &&
            otherNearWake.Kind == VoiceAdmissionDecisionKind.Admit &&
            ownerReply.Kind == VoiceAdmissionDecisionKind.IgnoreAmbient &&
            ownerAmbiguous.Kind == VoiceAdmissionDecisionKind.Admit &&
            ownerDesktop.Kind == VoiceAdmissionDecisionKind.Admit &&
            ownerBusy.Kind == VoiceAdmissionDecisionKind.Admit &&
            meetingChat.Kind == VoiceAdmissionDecisionKind.ListenOnly &&
            meetingNounDiscussion.Kind == VoiceAdmissionDecisionKind.ListenOnly &&
            meetingWake.Kind == VoiceAdmissionDecisionKind.Admit &&
            meetingDirective.Kind == VoiceAdmissionDecisionKind.Admit &&
            pttUnheld.Kind == VoiceAdmissionDecisionKind.IgnoreAmbient &&
            pttHeld.Kind == VoiceAdmissionDecisionKind.Admit &&
            (pttHeld.Tier2Header?.Contains("[Voice admission]", StringComparison.Ordinal) ?? false),
            "v1.62 #139: VoiceAdmissionPolicy enforces standalone brake bypass, compound-brake isolation, Soft-Tag-Only, MeetingAssist verb filter, and PTT");
    }

    private static async Task TestVoiceSpeakerAudioTapAndRouteEpochIsolationAsync(Action<bool, string> check)
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"skydive-v162-tap-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            float[] ownerEmb = MakeUnitVec(0);
            var engine = new SpeakerEmbeddingEngine(new ClosureSpeakerEmbeddingBackend(_ => ownerEmb));
            var store = new SpeakerProfileStore(Path.Combine(tempDir, "profiles.json"), loadFromDisk: false);
            store.EnrollOwnerPrototype(ownerEmb, AudioDeviceBucket.BuiltInMic);

            double clock = 10.0;
            ulong currentRouteEpoch = 1;
            AudioDeviceBucket currentBucket = AudioDeviceBucket.BuiltInMic;

            // 1. DualRailEnabled == false: UID-bound evaluation, zero retained PCM, never borrows across UIDs!
            using (var tapNoDual = new VoiceSpeakerAudioTap(
                engine,
                store,
                dualRailEnabled: false,
                nowProvider: () => clock,
                deviceBucketProvider: () => currentBucket,
                routeEpochProvider: () => currentRouteEpoch))
            {
                tapNoDual.MarkSpeechStarted("u001", routeEpoch: 1, deviceBucket: AudioDeviceBucket.BuiltInMic);
                tapNoDual.AppendPcm24kChunk(MakeSine24kPcmBytes(1200), routeEpoch: 1, deviceBucket: AudioDeviceBucket.BuiltInMic);
                tapNoDual.MarkSpeechStopped("u001", voicedDurationMs: 1_200);
                // Duplicate stop (e.g. LocalSpeechEnded + SpeechStoppedWithContext) is idempotent
                tapNoDual.MarkSpeechStopped("u001", voicedDurationMs: 1_200);

                // Poll briefly for background evaluation completion
                VoiceSpeakerUtteranceEvaluation? eval1 = null;
                for (int i = 0; i < 40 && eval1 is null; i++)
                {
                    eval1 = tapNoDual.LatestEvaluation("u001") ?? await tapNoDual.GetEvaluationAsync("u001", 50);
                    if (eval1 is null) await Task.Delay(15);
                }

                bool eval1Ok =
                    eval1 is { IsCrossRouteOrIncomplete: false, Pcm24kData: null } &&
                    eval1.Match.SpeakerLabel == SpeakerLabel.Owner &&
                    eval1.Match.Confidence == SpeakerMatchConfidence.High &&
                    tapNoDual.LatestEvaluation(null) is null &&
                    tapNoDual.LatestEvaluation("u999") is null &&
                    tapNoDual.ConsumeRetainedPcm("u001") is null;
                check(eval1Ok,
                    "v1.62 #139: VoiceSpeakerAudioTap binds evaluation strictly by UID and retains zero PCM when Dual-Rail is off");
            }

            // 2. DualRailEnabled == true + mid-utterance routeEpoch hot-plug switch + single-use PCM consume + Reset fencing!
            using (var tapDual = new VoiceSpeakerAudioTap(
                engine,
                store,
                dualRailEnabled: true,
                pcmRetentionTtlSeconds: 15.0,
                nowProvider: () => clock,
                deviceBucketProvider: () => currentBucket,
                routeEpochProvider: () => currentRouteEpoch))
            {
                // Clean single-route utterance retains PCM until consumed once
                tapDual.MarkSpeechStarted("u010", routeEpoch: 2, deviceBucket: AudioDeviceBucket.BuiltInMic);
                tapDual.AppendPcm24kChunk(MakeSine24kPcmBytes(1600), routeEpoch: 2, deviceBucket: AudioDeviceBucket.BuiltInMic);
                tapDual.MarkSpeechStopped("u010", voicedDurationMs: 1_600);
                VoiceSpeakerUtteranceEvaluation? ev10 = null;
                for (int i = 0; i < 40 && ev10 is null; i++)
                {
                    ev10 = tapDual.LatestEvaluation("u010") ?? await tapDual.GetEvaluationAsync("u010", 50);
                    if (ev10 is null) await Task.Delay(15);
                }
                byte[]? consumed1 = tapDual.ConsumeRetainedPcm("u010");
                byte[]? consumed2 = tapDual.ConsumeRetainedPcm("u010");

                // Mid-utterance hot-plug changes routeEpoch (even to same BuiltInMic bucket!) -> MUST mark cross-route,
                // refuse scoring/analysis, and retain NO Dual-Rail PCM!
                tapDual.MarkSpeechStarted("u011", routeEpoch: 2, deviceBucket: AudioDeviceBucket.BuiltInMic);
                tapDual.AppendPcm24kChunk(MakeSine24kPcmBytes(800), routeEpoch: 2, deviceBucket: AudioDeviceBucket.BuiltInMic);
                tapDual.AppendPcm24kChunk(MakeSine24kPcmBytes(800), routeEpoch: 3, deviceBucket: AudioDeviceBucket.BuiltInMic);
                tapDual.MarkSpeechStopped("u011", voicedDurationMs: 1_600);
                VoiceSpeakerUtteranceEvaluation? ev11 = null;
                for (int i = 0; i < 40 && ev11 is null; i++)
                {
                    ev11 = tapDual.LatestEvaluation("u011") ?? await tapDual.GetEvaluationAsync("u011", 50);
                    if (ev11 is null) await Task.Delay(15);
                }

                // TTL expiration strips unconsumed PCM
                tapDual.MarkSpeechStarted("u012", routeEpoch: 3, deviceBucket: AudioDeviceBucket.BuiltInMic);
                tapDual.AppendPcm24kChunk(MakeSine24kPcmBytes(1600), routeEpoch: 3, deviceBucket: AudioDeviceBucket.BuiltInMic);
                tapDual.MarkSpeechStopped("u012", voicedDurationMs: 1_600);
                VoiceSpeakerUtteranceEvaluation? ev12 = null;
                for (int i = 0; i < 40 && ev12 is null; i++)
                {
                    ev12 = tapDual.LatestEvaluation("u012") ?? await tapDual.GetEvaluationAsync("u012", 50);
                    if (ev12 is null) await Task.Delay(15);
                }
                clock += 16.0;
                byte[]? expiredPcm = tapDual.ConsumeRetainedPcm("u012");

                // 65th utterance FIFO deduplication regression (Grok R1 P2 + Codex R1 P2 #3):
                // duplicate MarkSpeechStopped on the 65th utterance MUST NOT overwrite valid evaluation with empty PCM!
                for (int n = 1; n <= 65; n++)
                {
                    string u = $"fifo_{n:000}";
                    tapDual.MarkSpeechStarted(u, routeEpoch: 3, deviceBucket: AudioDeviceBucket.BuiltInMic);
                    if (n == 65)
                        tapDual.AppendPcm24kChunk(MakeSine24kPcmBytes(1200), routeEpoch: 3, deviceBucket: AudioDeviceBucket.BuiltInMic);
                    tapDual.MarkSpeechStopped(u, voicedDurationMs: n == 65 ? 1_200 : 100);
                }
                // Immediately send duplicate stop for fifo_065 (simulating SpeechStoppedWithContext after LocalSpeechEnded)
                tapDual.MarkSpeechStopped("fifo_065", voicedDurationMs: 1_200);
                VoiceSpeakerUtteranceEvaluation? ev65 = null;
                for (int i = 0; i < 60 && ev65 is null; i++)
                {
                    ev65 = tapDual.LatestEvaluation("fifo_065") ?? await tapDual.GetEvaluationAsync("fifo_065", 50);
                    if (ev65 is null) await Task.Delay(15);
                }
                bool ev65Preserved = ev65 is { IsCrossRouteOrIncomplete: false, Pcm24kData: null } &&
                                     ev65.Match.SpeakerLabel == SpeakerLabel.Owner &&
                                     tapDual.ConsumeRetainedPcm("fifo_065") is { Length: > 0 };

                ulong genBeforeReset = tapDual.CurrentSessionGeneration;
                tapDual.Reset();

                check(
                    ev10 is { IsCrossRouteOrIncomplete: false, Pcm24kData: null } &&
                    consumed1 is { Length: > 0 } && consumed2 is null &&
                    ev11 is { IsCrossRouteOrIncomplete: true, Analysis: null, Pcm24kData: null } &&
                    ev11.Match.SpeakerLabel == SpeakerLabel.Unknown && ev11.Match.Confidence == SpeakerMatchConfidence.Low &&
                    tapDual.ConsumeRetainedPcm("u011") is null &&
                    ev12 is { Pcm24kData: null } && expiredPcm is null &&
                    ev65Preserved &&
                    tapDual.CurrentSessionGeneration == genBeforeReset + 1 &&
                    tapDual.LatestEvaluation("u010") is null,
                    "v1.62 #139: VoiceSpeakerAudioTap keeps public PCM null, preserves 65th FIFO stop dedup, isolates hot-plug routeEpoch, and fences Reset()");

                // Codex R2 P1 #9 & #10: Synchronous pre-registration lets an immediate fast Final await scoring,
                // and FIFO PcmDropped attributes queue overflow strictly to B without tainting already-stopped A!
                tapDual.MarkSpeechStarted("u_fast", routeEpoch: 3, AudioDeviceBucket.BuiltInMic);
                tapDual.AppendPcm24kChunk(MakeSine24kPcmBytes(500), routeEpoch: 3, AudioDeviceBucket.BuiltInMic);
                tapDual.MarkSpeechStopped("u_fast", 500);
                // Call GetEvaluationAsync IMMEDIATELY on the same thread without yielding!
                VoiceSpeakerUtteranceEvaluation? fastEval = await tapDual.GetEvaluationAsync("u_fast", maxWaitMs: 500.0);

                // Queue saturation: enqueue 256 frames for A, Stop(A), Start(B), then overflow frames for B, Stop(B)
                byte[] tinyFrame = MakeSine24kPcmBytes(10);
                tapDual.MarkSpeechStarted("u_ovf_A", routeEpoch: 4, AudioDeviceBucket.BuiltInMic);
                for (int f = 0; f < 260; f++)
                {
                    if (f == 256)
                    {
                        tapDual.MarkSpeechStopped("u_ovf_A", 2_560);
                        tapDual.MarkSpeechStarted("u_ovf_B", routeEpoch: 4, AudioDeviceBucket.BuiltInMic);
                    }
                    tapDual.AppendPcm24kChunk(tinyFrame, routeEpoch: 4, AudioDeviceBucket.BuiltInMic);
                }
                tapDual.MarkSpeechStopped("u_ovf_B", 40);
                VoiceSpeakerUtteranceEvaluation? evalOvfA = await tapDual.GetEvaluationAsync("u_ovf_A", maxWaitMs: 1_000.0);
                VoiceSpeakerUtteranceEvaluation? evalOvfB = await tapDual.GetEvaluationAsync("u_ovf_B", maxWaitMs: 1_000.0);

                // Codex R3 P2 #2: Out-of-order Stop while another utterance is active retires that UID on worker
                tapDual.MarkSpeechStarted("u_live_keep", routeEpoch: 5, AudioDeviceBucket.BuiltInMic);
                tapDual.MarkSpeechStopped("u_ooo_stop", 100); // aborted (mismatch), must retire u_ooo_stop
                VoiceSpeakerUtteranceEvaluation? oooRes = await tapDual.GetEvaluationAsync("u_ooo_stop", maxWaitMs: 500.0);
                tapDual.MarkSpeechStarted("u_ooo_stop", routeEpoch: 5, AudioDeviceBucket.BuiltInMic); // stale Start ignored
                tapDual.AppendPcm24kChunk(MakeSine24kPcmBytes(300), routeEpoch: 5, AudioDeviceBucket.BuiltInMic);
                tapDual.MarkSpeechStopped("u_live_keep", 300); // u_live_keep must STILL be active and complete cleanly!
                VoiceSpeakerUtteranceEvaluation? liveKeepEval = await tapDual.GetEvaluationAsync("u_live_keep", maxWaitMs: 1_000.0);

                check(
                    fastEval is { IsCrossRouteOrIncomplete: false } &&
                    evalOvfA is { IsCrossRouteOrIncomplete: false } &&
                    evalOvfB is not null &&
                    (!evalOvfB.IsCrossRouteOrIncomplete || tapDual.ConsumeRetainedPcm("u_ovf_B") is null) &&
                    oooRes is null &&
                    liveKeepEval is { IsCrossRouteOrIncomplete: false },
                    "v1.62 #139: VoiceSpeakerAudioTap pre-registers Stop slot, attributes overflow in FIFO order, and retires out-of-order Stops");
            }
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    private sealed class MockVoiceSocket : IVoiceSocketAdapter
    {
        private readonly Queue<string?> _incoming;
        private readonly ManualResetEventSlim? _blockReceive;
        public List<string> Sent { get; } = [];
        public WebSocketState State { get; private set; } = WebSocketState.None;
        public bool Closed { get; private set; }

        public MockVoiceSocket(IEnumerable<string?> incoming, ManualResetEventSlim? blockReceive = null)
        {
            _incoming = new Queue<string?>(incoming);
            _blockReceive = blockReceive;
        }

        public Task ConnectAsync(Uri uri, IReadOnlyDictionary<string, string>? headers, CancellationToken ct)
        {
            State = WebSocketState.Open;
            return Task.CompletedTask;
        }

        public Task SendTextAsync(string json, CancellationToken ct)
        {
            Sent.Add(json);
            return Task.CompletedTask;
        }

        public async Task<string?> ReceiveTextAsync(CancellationToken ct)
        {
            if (_blockReceive is not null)
                await Task.Run(() => _blockReceive.Wait(ct), ct).ConfigureAwait(false);
            return _incoming.Count > 0 ? _incoming.Dequeue() : null;
        }

        public Task CloseAsync(WebSocketCloseStatus status, string? statusDescription, CancellationToken ct)
        {
            Closed = true;
            State = WebSocketState.Closed;
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync()
        {
            State = WebSocketState.Closed;
            return ValueTask.CompletedTask;
        }
    }

    private sealed class RecordingTelemetrySink : ITelemetrySink
    {
        public List<(string Name, Dictionary<string, object?> Fields)> Events { get; } = [];
        private int _uid;

        public string? TelemetryDirectory => null;
        public string AllocateUtteranceId() => $"u{Interlocked.Increment(ref _uid):000}";
        public string? SaveFrame(int turn, int step, string tag, byte[] jpeg) => null;
        public string? GenerateHtmlReport() => null;

        public void RecordEvent(string eventName, int turnId, IReadOnlyDictionary<string, object?>? fields = null)
        {
            lock (Events)
            {
                Events.Add((eventName, fields is null ? new Dictionary<string, object?>() : new Dictionary<string, object?>(fields)));
            }
        }
    }

    private static async Task TestDualRailDiarizationClientAsync(Action<bool, string> check)
    {
        // 1. Trigger policy gates
        check(
            !DualRailTriggerPolicy.ShouldTrigger(false, false, VoiceInteractionMode.MeetingAssist, 3_000, true, false) &&
            !DualRailTriggerPolicy.ShouldTrigger(true, true, VoiceInteractionMode.MeetingAssist, 3_000, true, false) &&
            !DualRailTriggerPolicy.ShouldTrigger(true, false, VoiceInteractionMode.MeetingAssist, 3_000, true, isUrgentBrake: true) &&
            !DualRailTriggerPolicy.ShouldTrigger(true, false, VoiceInteractionMode.MeetingAssist, 1_499, true, false) &&
            !DualRailTriggerPolicy.ShouldTrigger(true, false, VoiceInteractionMode.Personal, 2_500, localOverlapDetected: false, false) &&
            DualRailTriggerPolicy.ShouldTrigger(true, false, VoiceInteractionMode.MeetingAssist, 1_500, false, false) &&
            DualRailTriggerPolicy.ShouldTrigger(true, false, VoiceInteractionMode.Personal, 2_000, localOverlapDetected: true, false),
            "v1.62 #139: DualRailTriggerPolicy enforces default-off, degraded, brake, 1500ms floor, MeetingAssist, and 2000ms+overlap");

        // 2. Wire payload honors CrossRequestSpeakerTracking == false by omitting speaker_references & sanitizes keywords
        var optOutCfg = new DualRailDiarizationConfiguration(
            enabled: true,
            model: "mai-transcribe-2",
            endpoint: "https://myres.openai.azure.com",
            crossRequestSpeakerTracking: false,
            speakerReferences: [new DualRailSpeakerReference("owner", new byte[320], "Owner")],
            keywords: ["Sky,dive", new string('k', 80)]);
        string optOutJson = JsonSerializer.Serialize(DualRailDiarizationClient.MakeSessionUpdatePayload(optOutCfg, sampleRateOverride: 24_000));
        Uri wsUri = DualRailDiarizationClient.BuildWebSocketUri(optOutCfg);
        check(
            wsUri.AbsoluteUri == "wss://myres.cognitiveservices.azure.com/voice-live/realtime?api-version=v1&intent=transcription" &&
            optOutJson.Contains("\"cross_request_speaker_tracking\":false", StringComparison.Ordinal) &&
            !optOutJson.Contains("speaker_references", StringComparison.Ordinal) &&
            optOutJson.Contains("\"rate\":24000", StringComparison.Ordinal) &&
            optOutJson.Contains("\"Sky dive\"", StringComparison.Ordinal) &&
            !optOutJson.Contains(new string('k', 51), StringComparison.Ordinal),
            "v1.62 #139: DualRail session.update omits speaker_references when tracking=false and sanitizes keywords/URL");

        // 3. Full mock WebSocket handshake + multi-speaker segment/phrase parsing
        var telemetry = new RecordingTelemetrySink();
        MockVoiceSocket? lastSocket = null;
        var okCfg = new DualRailDiarizationConfiguration(enabled: true, endpoint: "https://myres.cognitiveservices.azure.com");
        using var okClient = new DualRailDiarizationClient(
            okCfg,
            headersOverride: _ => Task.FromResult<IReadOnlyDictionary<string, string>>(new Dictionary<string, string> { ["api-key"] = "test" }),
            socketFactory: () => lastSocket = new MockVoiceSocket(
            [
                "{\"type\":\"session.created\"}",
                "{\"type\":\"session.updated\"}",
                "{\"type\":\"conversation.item.input_audio_transcription.completed\",\"item_id\":\"it_1\",\"transcript\":\"Hi / Hello\",\"segments\":[{\"id\":\"s1\",\"speaker\":\"speaker_1\",\"start\":0.0,\"end\":1.2,\"text\":\"Hi\"},{\"id\":\"s2\",\"speaker\":\"speaker_2\",\"start\":1.2,\"end\":2.4,\"text\":\"Hello\"}],\"phrases\":[{\"speaker\":\"speaker_1\",\"text\":\"Hi\",\"offset_milliseconds\":0,\"duration_milliseconds\":1200}]}"
            ]),
            telemetry: telemetry);

        DualRailDiarizationResult? res = await okClient.DiarizeIfTriggeredAsync(
            new byte[12_800], 24_000, VoiceInteractionMode.MeetingAssist, 2_000, false, false);
        check(
            res is not null &&
            res.OrderedSpeakers.SequenceEqual(["speaker_1", "speaker_2"]) &&
            res.FormattedMultiSpeakerTranscript == "[speaker_1] Hi / [speaker_2] Hello" &&
            res.Phrases.Count == 1 &&
            lastSocket is { Closed: true } &&
            lastSocket.Sent.Any(static s => s.Contains("input_audio_buffer.commit", StringComparison.Ordinal)) &&
            telemetry.Events.Any(static e => e.Name == "voice.dual_rail_completed"),
            "v1.62 #139: DualRailDiarizationClient executes Voice Live handshake and parses multi-speaker segments/phrases");

        // 4. Session auto-degrade on diarization_not_supported emits 1 structured event (no raw server message) & blocks retries
        var degradeTelemetry = new RecordingTelemetrySink();
        using var degradeClient = new DualRailDiarizationClient(
            okCfg,
            headersOverride: _ => Task.FromResult<IReadOnlyDictionary<string, string>>(new Dictionary<string, string> { ["api-key"] = "test" }),
            socketFactory: () => new MockVoiceSocket(
            [
                "{\"type\":\"session.created\"}",
                "{\"type\":\"error\",\"error\":{\"code\":\"diarization_not_supported\",\"status\":400,\"message\":\"SENSITIVE_RAW_SERVER_DETAIL\"}}"
            ]),
            telemetry: degradeTelemetry);

        DualRailDiarizationResult? d1 = await degradeClient.DiarizeIfTriggeredAsync(
            new byte[3_200], 24_000, VoiceInteractionMode.MeetingAssist, 2_000, false, false);
        DualRailDiarizationResult? d2 = await degradeClient.DiarizeIfTriggeredAsync(
            new byte[3_200], 24_000, VoiceInteractionMode.MeetingAssist, 2_000, false, false);
        var degEvents = degradeTelemetry.Events.Where(static e => e.Name == "voice.dual_rail_degraded").ToList();
        bool noRawMessageLeaked = degEvents.All(static e =>
            !e.Fields.Values.Any(v => v?.ToString()?.Contains("SENSITIVE_RAW_SERVER_DETAIL", StringComparison.Ordinal) == true));
        check(
            d1 is null && d2 is null &&
            degradeClient.IsDegradedForSession &&
            degradeClient.DegradedReason == "diarization_not_supported" &&
            degradeClient.DegradationEventCount == 1 &&
            degradeClient.RequestCount == 1 &&
            degEvents.Count == 1 && noRawMessageLeaked,
            "v1.62 #139: DualRailDiarizationClient auto-degrades once per session without leaking raw server error strings");

        // 5. Single-flight skips concurrent second turn cleanly
        using var gate = new ManualResetEventSlim(false);
        using var sfClient = new DualRailDiarizationClient(
            okCfg,
            headersOverride: _ => Task.FromResult<IReadOnlyDictionary<string, string>>(new Dictionary<string, string> { ["api-key"] = "test" }),
            socketFactory: () => new MockVoiceSocket(["{\"type\":\"session.created\"}", "{\"type\":\"session.updated\"}", "{\"type\":\"conversation.item.input_audio_transcription.completed\",\"item_id\":\"x\",\"transcript\":\"ok\",\"segments\":[]}"], gate));
        Task<DualRailDiarizationResult?> t1 = sfClient.DiarizeIfTriggeredAsync(new byte[3_200], 24_000, VoiceInteractionMode.MeetingAssist, 2_000, false, false);
        await Task.Delay(40);
        DualRailDiarizationResult? skipped = await sfClient.DiarizeIfTriggeredAsync(new byte[3_200], 24_000, VoiceInteractionMode.MeetingAssist, 2_000, false, false);
        gate.Set();
        _ = await t1;
        check(skipped is null && sfClient.RequestCount == 1,
            "v1.62 #139: DualRailDiarizationClient enforces single-flight and skips overlapping requests without queuing");
    }

    private sealed class CapturingStubModel : IAgentModelClient
    {
        public List<ModelTurnRequest> Requests { get; } = [];
        public int SpeculativeStarts { get; private set; }
        public bool SupportsSpeculativeResponses => true;
        public TaskCompletionSource<bool>? BlockNextTurnGate { get; set; }
        public TaskCompletionSource<bool>? NextTurnEntered { get; set; }
        public void ResetConversation() { }
        public Task<Guid?> StartSpeculativeResponseAsync(ModelTurnRequest request, CancellationToken ct = default)
        {
            SpeculativeStarts++;
            return Task.FromResult<Guid?>(Guid.NewGuid());
        }
        public async Task<ModelTurnOutcome> StreamTurnAsync(ModelTurnRequest request, Action<string> onTextDelta, CancellationToken ct)
        {
            Requests.Add(request);
            NextTurnEntered?.TrySetResult(true);
            if (BlockNextTurnGate is { } gate)
            {
                BlockNextTurnGate = null;
                await gate.Task.WaitAsync(ct).ConfigureAwait(false);
            }
            onTextDelta("say \"OK\"\ndone\n");
            return new ModelTurnOutcome("say \"OK\"\ndone\n", null, "completed", true, null, 1);
        }
    }

    private sealed class MinimalDesktopStub : IDesktopEnvironment
    {
        public string ActiveAppName => "TestApp";
        public string ActiveWindowTitle => "TestWin";
        public IReadOnlyList<string> HeldInputs => [];
        public uint GetLastInputTick() => 1;
        public Task<bool> RestoreExternalFocusAsync(CancellationToken ct) => Task.FromResult(true);
        public Task<CapturedFrame> CaptureScreenAsync(bool highDetail, PixelRect? roiOnFullImage, CancellationToken ct) =>
            Task.FromResult(new CapturedFrame(1, DateTimeOffset.UtcNow, [0xFF, 0xD8, 0xFF, 0xD9], 1280, 720, new PixelRect(0, 0, 1280, 720), 1, 10, "TestApp", "TestWin"));
        public async Task<(CapturedFrame Frame, bool Changed, bool Settled)> WaitForSettleAsync(CapturedFrame baseline, int maxWaitMs, CancellationToken ct) =>
            (await CaptureScreenAsync(false, null, ct), false, true);
        public Task<ToolExecutionResult> ExecuteDesktopActionAsync(
            WireCommand command,
            CapturedFrame activeFrame,
            DesktopPixel? anchoredPixel,
            (double X, double Y)? anchoredImagePoint,
            CancellationToken ct) =>
            Task.FromResult(ToolExecutionResult.Success("ok"));
        public Task<int> ReleaseAllHeldInputsAsync() => Task.FromResult(0);
        public Task<IReadOnlyList<WindowDescriptor>> ListWindowsAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<WindowDescriptor>>([]);
    }

    private sealed class MinimalOverlayStub : IOverlayPresenter
    {
        public Task<ToolExecutionResult> ApplyOverlayAsync(WireCommand command, CapturedFrame? activeFrame, CancellationToken ct) =>
            Task.FromResult(ToolExecutionResult.Success("ok"));
        public Task ShowAgentCursorAsync(DesktopPixel pixel, bool clickPulse, CancellationToken ct) => Task.CompletedTask;
        public Task HideAgentCursorAsync(CancellationToken ct) => Task.CompletedTask;
        public string DescribeVisibleOverlays() => string.Empty;
    }

    private sealed class MinimalArchiveStub : IScreenArchive
    {
        public int RecordFrame(byte[] jpeg, int width, int height, string app, string windowTitle, string action, string hint) => 1;
        public IReadOnlyList<ArchivedFrameInfo> QueryList(string? filter = null) => [];
        public IReadOnlyList<FrameAttachment> RecallFrames(RecallScreenAction query) => [];
    }

    private sealed class MinimalMemoryStub : IMemoryStore
    {
        public string ReadMemory(string? fileName = null) => string.Empty;
        public string PatchMemory(string fileName, string content, string mode) => string.Empty;
    }

    private sealed class RecordingHttpHandler : HttpMessageHandler
    {
        public List<string> RequestBodies { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string body = request.Content is not null ? await request.Content.ReadAsStringAsync(cancellationToken) : string.Empty;
            RequestBodies.Add(body);
            const string sse =
                "event: response.output_text.delta\n" +
                "data: {\"type\":\"response.output_text.delta\",\"delta\":\"done\\n\"}\n\n" +
                "event: response.completed\n" +
                "data: {\"type\":\"response.completed\",\"response\":{\"id\":\"resp_test_1\",\"status\":\"completed\",\"output\":[{\"type\":\"message\",\"content\":[{\"type\":\"output_text\",\"text\":\"done\\n\"}]}]}}\n\n";
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(sse, Encoding.UTF8, "text/event-stream")
            };
        }
    }

    private static async Task TestAgentSessionShadowActiveAndEphemeralAmbientAsync(Action<bool, string> check)
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"skydive-v162-sess-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            double monoNow = 200.0;
            var near = new AcousticProximityMetrics(20.0, 0.05, 0.005, 8.0, AcousticProximityBand.Near);
            var highOther = new SpeakerMatchResult(SpeakerLabel.Other(1), 0.12f, SpeakerMatchConfidence.High, true, 1_800, AudioDeviceBucket.BuiltInMic, near, false);
            var highOwner = new SpeakerMatchResult(SpeakerLabel.Owner, 0.88f, SpeakerMatchConfidence.High, true, 1_800, AudioDeviceBucket.BuiltInMic, near, false);

            // 1. Default SHADOW mode: emits privacy-safe voice.speaker_shadow (no raw text!), NEVER drops high-conf other_1,
            //    injects ZERO [Voice admission]/[Recent ambient], and NEVER writes voiceprint file!
            var shadowModel = new CapturingStubModel();
            var shadowTelemetry = new RecordingTelemetrySink();
            string shadowProfilePath = Path.Combine(tempDir, "shadow-profiles.json");
            var shadowStore = new SpeakerProfileStore(shadowProfilePath, loadFromDisk: false);
            using (var shadowSession = new AgentSession(
                shadowModel,
                SkydiveWireProtocol.Default,
                new MinimalDesktopStub(),
                new MinimalOverlayStub(),
                shadowTelemetry,
                new MinimalArchiveStub(),
                new MinimalMemoryStub(),
                new AgentSessionOptions { SpeakerAdmissionMode = SpeakerAdmissionRuntimeMode.Shadow },
                monotonicNowProvider: () => monoNow,
                speakerProfileStore: shadowStore))
            {
                shadowSession.SpeakerMatchOverrideForTesting = (_, _) => highOther;
                shadowSession.OnVoiceSessionStarted();
                shadowSession.OnVoiceSpeechStarted("u001");
                var report = await shadowSession.HandleVoiceFinalTranscriptAsync("同事闲聊内容SECRET", null, "u001");
                var shadowEvent = shadowTelemetry.Events.FirstOrDefault(static e => e.Name == "voice.speaker_shadow");
                bool noRawTextInShadow = shadowEvent.Fields is not null &&
                                         !shadowEvent.Fields.Values.Any(v => v?.ToString()?.Contains("SECRET", StringComparison.Ordinal) == true);
                check(
                    report is { Completed: true } &&
                    shadowModel.Requests.Count == 1 &&
                    !shadowModel.Requests[0].Instructions.Contains("## Voice admission", StringComparison.Ordinal) &&
                    !shadowModel.Requests[0].UserText.Contains("[Voice admission]", StringComparison.Ordinal) &&
                    shadowModel.Requests[0].EphemeralUserContextProvider is null &&
                    shadowEvent.Name == "voice.speaker_shadow" &&
                    noRawTextInShadow &&
                    shadowSession.RouterRecentAmbientBuffer.ActiveCount(monoNow) == 0 &&
                    !File.Exists(shadowProfilePath),
                    "v1.62 #139: Default shadow mode preserves Tier-1 prompt byte-identically and logs privacy-safe telemetry without dropping or persisting");
            }

            // 2. ACTIVE mode: suppresses pre-Final speculation, buffers high-conf non-owner chatter strictly in RAM
            //    RecentAmbientBuffer, admits Owner turn with [Voice admission] + live-pruned EphemeralUserContextProvider!
            var activeModel = new CapturingStubModel();
            var activeTelemetry = new RecordingTelemetrySink();
            using (var activeSession = new AgentSession(
                activeModel,
                SkydiveWireProtocol.Default,
                new MinimalDesktopStub(),
                new MinimalOverlayStub(),
                activeTelemetry,
                new MinimalArchiveStub(),
                new MinimalMemoryStub(),
                new AgentSessionOptions
                {
                    SpeakerAdmissionMode = SpeakerAdmissionRuntimeMode.Active,
                    SpeculativePartialAsrEnabled = true
                },
                monotonicNowProvider: () => monoNow))
            {
                activeSession.SpeakerMatchOverrideForTesting = (uid, _) => uid == "u001" ? highOther : highOwner;
                activeSession.OnVoiceSessionStarted();
                activeSession.OnVoiceSpeechStarted("u001");
                activeSession.OnVoiceSpeechStopped(new SpeechUtteranceMetrics(0.05, 0.03, 1800, 45), "u001", "同事闲聊");
                // Speculative inference MUST be disabled in Active speaker admission mode!
                bool specBlockedInActive = activeModel.SpeculativeStarts == 0;

                // Non-owner Final is suppressed (returns null) and routed strictly to RAM RecentAmbientBuffer
                var suppressed = await activeSession.HandleVoiceFinalTranscriptAsync("中午去吃面吗？", null, "u001");
                bool suppressedOk = suppressed is null &&
                                    activeModel.Requests.Count == 0 &&
                                    activeSession.RouterRecentAmbientBuffer.ActiveCount(monoNow) == 1;

                // Owner desktop command admits with [Voice admission] in UserText and [Recent ambient] ONLY in EphemeralUserContextProvider!
                monoNow += 2.0;
                activeSession.OnVoiceSpeechStarted("u002");
                var ownerReport = await activeSession.HandleVoiceFinalTranscriptAsync("打开记事本", null, "u002");
                ModelTurnRequest? ownerReq = activeModel.Requests.LastOrDefault();
                string? ephLive = ownerReq?.EphemeralUserContextProvider?.Invoke();
                // Codex R1 P1 #7: Clearing speaker profiles revokes _voiceAdmissionEpoch so retries immediately yield null!
                bool cleared1 = await activeSession.ClearSpeakerProfilesAsync();
                string? ephAfterClear = ownerReq?.EphemeralUserContextProvider?.Invoke();

                // Codex R1 P1 #5 + R2 P1 #3 + P2 #1: Preempted admitted Owner fragment A + suppressed bystander successor B
                // MUST flush A, carry A's admitted EffectiveUserInput/EffectiveUtteranceId (NEVER B's text!), AND keep A's [Voice admission] header!
                activeSession.OnVoiceSpeechStarted("u003");
                activeSession.OnVoiceSpeechStarted("u004"); // preempts u003
                var deferredA = await activeSession.HandleVoiceFinalTranscriptAsync("打开浏览器", null, "u003");
                int reqCountBeforeB = activeModel.Requests.Count;
                activeSession.SpeakerMatchOverrideForTesting = (uid, _) => uid == "u004" ? highOther : highOwner;
                var flushedBySuppressedB = await activeSession.HandleVoiceFinalTranscriptAsync("今天天气不错", null, "u004");
                ModelTurnRequest? flushedReqA = activeModel.Requests.LastOrDefault();

                // Codex R2 P1 #1 + R3 P1 #1: Compound brake B ("别发，改给玉林") retires BOTH already-buffered A
                // AND a preempted A whose Final arrives AFTER B's brake!
                activeSession.SpeakerMatchOverrideForTesting = (uid, _) => uid is "u006" or "u008" ? highOther : highOwner;
                activeSession.OnVoiceSpeechStarted("u005");
                activeSession.OnVoiceSpeechStarted("u006"); // preempts u005
                _ = await activeSession.HandleVoiceFinalTranscriptAsync("发送草稿", null, "u005");
                int reqCountBeforeCompoundBrake = activeModel.Requests.Count;
                var compoundIdleResult = await activeSession.HandleVoiceFinalTranscriptAsync("别发，改给玉林", null, "u006");
                // B's compound brake arrives BEFORE u007's Final -> u007's late Final MUST ALSO be retired!
                activeSession.OnVoiceSpeechStarted("u007");
                activeSession.OnVoiceSpeechStarted("u008"); // preempts u007
                var compoundBeforeA = await activeSession.HandleVoiceFinalTranscriptAsync("别发，改给玉林", null, "u008");
                var lateRetiredA = await activeSession.HandleVoiceFinalTranscriptAsync("发送草稿", null, "u007");
                bool compoundRetiredPredecessor =
                    compoundIdleResult is null &&
                    compoundBeforeA is null &&
                    lateRetiredA is null &&
                    activeModel.Requests.Count == reqCountBeforeCompoundBrake;

                // Codex R2 P1 #4: Cancelled UID is terminally resolved — 1st late Final emits cancelled telemetry,
                // 2nd duplicate Final is rejected without re-admitting!
                activeSession.SpeakerMatchOverrideForTesting = (_, _) => highOwner;
                activeSession.OnVoiceSpeechStarted("u_cancel");
                activeSession.OnVoiceSpeechStopped(new SpeechUtteranceMetrics(0.05, 0.03, 500, 30), "u_cancel", "打开计算器");
                await activeSession.InterruptAsync("user_cancel");
                int reqCountBeforeCancel = activeModel.Requests.Count;
                var cancelFinal1 = await activeSession.HandleVoiceFinalTranscriptAsync("打开计算器", null, "u_cancel");
                var cancelFinal2 = await activeSession.HandleVoiceFinalTranscriptAsync("打开计算器", null, "u_cancel");
                bool cancelTerminalOk =
                    cancelFinal1 is null &&
                    cancelFinal2 is null &&
                    activeModel.Requests.Count == reqCountBeforeCancel &&
                    activeTelemetry.Events.Count(e => e.Name == "voice.cancelled_transcript_discarded") == 1;

                // Codex R2 P1 #2: Late revised compound Final after an earlier PartialBrake on Turn 1
                // MUST preserve Turn 1's brakedTurnEpoch and NEVER stop replacement Turn 2!
                var turn1Entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                var turn1Gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                activeModel.NextTurnEntered = turn1Entered;
                activeModel.BlockNextTurnGate = turn1Gate;
                activeSession.SpeakerMatchOverrideForTesting = (_, _) => highOwner;
                activeSession.OnVoiceSpeechStarted("u_t1");
                Task<AgentTurnReport?> turn1Task = activeSession.HandleVoiceFinalTranscriptAsync("打开画图", null, "u_t1");
                await turn1Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));

                // Partial brake on Turn 1 by u_pb
                activeSession.OnVoiceSpeechStarted("u_pb");
                activeSession.OnVoicePartialTranscript("别发", "u_pb", new SpeechUtteranceMetrics(0.10, 0.06, 400, 30), identityVerified: true);
                turn1Gate.TrySetResult(true);
                AgentTurnReport? turn1Report = await turn1Task;
                // Wait briefly for CheckPartialBrake's async InterruptInternalAsync to settle Turn 1's epoch
                for (int w = 0; w < 40 && activeSession.HasActiveTurn; w++)
                    await Task.Delay(10);
                await Task.Delay(25);

                // Start replacement Turn 2 (new TurnEpoch!)
                var turn2Entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                var turn2Gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                activeModel.NextTurnEntered = turn2Entered;
                activeModel.BlockNextTurnGate = turn2Gate;
                activeSession.OnVoiceSpeechStarted("u_t2");
                Task<AgentTurnReport?> turn2Task = activeSession.HandleVoiceFinalTranscriptAsync("打开设置", null, "u_t2");
                await turn2Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));

                // Late revised compound Final for u_pb from suppressed high-conf other_1 MUST NOT stop Turn 2!
                activeSession.SpeakerMatchOverrideForTesting = (uid, _) => uid == "u_pb" ? highOther : highOwner;
                var latePbResult = await activeSession.HandleVoiceFinalTranscriptAsync("别发，改给玉林", null, "u_pb");
                bool turn2StillAlive = activeSession.HasActiveTurn;
                turn2Gate.TrySetResult(true);
                AgentTurnReport? turn2Report = await turn2Task;
                bool latePbDidNotKillTurn2 = turn1Report is { Interrupted: true } && latePbResult is null && turn2StillAlive && turn2Report is { Completed: true, Interrupted: false };

                // Codex R4 P1: Within the same TurnEpoch, if A -> B -> C start in order and A's late BrakeOnly
                // Final arrives LAST, A MUST NOT retire successor B or clear foreground C's watchdog/HUD!
                activeSession.SpeakerMatchOverrideForTesting = (uid, _) => uid == "u_seq_A" ? highOther : highOwner;
                activeSession.OnVoiceSpeechStarted("u_seq_A");
                activeSession.OnVoiceSpeechStarted("u_seq_B"); // preempts A
                activeSession.OnVoiceSpeechStarted("u_seq_C"); // preempts B; C is foreground
                // B's Final arrives first and buffers in _unactedVoiceBuffer
                var seqBDeferred = await activeSession.HandleVoiceFinalTranscriptAsync("打开备忘录", null, "u_seq_B");
                // A's late BrakeOnly Final arrives while C is foreground -> MUST preserve B and leave C alive!
                var seqALateBrake = await activeSession.HandleVoiceFinalTranscriptAsync("别发，改给玉林", null, "u_seq_A");
                // C's Final arrives -> MUST execute coalesced B + C (proving B was NOT retired by A's late brake!)
                var seqCReport = await activeSession.HandleVoiceFinalTranscriptAsync("新建笔记", null, "u_seq_C");
                bool lateBrakePreservedSuccessors =
                    seqBDeferred is null &&
                    seqALateBrake is null &&
                    seqCReport is { Completed: true } &&
                    (seqCReport.EffectiveUserInput?.Contains("打开备忘录", StringComparison.Ordinal) ?? false) &&
                    (seqCReport.EffectiveUserInput?.Contains("新建笔记", StringComparison.Ordinal) ?? false);

                // Concurrent ClearSpeakerProfilesAsync shares single in-flight task (never misreports busy as failure!)
                Task<bool> c1 = activeSession.ClearSpeakerProfilesAsync();
                Task<bool> c2 = activeSession.ClearSpeakerProfilesAsync();
                bool[] clearBoth = await Task.WhenAll(c1, c2);

                check(
                    specBlockedInActive && suppressedOk &&
                    ownerReport is { Completed: true } &&
                    ownerReq is not null &&
                    ownerReq.Instructions.Contains("## Voice admission", StringComparison.Ordinal) &&
                    ownerReq.UserText.Contains("[Voice admission]", StringComparison.Ordinal) &&
                    !ownerReq.UserText.Contains("[Recent ambient]", StringComparison.Ordinal) &&
                    (ephLive?.Contains("中午去吃面吗？", StringComparison.Ordinal) ?? false) &&
                    cleared1 && ephAfterClear is null &&
                    deferredA is null &&
                    flushedBySuppressedB is { Completed: true, EffectiveUserInput: "打开浏览器", EffectiveUtteranceId: "u003" } &&
                    (flushedReqA?.UserText.Contains("[Voice admission]", StringComparison.Ordinal) ?? false) &&
                    activeModel.Requests.Count == reqCountBeforeB + 4 &&
                    compoundRetiredPredecessor &&
                    cancelTerminalOk &&
                    latePbDidNotKillTurn2 &&
                    lateBrakePreservedSuccessors &&
                    clearBoth[0] && clearBoth[1],
                    "v1.62 #139: Active mode preserves lineage admission, reports admitted prompt, orders compound brake retirement, isolates stale PartialBrake epoch, terminally cancels UIDs, and shares single-flight clear");
            }

            // 2b. Codex R2 P1 #5 & #11: Shadow mode NEVER drops a Final during ClearSpeakerProfilesAsync,
            //     and Steering classifies pure raw text without [Voice admission] header corruption!
            var shadowClearModel = new CapturingStubModel();
            var shadowClearTelemetry = new RecordingTelemetrySink();
            using (var shadowClearSession = new AgentSession(
                shadowClearModel,
                SkydiveWireProtocol.Default,
                new MinimalDesktopStub(),
                new MinimalOverlayStub(),
                shadowClearTelemetry,
                new MinimalArchiveStub(),
                new MinimalMemoryStub(),
                new AgentSessionOptions { SpeakerAdmissionMode = SpeakerAdmissionRuntimeMode.Shadow },
                monotonicNowProvider: () => monoNow))
            {
                shadowClearSession.OnVoiceSessionStarted();
                shadowClearSession.OnVoiceSpeechStarted("u_sh_clr");
                shadowClearSession.SpeakerAudioTap.MarkSpeechStarted("u_sh_clr");
                shadowClearSession.SpeakerAudioTap.MarkSpeechStopped("u_sh_clr", 500);
                Task<bool> clearTask = shadowClearSession.ClearSpeakerProfilesAsync();
                var shadowReport = await shadowClearSession.HandleVoiceFinalTranscriptAsync("打开记事本", null, "u_sh_clr");
                _ = await clearTask;

                // Pure raw text steering classification + SteeringInbox metadata propagation
                var inbox = new SteeringInbox();
                SteeringFragment fragIncomplete = VoiceRouter.ClassifySteering("打开");
                SteeringFragment fragRedirect = VoiceRouter.ClassifySteering("别发，改给玉林");
                inbox.Enqueue(new SteeringInboxItem("s1", "打开", "[Voice admission] speaker=owner"), fragIncomplete, 10.0, () => true);
                inbox.Enqueue(new SteeringInboxItem("s2", "微信", "[Voice admission] speaker=owner"), SteeringFragment.Complete, 10.1, () => true);
                var delivered = inbox.Deliver(forGeneration: 1);

                check(
                    shadowReport is { Completed: true } &&
                    shadowClearModel.Requests.Count == 1 &&
                    fragIncomplete == SteeringFragment.Incomplete &&
                    fragRedirect == SteeringFragment.Redirect &&
                    delivered.Count == 1 &&
                    !delivered[0].Text.Contains("[Voice admission]", StringComparison.Ordinal) &&
                    delivered[0].AdmissionHeader == "[Voice admission] speaker=owner",
                    "v1.62 #139: Shadow mode never drops Finals during ClearSpeakerProfiles, and Steering keeps raw text separate from [Voice admission] metadata");
            }

            // 3. TerraResponsesClient privacy isolation: ephemeral [Recent ambient] is sent on the wire with store=false,
            //    NEVER enters _window history, and invalidates server chain cleanly!
            var httpHandler = new RecordingHttpHandler();
            var conn = new AzureConnection(_ => ValueTask.FromResult("test-token"), k => k == SkydiveEnvConfig.AzureEndpointEnvVar ? "https://myres.openai.azure.com" : null);
            using var terra = new TerraResponsesClient(
                conn,
                httpHandler,
                new TerraClientOptions { EnableChaining = true },
                telemetry: new RecordingTelemetrySink());

            await terra.StreamTurnAsync(
                new ModelTurnRequest(
                    "System prompt",
                    "Turn 1 clean prompt",
                    [],
                    EphemeralUserContextProvider: () => "[Recent ambient]\n- [-2s] other_1 (near): \"AMBIENT_SECRET\""),
                _ => { },
                CancellationToken.None);

            // Follow-up Turn 2 MUST NOT replay AMBIENT_SECRET or chain from resp_test_1!
            await terra.StreamTurnAsync(
                new ModelTurnRequest("System prompt", "Turn 2 follow-up", []),
                _ => { },
                CancellationToken.None);

            check(
                httpHandler.RequestBodies.Count == 2 &&
                httpHandler.RequestBodies[0].Contains("AMBIENT_SECRET", StringComparison.Ordinal) &&
                httpHandler.RequestBodies[0].Contains("\"store\":false", StringComparison.Ordinal) &&
                !httpHandler.RequestBodies[1].Contains("AMBIENT_SECRET", StringComparison.Ordinal) &&
                !httpHandler.RequestBodies[1].Contains("resp_test_1", StringComparison.Ordinal),
                "v1.62 #139: TerraResponsesClient sends ephemeral ambient with store=false and never retains it in history or server chain");
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }
}
