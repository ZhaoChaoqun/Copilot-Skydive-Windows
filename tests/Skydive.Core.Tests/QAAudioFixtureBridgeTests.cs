using System.Buffers.Binary;
using System.Text.Json;
using Skydive.Core;

namespace Skydive.Core.Tests;

/// <summary>
/// Unit tests for v1.19 Wave 1 (macOS PR #69 Windows native parity):
/// strictly opt-in QAAudioFixtureConfiguration, Windows QASandboxPolicy, 24kHz WAV fixture decoding &amp;
/// -55 dBFS room noise floor, monotonic 40ms QAAudioFixtureSource accounting &amp; cancellation,
/// 10-command QARpcDispatcher, and TelemetryLogger mono_ns JSONL schema.
/// </summary>
public static class QAAudioFixtureBridgeTests
{
    public static async Task RunAsync(Action<bool, string> check)
    {
        TestOptInConfigurationAndIsolatedPaths(check);
        TestWindowsSandboxPolicy(check);
        TestWavDecoderAndNoiseFloor(check);
        await TestAudioFixtureSourceDeliveryAndCancelAsync(check);
        await TestRpcDispatcherWhitelistAndTelemetryMonoNsAsync(check);
    }

    private static void TestOptInConfigurationAndIsolatedPaths(Action<bool, string> check)
    {
        bool offByDefault =
            QAAudioFixtureConfiguration.Resolve(["app.exe", "--qa-control-socket", @"\\.\pipe\skydive-qa"], _ => null) is null &&
            QAAudioFixtureConfiguration.Resolve(["app.exe"], k => k == "SKYDIVE_QA_AUDIO_IPC" ? "1" : null) is null &&
            QAAudioFixtureConfiguration.Resolve(["app.exe", "--qa-control-socket", "--qa-sandbox-mode"], k => k == "SKYDIVE_QA_AUDIO_IPC" ? "1" : null) is null &&
            QAAudioFixtureConfiguration.Resolve(["app.exe", "--qa-control-socket", new string('a', 110)], k => k == "SKYDIVE_QA_AUDIO_IPC" ? "1" : null) is null;

        var pipeCfg = QAAudioFixtureConfiguration.Resolve(
            ["app.exe", "--qa-control-socket", @"\\.\pipe\skydive-qa-123", "--qa-sandbox-mode"],
            k => k == "SKYDIVE_QA_AUDIO_IPC" ? "1" : null);
        var unixCfg = QAAudioFixtureConfiguration.Resolve(
            ["app.exe", "--qa-control-socket", @"C:\Temp\qa.sock"],
            k => k == "SKYDIVE_QA_AUDIO_IPC" ? "1" : null);

        string vfsDir = QAAudioFixtureConfiguration.MakeIsolatedVfsDirectory(4242, "abcd1234");
        string telDir = QAAudioFixtureConfiguration.MakeIsolatedTelemetryDirectory(4242, "abcd1234");
        bool pathsIsolated = vfsDir.StartsWith(QAAudioFixtureConfiguration.SandboxRootDirectory, StringComparison.OrdinalIgnoreCase) &&
                             telDir.StartsWith(QAAudioFixtureConfiguration.SandboxRootDirectory, StringComparison.OrdinalIgnoreCase) &&
                             vfsDir.EndsWith("vfs-4242-abcd1234", StringComparison.OrdinalIgnoreCase) &&
                             telDir.EndsWith("telemetry-4242-abcd1234", StringComparison.OrdinalIgnoreCase);

        check(offByDefault &&
              pipeCfg is { IsNamedPipe: true, PipeName: "skydive-qa-123", SandboxMode: true } &&
              unixCfg is { IsNamedPipe: false, SandboxMode: false } &&
              pathsIsolated,
            "v1.19 PR69: QAAudioFixtureConfiguration is strictly opt-in, supports Named Pipe & AF_UNIX, and isolates QA VFS/telemetry under temp sandbox");
    }

    private static void TestWindowsSandboxPolicy(Action<bool, string> check)
    {
        var disabled = new QASandboxPolicy(enabled: false);
        bool disabledAllows = disabled.CheckTargetProcess("olk.exe").Allowed &&
                              disabled.CheckTextTyping("Outlook", "SearchHost.exe").Allowed;

        var enabled = new QASandboxPolicy(enabled: true);
        bool blocksProtectedApps =
            !enabled.CheckTargetProcess("OUTLOOK.EXE").Allowed &&
            !enabled.CheckTargetProcess(@"C:\Program Files\WindowsApps\olk.exe").Allowed &&
            !enabled.CheckTargetProcess("ms-teams.exe").Allowed &&
            !enabled.CheckTargetProcess("slack").Allowed &&
            !enabled.CheckTargetProcess("SystemSettings.exe").Allowed &&
            !enabled.CheckTargetProcess("WeChat.exe").Allowed &&
            !enabled.CheckTargetProcess("Weixin.exe").Allowed;

        bool blocksSearchLauncher =
            !enabled.CheckTextTyping("Outlook", "SearchHost.exe").Allowed &&
            !enabled.CheckTextTyping("系统设置", "StartMenuExperienceHost.exe").Allowed &&
            !enabled.CheckTextTyping("微信", "SearchApp.exe").Allowed;

        bool allowsSandboxTargets =
            enabled.CheckTargetProcess("msedge.exe", "2048 Sandbox").Allowed &&
            enabled.CheckTextTyping("2048", "SearchHost.exe").Allowed &&
            enabled.CheckTextTyping("Hello Outlook mock", "msedge.exe", "Mock Mail").Allowed;

        check(disabledAllows && blocksProtectedApps && blocksSearchLauncher && allowsSandboxTargets,
            "v1.19 PR69: QASandboxPolicy blocks Outlook/olk/Teams/Slack/SystemSettings/WeChat & SearchHost queries while allowing sandbox apps");
    }

    private static void TestWavDecoderAndNoiseFloor(Action<bool, string> check)
    {
        // Decode 44.1kHz mono cue WAV (150ms -> 4 chunks of 40ms = 160ms @ 24kHz)
        byte[] wav44 = VoiceCueSynthesizer.SynthesizeWav(VoiceCueKind.StopListening);
        var chunks44 = QAWavFixtureDecoder.DecodeTo24kMono40msChunks(wav44);

        // Build synthetic 48kHz stereo 16-bit PCM WAV (80ms -> exactly 2 chunks of 40ms @ 24kHz)
        byte[] wav48 = BuildSyntheticPcm16Wav(sampleRate: 48000, channels: 2, durationMs: 80);
        var chunks48 = QAWavFixtureDecoder.DecodeTo24kMono40msChunks(wav48);

        uint prng = 0x12345678u;
        byte[] noise = QAWavFixtureDecoder.GenerateRoomNoiseFloorChunk(ref prng);
        var (noiseRms, _) = PcmResampler.ComputeRmsAndPeak(noise);

        bool validChunks = chunks44.Count >= 3 && chunks44.All(static c => c.Length == QAWavFixtureDecoder.ChunkBytes) &&
                           chunks48.Count == 2 && chunks48.All(static c => c.Length == QAWavFixtureDecoder.ChunkBytes);
        bool validNoiseFloor = noise.Length == QAWavFixtureDecoder.ChunkBytes &&
                               noiseRms > 0.0005 && noiseRms < 0.0035; // ~ -55 dBFS, strictly below 0.004 VAD/visual floor

        check(validChunks && validNoiseFloor,
            "v1.19 PR69: QAWavFixtureDecoder resamples 44.1k/48k WAV to 1920B 24kHz 40ms chunks and generates sub-0.004 -55 dBFS room noise");
    }

    private static async Task TestAudioFixtureSourceDeliveryAndCancelAsync(Action<bool, string> check)
    {
        // Fast 5ms simulated period so unit test verifies full monotonic delivery, inactive refusal, and cancellation in <100ms.
        var source = new QAAudioFixtureSource(chunkPeriodSeconds: 0.005);
        byte[] wav = BuildSyntheticPcm16Wav(sampleRate: 24000, channels: 1, durationMs: 120); // 3 chunks
        var chunks = QAWavFixtureDecoder.DecodeTo24kMono40msChunks(wav);

        // Enqueue while capture is inactive MUST fail immediately (never hang forever!)
        var inactiveOutcome = await source.EnqueueWavChunks("pb-inactive", chunks);
        bool refusedWhileInactive = !inactiveOutcome.Ok && inactiveOutcome.Error == "voice_capture_inactive";

        using var cts = new CancellationTokenSource();
        Task<QAPlaybackOutcome>? deliveredTask = null;
        Task<QAPlaybackOutcome>? cancelTask = null;
        bool cancelledBeforePlay = false;

        int received = 0;
        await foreach (byte[] chunk in source.Capture40msChunksAsync(cts.Token))
        {
            if (received == 0)
            {
                deliveredTask = source.EnqueueWavChunks("pb-1", chunks);
                cancelTask = source.EnqueueWavChunks("pb-cancel", chunks);
                cancelledBeforePlay = source.CancelPlayback("pb-cancel");
            }
            if (chunk.Length == QAWavFixtureDecoder.ChunkBytes)
                received++;
            // Stop immediately after receiving the final frame of pb-1 (chunk 4) to verify finally-completion!
            if (received >= 4)
            {
                cts.Cancel();
                break;
            }
        }

        var outcome = await deliveredTask!;
        var cancelOutcome = await cancelTask!;
        bool inactiveAfterStop = !source.IsCaptureActive;

        check(refusedWhileInactive && inactiveAfterStop &&
              outcome.Ok && !outcome.Cancelled && outcome.TotalFrames == 3 &&
              outcome.DeliveredFrames == 3 && outcome.DroppedFrames == 0 &&
              outcome.MediaDurationMs == 120.0 && outcome.EndMonoNs >= outcome.StartMonoNs &&
              cancelledBeforePlay && !cancelOutcome.Ok && cancelOutcome.Cancelled &&
              received >= 4,
            "v1.19 PR69: QAAudioFixtureSource refuses inactive play_wav, delivers frames with finally-guaranteed completion, and cancels queued playbacks");
    }

    private static async Task TestRpcDispatcherWhitelistAndTelemetryMonoNsAsync(Action<bool, string> check)
    {
        var fakeHost = new FakeRpcHost();
        var dispatcher = new QARpcDispatcher(fakeHost);

        string pingResp = await dispatcher.HandleRequestLineAsync("{\"id\":\"1\",\"cmd\":\"ping\"}", CancellationToken.None);
        string snapResp = await dispatcher.HandleRequestLineAsync("{\"id\":\"2\",\"cmd\":\"ui_snapshot\"}", CancellationToken.None);
        string muteResp = await dispatcher.HandleRequestLineAsync("{\"id\":\"3\",\"cmd\":\"toggle_mute\"}", CancellationToken.None);
        string playResp = await dispatcher.HandleRequestLineAsync("{\"id\":\"4\",\"cmd\":\"play_wav\",\"path\":\"sample.wav\",\"playback_id\":\"pb-9\"}", CancellationToken.None);
        string badResp = await dispatcher.HandleRequestLineAsync("{\"id\":\"5\",\"cmd\":\"rm_rf\"}", CancellationToken.None);

        using var pingDoc = JsonDocument.Parse(pingResp);
        using var snapDoc = JsonDocument.Parse(snapResp);
        using var muteDoc = JsonDocument.Parse(muteResp);
        using var playDoc = JsonDocument.Parse(playResp);
        using var badDoc = JsonDocument.Parse(badResp);

        bool rpcOk = pingDoc.RootElement.GetProperty("ok").GetBoolean() &&
                     pingDoc.RootElement.GetProperty("sandbox_mode").GetBoolean() &&
                     pingDoc.RootElement.GetProperty("mono_ns").GetInt64() > 0 &&
                     snapDoc.RootElement.GetProperty("snapshot").GetProperty("hud_mode").GetString() == "ListeningOrb" &&
                     muteDoc.RootElement.GetProperty("voice_muted").GetBoolean() &&
                     playDoc.RootElement.GetProperty("ok").GetBoolean() &&
                     !badDoc.RootElement.GetProperty("ok").GetBoolean() &&
                     badDoc.RootElement.GetProperty("error").GetString() == "unknown_cmd";

        // Verify TelemetryLogger emits monotonic mono_ns on every JSONL line!
        string tempTelDir = Path.Combine(Path.GetTempPath(), $"skydive-tel-mono-{Guid.NewGuid():N}");
        bool monoNsOk = false;
        try
        {
            using (var logger = new TelemetryLogger(tempTelDir, saveFrames: false))
            {
                logger.RecordEvent("qa.test_event", 1, new Dictionary<string, object?> { ["k"] = "v" });
                string[] lines = File.ReadAllLines(logger.EventsFilePath);
                if (lines.Length == 1)
                {
                    using var evDoc = JsonDocument.Parse(lines[0]);
                    monoNsOk = evDoc.RootElement.TryGetProperty("mono_ns", out var monoProp) &&
                               monoProp.GetInt64() > 0 &&
                               evDoc.RootElement.GetProperty("event").GetString() == "qa.test_event";
                }
            }
        }
        finally
        {
            try { if (Directory.Exists(tempTelDir)) Directory.Delete(tempTelDir, recursive: true); } catch { }
        }

        check(rpcOk && monoNsOk,
            "v1.19 PR69: QARpcDispatcher enforces whitelisted RPC contract and TelemetryLogger emits mono_ns on every JSONL event");
    }

    private static byte[] BuildSyntheticPcm16Wav(int sampleRate, int channels, int durationMs)
    {
        int totalFrames = sampleRate * durationMs / 1000;
        int dataBytes = totalFrames * channels * 2;
        byte[] wav = new byte[44 + dataBytes];
        "RIFF"u8.CopyTo(wav.AsSpan(0, 4));
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(4, 4), 36 + dataBytes);
        "WAVE"u8.CopyTo(wav.AsSpan(8, 4));
        "fmt "u8.CopyTo(wav.AsSpan(12, 4));
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(16, 4), 16);
        BinaryPrimitives.WriteUInt16LittleEndian(wav.AsSpan(20, 2), 1); // PCM
        BinaryPrimitives.WriteUInt16LittleEndian(wav.AsSpan(22, 2), (ushort)channels);
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(24, 4), sampleRate);
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(28, 4), sampleRate * channels * 2);
        BinaryPrimitives.WriteUInt16LittleEndian(wav.AsSpan(32, 2), (ushort)(channels * 2));
        BinaryPrimitives.WriteUInt16LittleEndian(wav.AsSpan(34, 2), 16);
        "data"u8.CopyTo(wav.AsSpan(36, 4));
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(40, 4), dataBytes);
        for (int i = 0; i < totalFrames; i++)
        {
            short s = (short)(Math.Sin(2.0 * Math.PI * 440.0 * i / sampleRate) * 8000.0);
            for (int c = 0; c < channels; c++)
                BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(44 + (i * channels + c) * 2, 2), s);
        }
        return wav;
    }

    private sealed class FakeRpcHost : IQARpcHostActions
    {
        private bool _muted;
        public bool SandboxMode => true;
        public string? TelemetryEventsPath => @"C:\Temp\events.jsonl";
        public string? IsolatedVfsDirectory => @"C:\Temp\vfs";
        public Task StartVoiceAsync(CancellationToken ct) => Task.CompletedTask;
        public Task StopVoiceAsync(CancellationToken ct) => Task.CompletedTask;
        public Task<bool> ToggleMuteAsync(CancellationToken ct) { _muted = !_muted; return Task.FromResult(_muted); }
        public Task InterruptAsync(CancellationToken ct) => Task.CompletedTask;
        public Task StopAllAsync(CancellationToken ct) => Task.CompletedTask;
        public Task ResetSessionAsync(CancellationToken ct) => Task.CompletedTask;
        public Task<QAUISnapshot> CaptureUISnapshotAsync(CancellationToken ct) =>
            Task.FromResult(new QAUISnapshot("ListeningOrb", true, _muted, "Listening", true, "Listening", true, false, false, "", false, "", false, "", true, QAAudioFixtureSource.MonotonicNowNs()));
        public Task<QAPlaybackOutcome> PlayWavAsync(string wavPath, string playbackId, CancellationToken ct) =>
            Task.FromResult(new QAPlaybackOutcome(playbackId, true, false, 2, 2, 0, 0, 80, 80, 100, 180));
        public bool CancelPlayback(string playbackId) => true;
    }
}
