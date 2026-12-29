using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading.Channels;
using Skydive.Core;

namespace Skydive.Core.Tests;

public static class FullDuplexVoiceTests
{
    internal const string SessionUpdatedJson = """
        {"type":"session.updated","session":{"type":"transcription","audio":{"input":{"format":{"type":"audio/pcm","rate":24000},"transcription":{"model":"azure-streaming-asr"},"turn_detection":null}}}}
        """;

    public static async Task RunAsync(Action<bool, string> check)
    {
        RunPcmResamplerTests(check);
        RunAcousticTurnDetectorTests(check);
        await RunPersistentVoiceClientTestsAsync(check);
        await RunWakeBufferChecksAsync(check);
        await RunInterruptedHybridCaptureChecksAsync(check);
        foreach (string scenario in new[] { "normal", "consecutive cuts", "pending onset", "pre-roll" })
            await RunQueuedHandshakeLossCheckAsync(check, scenario);
    }

    private static void RunPcmResamplerTests(Action<bool, string> check)
    {
        // 1. 48kHz stereo IEEE 32-bit float -> 24kHz mono PCM16 (40ms = 1,920 bytes)
        byte[] stereo48kFloat = MakeMultiChannelFloat(
            sampleRate: 48_000,
            frames: 1_920,
            channels: 2,
            activeChannels: [0, 1],
            frequencyHz: 300,
            amplitude: 0.4f);
        PcmResampleResult r1 = PcmResampler.ConvertTo24kMonoPcm16(stereo48kFloat, 48_000, 2, 32, isIeeeFloat: true);
        double rms1 = ComputePcm16Rms(r1.Pcm16);
        check(r1.Pcm16.Length == 1_920 && r1.HasInputEnergy && r1.HasOutputEnergy && !r1.SilentDownmixAnomaly && rms1 > 6_000,
            "PcmResampler: 48kHz stereo IEEE float downmixes & resamples to exact 40ms 24kHz mono PCM16");

        // 2. 44.1kHz mono 16-bit PCM -> 24kHz mono PCM16 (100ms = 4,410 frames -> 2,400 frames = 4,800 bytes)
        byte[] mono44kPcm16 = MakePcm16Tone(sampleRate: 44_100, frames: 4_410, frequencyHz: 350, amplitude: 12_000);
        PcmResampleResult r2 = PcmResampler.ConvertTo24kMonoPcm16(mono44kPcm16, 44_100, 1, 16, isIeeeFloat: false);
        double rms2 = ComputePcm16Rms(r2.Pcm16);
        check(r2.Pcm16.Length == 4_800 && r2.HasInputEnergy && r2.HasOutputEnergy && rms2 > 6_000,
            "PcmResampler: 44.1kHz 16-bit PCM linearly resamples to 24kHz mono PCM16");

        // 3. 16kHz mono 16-bit PCM -> 24kHz mono PCM16 upsampling (20ms = 320 frames -> 480 frames = 960 bytes)
        byte[] mono16kPcm16 = MakePcm16Tone(sampleRate: 16_000, frames: 320, frequencyHz: 300, amplitude: 10_000);
        PcmResampleResult r3 = PcmResampler.ConvertTo24kMonoPcm16(mono16kPcm16, 16_000, 1, 16, isIeeeFloat: false);
        check(r3.Pcm16.Length == 960 && r3.HasInputEnergy && r3.HasOutputEnergy && ComputePcm16Rms(r3.Pcm16) > 5_000,
            "PcmResampler: 16kHz 16-bit PCM upsamples cleanly to 24kHz mono PCM16");

        // 4. 24kHz mono 16-bit PCM passthrough preserves samples accurately
        byte[] mono24kPcm16 = MakePcm16Tone(sampleRate: 24_000, frames: 480, frequencyHz: 400, amplitude: 8_000);
        PcmResampleResult r4 = PcmResampler.ConvertTo24kMonoPcm16(mono24kPcm16, 24_000, 1, 16, isIeeeFloat: false);
        bool passthroughClose = r4.Pcm16.Length == mono24kPcm16.Length;
        for (int i = 0; passthroughClose && i < mono24kPcm16.Length; i += 2)
        {
            int diff = Math.Abs(
                BinaryPrimitives.ReadInt16LittleEndian(mono24kPcm16.AsSpan(i, 2)) -
                BinaryPrimitives.ReadInt16LittleEndian(r4.Pcm16.AsSpan(i, 2)));
            if (diff > 2) passthroughClose = false;
        }
        check(passthroughClose && r4.HasInputEnergy && r4.HasOutputEnergy,
            "PcmResampler: 24kHz mono PCM16 passthrough preserves exact frame size and waveform");

        // 5. 9-channel microphone array where ONLY channel 6 has speech (80efdc9 regression!)
        byte[] array9Ch = MakeMultiChannelFloat(
            sampleRate: 48_000,
            frames: 1_920,
            channels: 9,
            activeChannels: [6],
            frequencyHz: 320,
            amplitude: 0.35f,
            backgroundNoiseOnInactive: 0.0004f);
        PcmResampleResult r5 = PcmResampler.ConvertTo24kMonoPcm16(array9Ch, 48_000, 9, 32, isIeeeFloat: true);
        double rms5 = ComputePcm16Rms(r5.Pcm16);
        check(r5.Pcm16.Length == 1_920 && r5.HasInputEnergy && r5.HasOutputEnergy && !r5.SilentDownmixAnomaly && rms5 > 7_000,
            "PcmResampler: 9-channel array with speech ONLY on channel 6 preserves full speech energy (80efdc9)");

        // 6. 4-channel (only ch 2) and 8-channel (only ch 3) arrays never silently drop speech
        byte[] array4Ch = MakeMultiChannelFloat(48_000, 1_920, 4, [2], 300, 0.3f);
        byte[] array8Ch = MakeMultiChannelFloat(48_000, 1_920, 8, [3], 300, 0.3f);
        PcmResampleResult r6a = PcmResampler.ConvertTo24kMonoPcm16(array4Ch, 48_000, 4, 32, isIeeeFloat: true);
        PcmResampleResult r6b = PcmResampler.ConvertTo24kMonoPcm16(array8Ch, 48_000, 8, 32, isIeeeFloat: true);
        check(r6a.HasOutputEnergy && ComputePcm16Rms(r6a.Pcm16) > 5_000 &&
              r6b.HasOutputEnergy && ComputePcm16Rms(r6b.Pcm16) > 5_000,
            "PcmResampler: 4ch (ch2 only) and 8ch (ch3 only) arrays preserve non-zero speech output");

        // 7. 24-bit signed PCM stereo @ 48kHz -> 24kHz mono PCM16
        byte[] pcm24Stereo = MakeStereoPcm24(sampleRate: 48_000, frames: 1_920, frequencyHz: 300, amplitude: 0.4);
        PcmResampleResult r7 = PcmResampler.ConvertTo24kMonoPcm16(pcm24Stereo, 48_000, 2, 24, isIeeeFloat: false);
        check(r7.Pcm16.Length == 1_920 && r7.HasInputEnergy && r7.HasOutputEnergy && ComputePcm16Rms(r7.Pcm16) > 6_000,
            "PcmResampler: 24-bit signed stereo PCM @ 48kHz converts to 24kHz mono PCM16");

        // 8. 32-bit signed integer PCM mono @ 48kHz -> 24kHz mono PCM16
        byte[] pcm32Mono = MakeMonoPcm32(sampleRate: 48_000, frames: 1_920, frequencyHz: 300, amplitude: 0.4);
        PcmResampleResult r8 = PcmResampler.ConvertTo24kMonoPcm16(pcm32Mono, 48_000, 1, 32, isIeeeFloat: false);
        check(r8.Pcm16.Length == 1_920 && r8.HasInputEnergy && r8.HasOutputEnergy && ComputePcm16Rms(r8.Pcm16) > 6_000,
            "PcmResampler: 32-bit signed integer PCM @ 48kHz converts to 24kHz mono PCM16");

        // 9. Anti-clipping clamp and NaN/Infinity sanitization on overdriven float input
        var hotFloat = new byte[4 * 4];
        BinaryPrimitives.WriteSingleLittleEndian(hotFloat.AsSpan(0, 4), 3.5f);
        BinaryPrimitives.WriteSingleLittleEndian(hotFloat.AsSpan(4, 4), -4.0f);
        BinaryPrimitives.WriteSingleLittleEndian(hotFloat.AsSpan(8, 4), float.NaN);
        BinaryPrimitives.WriteSingleLittleEndian(hotFloat.AsSpan(12, 4), float.PositiveInfinity);
        PcmResampleResult r9 = PcmResampler.ConvertTo24kMonoPcm16(hotFloat, 24_000, 1, 32, isIeeeFloat: true);
        short s0 = BinaryPrimitives.ReadInt16LittleEndian(r9.Pcm16.AsSpan(0, 2));
        short s1 = BinaryPrimitives.ReadInt16LittleEndian(r9.Pcm16.AsSpan(2, 2));
        short s2 = BinaryPrimitives.ReadInt16LittleEndian(r9.Pcm16.AsSpan(4, 2));
        short s3 = BinaryPrimitives.ReadInt16LittleEndian(r9.Pcm16.AsSpan(6, 2));
        check(s0 == short.MaxValue && s1 <= -32_767 && s2 == 0 && s3 == 0,
            "PcmResampler: anti-clipping clamp prevents wraparound and sanitizes NaN/Infinity");

        // 10. Out-of-phase inverted stereo cancellation recovery (ch0 = +s, ch1 = -s)
        var invertedStereo = new byte[1_920 * 2 * 4];
        for (int i = 0; i < 1_920; i++)
        {
            float v = (float)(0.4 * Math.Sin(2.0 * Math.PI * 300.0 * i / 48_000.0));
            BinaryPrimitives.WriteSingleLittleEndian(invertedStereo.AsSpan(i * 8, 4), v);
            BinaryPrimitives.WriteSingleLittleEndian(invertedStereo.AsSpan(i * 8 + 4, 4), -v);
        }
        PcmResampleResult r10 = PcmResampler.ConvertTo24kMonoPcm16(invertedStereo, 48_000, 2, 32, isIeeeFloat: true);
        check(r10.HasInputEnergy && r10.HasOutputEnergy && !r10.SilentDownmixAnomaly && ComputePcm16Rms(r10.Pcm16) > 6_000,
            "PcmResampler: inverted-polarity stereo falls back to loudest channel without silent cancellation");

        // 11. Pure silence tracking & ComputeRmsAndPeak accuracy
        var silent48k = new byte[1_920 * 2 * 4];
        PcmResampleResult r11 = PcmResampler.ConvertTo24kMonoPcm16(silent48k, 48_000, 2, 32, isIeeeFloat: true);
        (double silRms, double silPeak) = PcmResampler.ComputeRmsAndPeak(r11.Pcm16);
        (double toneRms, double tonePeak) = PcmResampler.ComputeRmsAndPeak(Make20msSpeechFrame(amplitude: 16_384));
        check(!r11.HasInputEnergy && !r11.HasOutputEnergy && !r11.SilentDownmixAnomaly &&
              silRms == 0 && silPeak == 0 && toneRms > 0.3 && tonePeak > 0.45,
            "PcmResampler: pure silence reports no energy and ComputeRmsAndPeak tracks normalized levels");

        // 11b. Quiet -78 dBFS multi-channel room/ADC noise must NEVER trigger SilentDownmixAnomaly
        var quietNoise4ch = new byte[1_920 * 4 * 4];
        for (int i = 0; i < 1_920; i++)
        {
            float tiny = (i % 2 == 0 ? 1f : -1f) * 0.00012f;
            BinaryPrimitives.WriteSingleLittleEndian(quietNoise4ch.AsSpan(i * 16 + 0, 4), tiny);
            BinaryPrimitives.WriteSingleLittleEndian(quietNoise4ch.AsSpan(i * 16 + 4, 4), -tiny);
        }
        PcmResampleResult r11b = PcmResampler.ConvertTo24kMonoPcm16(quietNoise4ch, 48_000, 4, 32, isIeeeFloat: true);
        check(!r11b.SilentDownmixAnomaly,
            "PcmResampler: quiet -78 dBFS room noise on multi-channel mic array never triggers false SilentDownmixAnomaly");
    }

    private static void RunAcousticTurnDetectorTests(Action<bool, string> check)
    {
        byte[] silence20ms = new byte[PersistentVoiceClient.FrameBytes20ms];
        byte[] speech20ms = Make20msSpeechFrame(amplitude: 4_000, frequencyHz: 300);

        // 12. Pure silence stays Silence
        var det1 = new AcousticTurnDetector();
        bool allSilent = true;
        for (int i = 0; i < 100; i++)
        {
            var d = det1.ProcessFrame(silence20ms);
            if (d.State != AcousticState.Silence || d.IsVoiced || d.Rms != 0) allSilent = false;
        }
        check(allSilent, "AcousticTurnDetector: pure silence stays Silence with Rms=0");

        // 13. DC offset and ultra-low DC hum (< 2 crossings per 20ms) rejected
        var det2 = new AcousticTurnDetector();
        byte[] dcFrame = MakeConstantFrame(8_000);
        byte[] dcHumFrame = Make20msSpeechFrame(amplitude: 5_000, frequencyHz: 15); // 0.3 cycles -> <= 1 crossing
        bool dcRejected = true;
        for (int i = 0; i < 20; i++)
        {
            var d1 = det2.ProcessFrame(dcFrame);
            var d2 = det2.ProcessFrame(dcHumFrame);
            if (d1.State != AcousticState.Silence || d1.IsVoiced ||
                d2.State != AcousticState.Silence || d2.IsVoiced)
                dcRejected = false;
        }
        check(dcRejected, "AcousticTurnDetector: DC offset and DC hum (< 2 crossings) are rejected");

        // 14. Broadband hiss (> 145 crossings per 20ms) rejected
        var det3 = new AcousticTurnDetector();
        var rng = new Random(12345);
        bool hissRejected = true;
        for (int f = 0; f < 40; f++)
        {
            var hiss = new byte[PersistentVoiceClient.FrameBytes20ms];
            for (int i = 0; i < hiss.Length / 2; i++)
                BinaryPrimitives.WriteInt16LittleEndian(hiss.AsSpan(i * 2, 2), (short)rng.Next(-6_000, 6_001));
            var d = det3.ProcessFrame(hiss);
            if (d.State != AcousticState.Silence) hissRejected = false;
        }
        check(hissRejected, "AcousticTurnDetector: broadband white-noise hiss (> 145 crossings) stays Silence");

        // 15. Single 20ms key-click transient and rapid typing clicks rejected
        var det4 = new AcousticTurnDetector();
        byte[] keyClick = MakeKeyClickTransientFrame();
        var clickDecision = det4.ProcessFrame(keyClick);
        bool clicksRejected = !clickDecision.IsVoiced && clickDecision.State == AcousticState.Silence;
        // Rapid periodic key clicks (1 impulse every 3 silent frames) never trigger speech
        for (int i = 0; i < 60; i++)
        {
            var d = det4.ProcessFrame(i % 4 == 0 ? keyClick : silence20ms);
            if (d.State != AcousticState.Silence) clicksRejected = false;
        }
        // Single 20ms tone burst surrounded by silence also never triggers onset
        for (int i = 0; i < 10; i++) det4.ProcessFrame(silence20ms);
        if (det4.ProcessFrame(speech20ms).State != AcousticState.Silence) clicksRejected = false;
        for (int i = 0; i < 10; i++)
            if (det4.ProcessFrame(silence20ms).State != AcousticState.Silence) clicksRejected = false;
        check(clicksRejected, "AcousticTurnDetector: single 20ms key-click and periodic typing transients rejected");

        // 16. Sustained speech triggers SpeechStarted exactly once on 8th voiced frame (160ms), then Speaking
        var det5 = new AcousticTurnDetector();
        var states5 = new List<AcousticState>();
        for (int i = 0; i < 20; i++)
            states5.Add(det5.ProcessFrame(speech20ms).State);
        check(states5.Count(s => s == AcousticState.SpeechStarted) == 1 &&
              states5[7] == AcousticState.SpeechStarted &&
              states5.Take(7).All(s => s == AcousticState.Silence) &&
              states5.Skip(8).All(s => s == AcousticState.Speaking),
            "AcousticTurnDetector: sustained speech emits SpeechStarted once at 160ms then Speaking");

        // 17. Brief 300ms mid-sentence pause does NOT end turn
        var det6 = new AcousticTurnDetector();
        int turnEndsDuringPause = 0;
        for (int i = 0; i < 15; i++) det6.ProcessFrame(speech20ms);
        for (int i = 0; i < 15; i++) // 300ms silence (< 450ms ShortPauseGraceMs & < 700ms EndSilenceMs)
        {
            if (det6.ProcessFrame(silence20ms).State == AcousticState.TurnEnded)
                turnEndsDuringPause++;
        }
        var resumed = det6.ProcessFrame(speech20ms);
        check(turnEndsDuringPause == 0 && resumed.State == AcousticState.Speaking,
            "AcousticTurnDetector: brief 300ms mid-sentence pause stays in Speaking without committing");

        // 18. 750ms trailing silence triggers TurnEnded once at 700ms (35th frame) then resets cleanly to Silence
        var det7 = new AcousticTurnDetector();
        for (int i = 0; i < 15; i++) det7.ProcessFrame(speech20ms);
        var silenceStates = new List<AcousticState>();
        for (int i = 0; i < 38; i++) // 760ms
            silenceStates.Add(det7.ProcessFrame(silence20ms).State);
        check(silenceStates.Count(s => s == AcousticState.TurnEnded) == 1 &&
              silenceStates[34] == AcousticState.TurnEnded &&
              silenceStates.Take(34).All(s => s == AcousticState.Speaking) &&
              silenceStates.Skip(35).All(s => s == AcousticState.Silence),
            "AcousticTurnDetector: 750ms silence emits TurnEnded once at 700ms then resets to Silence");

        // 19. Second utterance immediately after TurnEnded emits second SpeechStarted and second TurnEnded
        int secondStarts = 0, secondEnds = 0;
        for (int i = 0; i < 15; i++)
            if (det7.ProcessFrame(speech20ms).State == AcousticState.SpeechStarted) secondStarts++;
        for (int i = 0; i < 38; i++)
            if (det7.ProcessFrame(silence20ms).State == AcousticState.TurnEnded) secondEnds++;
        check(secondStarts == 1 && secondEnds == 1,
            "AcousticTurnDetector: clean reset enables consecutive second utterance");

        // 20. 60-second MaxUtteranceMs cap triggers TurnEnded even with continuous speech
        var det8 = new AcousticTurnDetector();
        int capStarts = 0, capEnds = 0;
        for (int i = 0; i < 3_000; i++) // 60,000 ms @ 20ms
        {
            var d = det8.ProcessFrame(speech20ms);
            if (d.State == AcousticState.SpeechStarted) capStarts++;
            else if (d.State == AcousticState.TurnEnded) capEnds++;
        }
        check(capStarts == 1 && capEnds == 1,
            "AcousticTurnDetector: 60s continuous speech hits MaxUtteranceMs cap and triggers TurnEnded");

        // 21. Adaptive ambient noise floor adjusts to background hum
        var det9 = new AcousticTurnDetector();
        byte[] ambientHum = Make20msSpeechFrame(amplitude: 340, frequencyHz: 200); // RMS ~240 (< MinSpeechRms 320)
        byte[] moderateBump = Make20msSpeechFrame(amplitude: 560, frequencyHz: 200); // RMS ~396 (> static 320, < adapted ~620)
        for (int i = 0; i < 60; i++)
            det9.ProcessFrame(ambientHum);
        double adaptedFloor = det9.NoiseFloorRms;
        double adaptedThreshold = det9.CurrentThresholdRms;

        bool bumpIgnored = true;
        for (int i = 0; i < 20; i++)
            if (det9.ProcessFrame(moderateBump).State != AcousticState.Silence) bumpIgnored = false;

        bool loudSpeechTriggered = false;
        for (int i = 0; i < 15; i++)
            if (det9.ProcessFrame(speech20ms).State == AcousticState.SpeechStarted) loudSpeechTriggered = true;

        check(adaptedFloor > 200 && adaptedThreshold > 520 && bumpIgnored && loudSpeechTriggered,
            "AcousticTurnDetector: adaptive noise floor rises for ambient hum, blocks moderate bump, passes real speech");

        // 22. Reset() clears active speaking state and noise floor
        det9.Reset();
        var afterReset = det9.ProcessFrame(silence20ms);
        check(afterReset.State == AcousticState.Silence && det9.NoiseFloorRms == 0,
            "AcousticTurnDetector: Reset clears active utterance and ambient noise floor");
    }

    private static async Task RunPersistentVoiceClientTestsAsync(Action<bool, string> check)
    {
        // 23. Silence does NOT connect or upload audio frames
        {
            int createdSockets = 0;
            using var client = new PersistentVoiceClient(() =>
            {
                Interlocked.Increment(ref createdSockets);
                return new FakeVoiceSocket();
            });
            var events = new ConcurrentQueue<VoiceTranscriptEvent>();
            int starts = 0;
            client.SpeechStarted += _ => Interlocked.Increment(ref starts);
            client.TranscriptReceived += e => events.Enqueue(e);

            await client.RunAsync(FiniteChunks(Silence40msChunks(40)), CancellationToken.None)
                .WaitAsync(TimeSpan.FromSeconds(5));

            check(createdSockets == 0 && client.ConnectCount == 0 && starts == 0 && events.IsEmpty &&
                  client.ConnectionState == VoiceConnectionState.Disconnected,
                "PersistentVoiceClient: silence never connects WebSocket or uploads audio frames");
        }

        // 24 & 25 & 26. Speech start fires barge-in callback, validates session.update, flushes 500ms pre-roll
        // (preserving quiet first syllable!), streams 40ms chunks, emits streaming delta/intermediate + canonical final
        {
            var sockets = new List<FakeVoiceSocket>();
            using var client = new PersistentVoiceClient(() =>
            {
                int appendCount = 0;
                var socket = new FakeVoiceSocket((s, msg) =>
                {
                    switch (msg.GetProperty("type").GetString())
                    {
                        case "session.update":
                            s.EnqueueServer(SessionUpdatedJson);
                            break;
                        case "input_audio_buffer.append":
                            if (++appendCount == 1)
                            {
                                s.EnqueueServer("""{"type":"conversation.item.input_audio_transcription.delta","item_id":"i1","delta":"打"}""");
                                s.EnqueueServer("""{"type":"conversation.item.input_audio_transcription.intermediate","intermediate":"开"}""");
                                s.EnqueueServer("""{"type":"conversation.item.input_audio_transcription.intermediate","intermediate":"印"}""");
                                s.EnqueueServer("""{"type":"conversation.item.input_audio_transcription.delta","item_id":"i1","delta":"开浏览"}""");
                            }
                            break;
                        case "input_audio_buffer.commit":
                            s.EnqueueServer("""{"type":"input_audio_buffer.committed","item_id":"i1"}""");
                            s.EnqueueServer("""{"type":"conversation.item.input_audio_transcription.completed","item_id":"i1","status":"completed","transcript":"打开浏览器"}""");
                            break;
                    }
                });
                sockets.Add(socket);
                return socket;
            });

            var speechStarts = new ConcurrentQueue<string>();
            var allEvents = new ConcurrentQueue<VoiceTranscriptEvent>();
            string? strictUid = null;
            client.CompletedTranscriptReceived += (item, _, _) =>
                strictUid = client.ResolveUtteranceIdForCompletedItem(item, requireBound: true);
            client.SpeechStarted += id => speechStarts.Enqueue(id);
            client.TranscriptReceived += e => allEvents.Enqueue(e);

            // Build stream: 16 frames silence -> 2 frames recognizable quiet first-syllable marker (below VAD threshold!)
            // -> 16 frames speech (onset fires on frame 8 of speech) -> 40 frames silence (TurnEnded)
            byte[] firstSyllableMarker = MakeQuietMarker40msChunk(seed: 0x31);
            var stream = new List<byte[]>();
            stream.AddRange(Silence40msChunks(8)); // 16 frames = 320ms
            stream.Add(firstSyllableMarker);       // 2 frames = 40ms quiet first syllable inside 500ms pre-roll!
            stream.AddRange(Speech40msChunks(8));  // 16 frames = 320ms speech
            stream.AddRange(Silence40msChunks(20)); // 40 frames = 800ms silence -> TurnEnded

            await client.RunAsync(FiniteChunks(stream), CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));

            var socket = sockets[0];
            var sent = socket.SentSnapshot;
            var sessionUpdate = sent[0];
            var sessionInput = sessionUpdate.GetProperty("session").GetProperty("audio").GetProperty("input");
            bool schemaOk = sessionUpdate.GetProperty("type").GetString() == "session.update" &&
                            sessionUpdate.GetProperty("session").GetProperty("type").GetString() == "transcription" &&
                            sessionInput.GetProperty("transcription").GetProperty("model").GetString() == "azure-streaming-asr" &&
                            sessionInput.GetProperty("format").GetProperty("type").GetString() == "audio/pcm" &&
                            sessionInput.GetProperty("format").GetProperty("rate").GetInt32() == 24_000 &&
                            sessionInput.GetProperty("turn_detection").ValueKind == JsonValueKind.Null;

            byte[] uploadedAudio = socket.GetAllAppendedAudio();
            bool preRollPreserved = ContainsSubsequence(uploadedAudio, firstSyllableMarker);

            var appendLengths = sent
                .Where(m => m.GetProperty("type").GetString() == "input_audio_buffer.append")
                .Select(m => m.GetProperty("audio").GetBytesFromBase64().Length)
                .ToArray();
            bool chunked40ms = appendLengths.Length >= 5 &&
                               appendLengths.Count(len => len == PersistentVoiceClient.ChunkBytes40ms) >= appendLengths.Length - 2 &&
                               appendLengths.All(len => len <= PersistentVoiceClient.ChunkBytes40ms && len > 0);

            var startEvents = allEvents.Where(e => e.IsSpeechStart).ToArray();
            var interimTexts = allEvents.Where(e => !e.IsFinal && !e.IsSpeechStart).Select(e => e.Text).ToArray();
            var finalEvents = allEvents.Where(e => e.IsFinal).ToArray();

            check(schemaOk,
                "PersistentVoiceClient: session.update sends exact MAI streaming 24kHz PCM null-VAD schema");
            check(strictUid is not null && strictUid == speechStarts.Single() &&
                  client.ResolveUtteranceIdForCompletedItem(strictUid, requireBound: true) is null &&
                  client.ResolveUtteranceIdForCompletedItem("i1", requireBound: true) is null,
                "Strict command routing consumes the exact live ASR item mapping once and never falls back to a local-looking ID");
            check(speechStarts.Count == 1 && startEvents.Length == 1 && startEvents[0].Rms > 320 && preRollPreserved,
                "PersistentVoiceClient: SpeechStarted barge-in fires immediately and 500ms pre-roll preserves first syllable");
            check(chunked40ms,
                "PersistentVoiceClient: audio appends stream in 40ms (1,920-byte) chunks");
            check(interimTexts.SequenceEqual(["打", "打开", "打印", "打开浏览"]) &&
                  finalEvents.Length == 1 && finalEvents[0].Text == "打开浏览器" &&
                  finalEvents[0].UtteranceId == startEvents[0].UtteranceId,
                "PersistentVoiceClient: cumulative delta, replacement intermediate, and canonical final match UtteranceId");
        }

        // 27. Two consecutive utterances reuse a SINGLE WebSocket (ConnectCount == 1) with distinct UtteranceIds
        {
            int commitIdx = 0;
            using var client = new PersistentVoiceClient(() => new FakeVoiceSocket((s, msg) =>
            {
                switch (msg.GetProperty("type").GetString())
                {
                    case "session.update":
                        s.EnqueueServer(SessionUpdatedJson);
                        break;
                    case "input_audio_buffer.commit":
                        int n = Interlocked.Increment(ref commitIdx);
                        string itemId = $"item-{n}";
                        string text = n == 1 ? "打开设置" : "向下滚动";
                        s.EnqueueServer($$"""{"type":"input_audio_buffer.committed","item_id":"{{itemId}}"}""");
                        s.EnqueueServer($$"""{"type":"conversation.item.input_audio_transcription.completed","item_id":"{{itemId}}","transcript":"{{text}}"}""");
                        break;
                }
            }));

            var finals = new ConcurrentQueue<VoiceTranscriptEvent>();
            var starts = new ConcurrentQueue<string>();
            client.SpeechStarted += id => starts.Enqueue(id);
            client.TranscriptReceived += e => { if (e.IsFinal) finals.Enqueue(e); };

            var twoTurns = new List<byte[]>();
            twoTurns.AddRange(Speech40msChunks(8));
            twoTurns.AddRange(Silence40msChunks(22)); // Turn 1 ends at 700ms
            twoTurns.AddRange(Speech40msChunks(8));
            twoTurns.AddRange(Silence40msChunks(22)); // Turn 2 ends at 700ms

            await client.RunAsync(FiniteChunks(twoTurns), CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));

            var finalList = finals.ToArray();
            check(client.ConnectCount == 1 && starts.Count == 2 && finalList.Length == 2 &&
                  finalList[0].Text == "打开设置" && finalList[1].Text == "向下滚动" &&
                  finalList[0].UtteranceId != finalList[1].UtteranceId,
                "PersistentVoiceClient: two consecutive turns reuse single WebSocket with distinct UtteranceIds");
        }

        // 28 & 29. Idle server disconnect enters Hibernating (0 reconnects during silence),
        // then reconnects ONCE on next speech and preserves pre-roll!
        {
            var sockets = new List<FakeVoiceSocket>();
            int commitNumber = 0;
            var utt1FinalTcs = new TaskCompletionSource<VoiceTranscriptEvent>(TaskCreationOptions.RunContinuationsAsynchronously);
            var utt2FinalTcs = new TaskCompletionSource<VoiceTranscriptEvent>(TaskCreationOptions.RunContinuationsAsynchronously);
            var hibernatedTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            using var client = new PersistentVoiceClient(() =>
            {
                var socket = new FakeVoiceSocket((s, msg) =>
                {
                    switch (msg.GetProperty("type").GetString())
                    {
                        case "session.update":
                            s.EnqueueServer(SessionUpdatedJson);
                            break;
                        case "input_audio_buffer.commit":
                            int n = Interlocked.Increment(ref commitNumber);
                            string itemId = $"hib-{n}";
                            string text = n == 1 ? "第一轮" : "唤醒成功";
                            s.EnqueueServer($$"""{"type":"input_audio_buffer.committed","item_id":"{{itemId}}"}""");
                            s.EnqueueServer($$"""{"type":"conversation.item.input_audio_transcription.completed","item_id":"{{itemId}}","transcript":"{{text}}"}""");
                            break;
                    }
                });
                lock (sockets) sockets.Add(socket);
                return socket;
            });

            client.ConnectionStateChanged += state =>
            {
                if (state == VoiceConnectionState.Hibernating)
                    hibernatedTcs.TrySetResult();
            };
            client.TranscriptReceived += e =>
            {
                if (!e.IsFinal) return;
                if (!utt1FinalTcs.Task.IsCompleted) utt1FinalTcs.TrySetResult(e);
                else utt2FinalTcs.TrySetResult(e);
            };

            var audioChannel = Channel.CreateUnbounded<byte[]>();
            Task runTask = client.RunAsync(audioChannel.Reader.ReadAllAsync(), CancellationToken.None);

            // Turn 1
            foreach (var c in Speech40msChunks(8)) audioChannel.Writer.TryWrite(c);
            foreach (var c in Silence40msChunks(22)) audioChannel.Writer.TryWrite(c);
            var f1 = await utt1FinalTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
            bool readyAfterTurn1 = client.ConnectCount == 1 && client.ConnectionState == VoiceConnectionState.Ready;

            // Server closes idle WebSocket while user is silent -> must enter Hibernating
            sockets[0].SimulateServerIdleClose();
            await hibernatedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));

            // Feed 60 frames (1.2s) of silence while hibernating -> MUST NOT reconnect!
            foreach (var c in Silence40msChunks(30)) audioChannel.Writer.TryWrite(c);
            await Task.Delay(60);
            bool zeroSpamWhileHibernating = client.ConnectCount == 1 &&
                                            client.ConnectionState == VoiceConnectionState.Hibernating;

            // Speak Turn 2 with recognizable pre-roll marker -> wakes ONCE and preserves pre-roll!
            byte[] wakeMarker = MakeQuietMarker40msChunk(seed: 0x57);
            audioChannel.Writer.TryWrite(wakeMarker);
            foreach (var c in Speech40msChunks(8)) audioChannel.Writer.TryWrite(c);
            foreach (var c in Silence40msChunks(22)) audioChannel.Writer.TryWrite(c);

            var f2 = await utt2FinalTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
            bool wokeOnceWithPreRoll = client.ConnectCount == 2 &&
                                       client.ConnectionState == VoiceConnectionState.Ready &&
                                       ContainsSubsequence(sockets[1].GetAllAppendedAudio(), wakeMarker) &&
                                       f1.Text == "第一轮" && f2.Text == "唤醒成功" &&
                                       f1.UtteranceId != f2.UtteranceId;

            audioChannel.Writer.TryComplete();
            await runTask.WaitAsync(TimeSpan.FromSeconds(5));

            check(readyAfterTurn1 && zeroSpamWhileHibernating,
                "PersistentVoiceClient: idle server disconnect enters Hibernating with 0 reconnect spam during silence");
            check(wokeOnceWithPreRoll,
                "PersistentVoiceClient: waking from Hibernating reconnects ONCE and preserves pre-roll");
        }

        // 30. Duplicate completed events for same item_id produce at most ONE final
        {
            int dupCommit = 0;
            using var client = new PersistentVoiceClient(() => new FakeVoiceSocket((s, msg) =>
            {
                switch (msg.GetProperty("type").GetString())
                {
                    case "session.update":
                        s.EnqueueServer(SessionUpdatedJson);
                        break;
                    case "input_audio_buffer.commit":
                        int n = Interlocked.Increment(ref dupCommit);
                        if (n == 1)
                        {
                            s.EnqueueServer("""{"type":"input_audio_buffer.committed","item_id":"dup-1"}""");
                            s.EnqueueServer("""{"type":"conversation.item.input_audio_transcription.completed","item_id":"dup-1","transcript":"只发一次"}""");
                            s.EnqueueServer("""{"type":"conversation.item.input_audio_transcription.completed","item_id":"dup-1","transcript":"重复终稿"}""");
                        }
                        else
                        {
                            s.EnqueueServer("""{"type":"input_audio_buffer.committed","item_id":"dup-2"}""");
                            s.EnqueueServer("""{"type":"conversation.item.input_audio_transcription.completed","item_id":"dup-2","transcript":"后续正常"}""");
                        }
                        break;
                }
            }));

            var finals = new ConcurrentQueue<VoiceTranscriptEvent>();
            client.TranscriptReceived += e => { if (e.IsFinal) finals.Enqueue(e); };

            var audio = Speech40msChunks(8).Concat(Silence40msChunks(22))
                .Concat(Speech40msChunks(8)).Concat(Silence40msChunks(22));
            await client.RunAsync(FiniteChunks(audio), CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));

            var dupFinals = finals.ToArray();
            check(dupFinals.Length == 2 && dupFinals[0].Text == "只发一次" && dupFinals[1].Text == "后续正常",
                "PersistentVoiceClient: duplicate completed events for same item_id emit at most ONE final");
        }

        // 31. Stale, unknown, missing-id, and non-completed finals are dropped
        {
            using var client = new PersistentVoiceClient(() => new FakeVoiceSocket((s, msg) =>
            {
                switch (msg.GetProperty("type").GetString())
                {
                    case "session.update":
                        s.EnqueueServer(SessionUpdatedJson);
                        break;
                    case "input_audio_buffer.commit":
                        s.EnqueueServer("""{"type":"conversation.item.input_audio_transcription.completed","item_id":"stale-99","transcript":"幽灵文本"}""");
                        s.EnqueueServer("""{"type":"conversation.item.input_audio_transcription.completed","transcript":"无ID文本"}""");
                        s.EnqueueServer("""{"type":"input_audio_buffer.committed","item_id":"valid-1"}""");
                        s.EnqueueServer("""{"type":"conversation.item.input_audio_transcription.completed","item_id":"valid-1","status":"completed","transcript":"合法终稿"}""");
                        break;
                }
            }));

            var finals = new ConcurrentQueue<VoiceTranscriptEvent>();
            client.TranscriptReceived += e => { if (e.IsFinal) finals.Enqueue(e); };

            var audio = Speech40msChunks(8).Concat(Silence40msChunks(22));
            await client.RunAsync(FiniteChunks(audio), CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));

            check(finals.Count == 1 && finals.TryPeek(out var valid) && valid.Text == "合法终稿",
                "PersistentVoiceClient: stale, unknown, and missing-item_id finals are ignored");
        }

        // 32. Empty / whitespace-only final transcript is rejected (does not promote provisional delta)
        {
            using var client = new PersistentVoiceClient(() => new FakeVoiceSocket((s, msg) =>
            {
                switch (msg.GetProperty("type").GetString())
                {
                    case "session.update":
                        s.EnqueueServer(SessionUpdatedJson);
                        break;
                    case "input_audio_buffer.commit":
                        s.EnqueueServer("""{"type":"conversation.item.input_audio_transcription.delta","item_id":"emp-1","delta":"临时词"}""");
                        s.EnqueueServer("""{"type":"input_audio_buffer.committed","item_id":"emp-1"}""");
                        s.EnqueueServer("""{"type":"conversation.item.input_audio_transcription.completed","item_id":"emp-1","transcript":"   \t\r\n  "}""");
                        break;
                }
            }));

            var finals = new ConcurrentQueue<VoiceTranscriptEvent>();
            var interims = new ConcurrentQueue<VoiceTranscriptEvent>();
            client.TranscriptReceived += e =>
            {
                if (e.IsFinal) finals.Enqueue(e);
                else if (!e.IsSpeechStart) interims.Enqueue(e);
            };

            var audio = Speech40msChunks(8).Concat(Silence40msChunks(22));
            await client.RunAsync(FiniteChunks(audio), CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));

            check(finals.IsEmpty && interims.Count == 1,
                "PersistentVoiceClient: whitespace-only final is dropped without promoting provisional text");
        }

        // 33. Mute suppresses speech detection, clears pre-roll, and drains audio without uploading
        {
            using var client = new PersistentVoiceClient(() => new FakeVoiceSocket((s, msg) =>
            {
                if (msg.GetProperty("type").GetString() == "session.update")
                    s.EnqueueServer(SessionUpdatedJson);
                else if (msg.GetProperty("type").GetString() == "input_audio_buffer.commit")
                {
                    s.EnqueueServer("""{"type":"input_audio_buffer.committed","item_id":"m-1"}""");
                    s.EnqueueServer("""{"type":"conversation.item.input_audio_transcription.completed","item_id":"m-1","transcript":"解除静音后"}""");
                }
            }));

            var finals = new ConcurrentQueue<VoiceTranscriptEvent>();
            int speechStarts = 0;
            client.SpeechStarted += _ => Interlocked.Increment(ref speechStarts);
            client.TranscriptReceived += e => { if (e.IsFinal) finals.Enqueue(e); };

            var audioChannel = Channel.CreateUnbounded<byte[]>();
            client.Muted = true;
            Task runTask = client.RunAsync(audioChannel.Reader.ReadAllAsync(), CancellationToken.None);

            // Feed loud speech while muted
            foreach (var c in Speech40msChunks(15)) audioChannel.Writer.TryWrite(c);
            foreach (var c in Silence40msChunks(10)) audioChannel.Writer.TryWrite(c);
            await Task.Delay(50);

            bool suppressedWhileMuted = client.ConnectCount == 0 && speechStarts == 0 && finals.IsEmpty;

            // Unmute during silence: muted audio must NOT have remained in pre-roll or onset window
            client.Muted = false;
            foreach (var c in Silence40msChunks(10)) audioChannel.Writer.TryWrite(c);
            await Task.Delay(30);
            bool cleanAfterUnmuteSilence = client.ConnectCount == 0 && speechStarts == 0;

            // Speak normally after unmute
            foreach (var c in Speech40msChunks(8)) audioChannel.Writer.TryWrite(c);
            foreach (var c in Silence40msChunks(22)) audioChannel.Writer.TryWrite(c);
            audioChannel.Writer.TryComplete();
            await runTask.WaitAsync(TimeSpan.FromSeconds(5));

            check(suppressedWhileMuted && cleanAfterUnmuteSilence &&
                  client.ConnectCount == 1 && speechStarts == 1 &&
                  finals.Count == 1 && finals.TryPeek(out var f) && f.Text == "解除静音后",
                "PersistentVoiceClient: Muted drains audio without uploading, clears pre-roll, and resumes cleanly");
        }

        // 34. Mute mid-utterance cancels active utterance, sends input_audio_buffer.clear, and drops late final
        {
            var firstAppendTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var clearSentTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            FakeVoiceSocket? activeSocket = null;

            using var client = new PersistentVoiceClient(() =>
            {
                activeSocket = new FakeVoiceSocket((s, msg) =>
                {
                    switch (msg.GetProperty("type").GetString())
                    {
                        case "session.update":
                            s.EnqueueServer(SessionUpdatedJson);
                            break;
                        case "input_audio_buffer.append":
                            firstAppendTcs.TrySetResult();
                            break;
                        case "input_audio_buffer.clear":
                            clearSentTcs.TrySetResult();
                            break;
                    }
                });
                return activeSocket;
            });

            var finals = new ConcurrentQueue<VoiceTranscriptEvent>();
            client.TranscriptReceived += e => { if (e.IsFinal) finals.Enqueue(e); };

            var audioChannel = Channel.CreateUnbounded<byte[]>();
            Task runTask = client.RunAsync(audioChannel.Reader.ReadAllAsync(), CancellationToken.None);

            foreach (var c in Speech40msChunks(8)) audioChannel.Writer.TryWrite(c);
            await firstAppendTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));

            client.Muted = true;
            await clearSentTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));

            // Inject late server committed + completed for the muted utterance
            activeSocket!.EnqueueServer("""{"type":"input_audio_buffer.committed","item_id":"late-mute"}""");
            activeSocket.EnqueueServer("""{"type":"conversation.item.input_audio_transcription.completed","item_id":"late-mute","transcript":"不该出现"}""");

            foreach (var c in Silence40msChunks(10)) audioChannel.Writer.TryWrite(c);
            audioChannel.Writer.TryComplete();
            await runTask.WaitAsync(TimeSpan.FromSeconds(5));

            check(activeSocket.CommitCount == 0 && finals.IsEmpty,
                "PersistentVoiceClient: muting mid-utterance clears server buffer, skips commit, and drops late final");
        }

        // 35. Manual StopAsync immediately closes socket, drops late server events, and NEVER auto-restarts
        {
            var firstAppendTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            FakeVoiceSocket? socket = null;

            using var client = new PersistentVoiceClient(() =>
            {
                socket = new FakeVoiceSocket((s, msg) =>
                {
                    if (msg.GetProperty("type").GetString() == "session.update")
                        s.EnqueueServer(SessionUpdatedJson);
                    else if (msg.GetProperty("type").GetString() == "input_audio_buffer.append")
                        firstAppendTcs.TrySetResult();
                });
                return socket;
            });

            var finals = new ConcurrentQueue<VoiceTranscriptEvent>();
            client.TranscriptReceived += e => { if (e.IsFinal) finals.Enqueue(e); };

            var audioChannel = Channel.CreateUnbounded<byte[]>();
            client.Start(audioChannel.Reader.ReadAllAsync());

            foreach (var c in Speech40msChunks(8)) audioChannel.Writer.TryWrite(c);
            await firstAppendTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));

            await client.StopAsync().WaitAsync(TimeSpan.FromSeconds(5));

            // Inject late server final and more audio after StopAsync
            socket!.EnqueueServer("""{"type":"input_audio_buffer.committed","item_id":"late-stop"}""");
            socket.EnqueueServer("""{"type":"conversation.item.input_audio_transcription.completed","item_id":"late-stop","transcript":"停止后迟到"}""");
            foreach (var c in Speech40msChunks(10)) audioChannel.Writer.TryWrite(c);
            await Task.Delay(50);

            check(socket.CloseCalled && !client.IsRunning &&
                  client.ConnectionState == VoiceConnectionState.Disconnected &&
                  client.ConnectCount == 1 && finals.IsEmpty,
                "PersistentVoiceClient: StopAsync closes socket immediately, drops late transcripts, and never auto-restarts");
        }

        // 36. Full-duplex barge-in: Utterance 2 SpeechStarted fires immediately while Utterance 1 awaits completion
        {
            var commit1Tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var commit2Tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var start2Tcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            var secondAppend = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var latePartial = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var livePartial = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
            FakeVoiceSocket? socket = null;
            int commits = 0;

            using var client = new PersistentVoiceClient(() =>
            {
                socket = new FakeVoiceSocket((s, msg) =>
                {
                    switch (msg.GetProperty("type").GetString())
                    {
                        case "session.update":
                            s.EnqueueServer(SessionUpdatedJson);
                            break;
                        case "input_audio_buffer.append" when commits == 1:
                            secondAppend.TrySetResult();
                            break;
                        case "input_audio_buffer.commit":
                            int c = Interlocked.Increment(ref commits);
                            if (c == 1)
                            {
                                // Hold back both the ACK and Final until B is actually streaming.
                                commit1Tcs.TrySetResult();
                            }
                            else if (c == 2)
                            {
                                s.EnqueueServer("""{"type":"input_audio_buffer.committed","item_id":"fd-2"}""");
                                commit2Tcs.TrySetResult();
                            }
                            break;
                    }
                });
                return socket;
            });

            var starts = new ConcurrentQueue<string>();
            var finals = new ConcurrentQueue<VoiceTranscriptEvent>();
            client.SpeechStarted += id =>
            {
                starts.Enqueue(id);
                if (starts.Count == 2) start2Tcs.TrySetResult(id);
            };
            client.TranscriptReceived += e => { if (e.IsFinal) finals.Enqueue(e); };
            client.DeltaReceived += (text, item) => latePartial.TrySetResult(client.TryResolveBoundUtteranceId(item, out _));
            client.IntermediateHypothesisWithMetricsReceived += (_, item, _) =>
            {
                client.TryResolveBoundUtteranceId(item, out var uid);
                livePartial.TrySetResult(uid);
            };

            var audioChannel = Channel.CreateUnbounded<byte[]>();
            Task runTask = client.RunAsync(audioChannel.Reader.ReadAllAsync(), CancellationToken.None);

            // Speak Utterance 1 and let it commit (server hasn't sent completed yet)
            foreach (var c in Speech40msChunks(8)) audioChannel.Writer.TryWrite(c);
            foreach (var c in Silence40msChunks(22)) audioChannel.Writer.TryWrite(c);
            await commit1Tcs.Task.WaitAsync(TimeSpan.FromSeconds(5));

            // Immediately barge in with Utterance 2 BEFORE Utterance 1 completes!
            foreach (var c in Speech40msChunks(8)) audioChannel.Writer.TryWrite(c);
            string utt2Id = await start2Tcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
            bool bargeInImmediate = finals.IsEmpty && !string.IsNullOrEmpty(utt2Id);

            await secondAppend.Task.WaitAsync(TimeSpan.FromSeconds(3));
            socket!.EnqueueServer("""{"type":"conversation.item.input_audio_transcription.delta","item_id":"fd-1","delta":"late A"}""");
            bool stoleIdentity = await latePartial.Task.WaitAsync(TimeSpan.FromSeconds(3));
            socket.EnqueueServer("""{"type":"input_audio_buffer.committed","item_id":"fd-1"}""");
            socket.EnqueueServer("""{"type":"conversation.item.input_audio_transcription.intermediate","item_id":"fd-2","intermediate":"live B"}""");
            string? confirmedUid = await livePartial.Task.WaitAsync(TimeSpan.FromSeconds(3));
            check(!stoleIdentity && confirmedUid == utt2Id,
                "Live ASR: a delayed pre-ACK partial cannot borrow B; after the ACK a distinct live item can bind to B");

            foreach (var c in Silence40msChunks(22)) audioChannel.Writer.TryWrite(c);
            await commit2Tcs.Task.WaitAsync(TimeSpan.FromSeconds(5));

            // Release both completions now
            socket!.EnqueueServer("""{"type":"conversation.item.input_audio_transcription.completed","item_id":"fd-1","transcript":"先说一句"}""");
            socket.EnqueueServer("""{"type":"conversation.item.input_audio_transcription.completed","item_id":"fd-2","transcript":"插话打断"}""");

            audioChannel.Writer.TryComplete();
            await runTask.WaitAsync(TimeSpan.FromSeconds(5));

            var finalList = finals.ToArray();
            check(bargeInImmediate && client.ConnectCount == 1 && finalList.Length == 2 &&
                  finalList[0].Text == "先说一句" && finalList[1].Text == "插话打断" &&
                  finalList[1].UtteranceId == utt2Id && finalList[0].UtteranceId != utt2Id,
                "PersistentVoiceClient: full-duplex barge-in fires SpeechStarted immediately while prior turn finalizes");
        }

        // 37. ConnectOnStart idle disconnect transitions cleanly to Hibernating before any speech, then wakes once
        {
            var sockets = new List<FakeVoiceSocket>();
            var readyTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var hibernatedTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            using var client = new PersistentVoiceClient(
                () =>
                {
                    var s = new FakeVoiceSocket((sock, msg) =>
                    {
                        if (msg.GetProperty("type").GetString() == "session.update")
                            sock.EnqueueServer(SessionUpdatedJson);
                        else if (msg.GetProperty("type").GetString() == "input_audio_buffer.commit")
                        {
                            sock.EnqueueServer("""{"type":"input_audio_buffer.committed","item_id":"eager-1"}""");
                            sock.EnqueueServer("""{"type":"conversation.item.input_audio_transcription.completed","item_id":"eager-1","transcript":"冷启动唤醒"}""");
                        }
                    });
                    lock (sockets) sockets.Add(s);
                    return s;
                },
                connectOnStart: true);

            client.ConnectionStateChanged += state =>
            {
                if (state == VoiceConnectionState.Ready) readyTcs.TrySetResult();
                else if (state == VoiceConnectionState.Hibernating) hibernatedTcs.TrySetResult();
            };

            var finals = new ConcurrentQueue<VoiceTranscriptEvent>();
            client.TranscriptReceived += e => { if (e.IsFinal) finals.Enqueue(e); };

            var audioChannel = Channel.CreateUnbounded<byte[]>();
            Task runTask = client.RunAsync(audioChannel.Reader.ReadAllAsync(), CancellationToken.None);

            await readyTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
            sockets[0].SimulateServerIdleClose();
            await hibernatedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));

            foreach (var c in Silence40msChunks(15)) audioChannel.Writer.TryWrite(c);
            await Task.Delay(40);
            bool stayedHibernating = client.ConnectCount == 1 && client.ConnectionState == VoiceConnectionState.Hibernating;

            foreach (var c in Speech40msChunks(8)) audioChannel.Writer.TryWrite(c);
            foreach (var c in Silence40msChunks(22)) audioChannel.Writer.TryWrite(c);
            audioChannel.Writer.TryComplete();
            await runTask.WaitAsync(TimeSpan.FromSeconds(5));

            check(stayedHibernating && client.ConnectCount == 2 &&
                  finals.Count == 1 && finals.TryPeek(out var ef) && ef.Text == "冷启动唤醒",
                "PersistentVoiceClient: ConnectOnStart idle disconnect hibernates without spam and wakes once on speech");
        }
    }

    private sealed class HoldPredictor : IAcousticTurnPredictor
    {
        public TurnPredictionResult? PredictEndOfTurn(ReadOnlySpan<byte> pcm16Mono24k) => new(0.1f, 0);
    }

    private static async Task RunInterruptedHybridCaptureChecksAsync(Action<bool, string> check)
    {
        byte[] prefix = MakePcm16Tone(24_000, 3840, 300, 4000);
        byte[] tail = MakePcm16Tone(24_000, 3840, 500, 6000);
        byte[] fresh = MakePcm16Tone(24_000, 3840, 700, 8000);
        byte[] quiet = new byte[60 * PersistentVoiceClient.FrameBytes20ms];
        foreach (string failure in new[] { "receive", "handshake", "append", "tentative", "created EOF", "updated EOF",
                                           "capped append", "capped commit", "clear", "mute" })
        {
            bool capped = failure.StartsWith("capped", StringComparison.Ordinal);
            var sockets = new List<FakeVoiceSocket>();
            var dormant = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var starts = new ConcurrentQueue<string>();
            var discards = new ConcurrentQueue<string?>();
            var finals = new ConcurrentQueue<string>();
            FakeVoiceSocket Open()
            {
                bool first = sockets.Count == 0;
                int appended = 0;
                var socket = new FakeVoiceSocket((s, message) =>
                {
                    switch (message.GetProperty("type").GetString())
                    {
                        case "session.update" when first && failure == "handshake":
                        case "input_audio_buffer.append" when first && failure is "append" or "capped append" && ++appended == (capped ? 20 : 3):
                        case "input_audio_buffer.commit" when first && failure is "tentative" or "capped commit":
                        case "input_audio_buffer.clear" when first && failure is "clear" or "mute":
                            throw new WebSocketException("Simulated voice transport loss");
                        case "session.update" when first && failure == "updated EOF":
                            s.SimulateServerIdleClose();
                            break;
                        case "session.update":
                            s.EnqueueServer(SessionUpdatedJson);
                            break;
                        case "input_audio_buffer.commit":
                            s.EnqueueServer("""{"type":"input_audio_buffer.committed","item_id":"fresh"}""");
                            s.EnqueueServer("""{"type":"conversation.item.input_audio_transcription.completed","item_id":"fresh","transcript":"calendar"}""");
                            break;
                    }
                }, autoCreated: !first || failure != "created EOF");
                if (first && failure == "created EOF")
                    socket.SimulateServerIdleClose();
                sockets.Add(socket);
                return socket;
            }

            using var client = new PersistentVoiceClient(new HybridVadConfiguration { MinOnsetFrames = 1, MaxTurnSeconds = capped ? 0.4 : 30 },
                turnPredictor: new HoldPredictor(), envReader: _ => null, socketFactory: Open);
            client.SpeechStarted += starts.Enqueue;
            client.SpeechDiscarded += (id, _) => discards.Enqueue(id);
            client.CompletedTranscriptReceived += (_, text, _) => finals.Enqueue(text);
            client.ConnectionStateChanged += state =>
            {
                if (state == VoiceConnectionState.Hibernating) dormant.TrySetResult();
            };
            bool quietBeforeFresh = false;
            async IAsyncEnumerable<byte[]> Capture()
            {
                yield return capped ? MakePcm16Tone(24_000, 9600, 300, 4000) : prefix;
                if (failure == "receive")
                {
                    sockets[0].SimulateServerIdleClose();
                    await dormant.Task.WaitAsync(TimeSpan.FromSeconds(3));
                }
                if (failure == "tentative")
                    yield return new byte[40 * PersistentVoiceClient.FrameBytes20ms];
                if (failure is "clear" or "mute")
                {
                    if (failure == "mute")
                    {
                        client.Muted = true;
                        client.Muted = false;
                    }
                    else
                    {
                        try { await client.ClearAudioBufferAsync(); }
                        catch (WebSocketException) { }
                    }
                    await dormant.Task.WaitAsync(TimeSpan.FromSeconds(3));
                }
                else
                {
                    yield return tail;
                    yield return quiet;
                }
                quietBeforeFresh = starts.Count == 1 && sockets.Count == 1 && finals.IsEmpty;
                yield return fresh;
                yield return quiet;
            }
            try { await client.RunAsync(Capture(), CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(6)); }
            catch (AssistantException) when (failure is "created EOF" or "updated EOF")
            {
                check(false, $"Hybrid {failure} stopped the entire session");
                continue;
            }
            check(quietBeforeFresh && sockets.Count == 2 && starts.Count == 2 && discards.SequenceEqual([starts.First()]) &&
                  finals.SequenceEqual(["calendar"]) && sockets[1].CommitCount == 1 &&
                  sockets[1].GetAllAppendedAudio().SequenceEqual(fresh.Concat(quiet.Take((capped ? 12 : 40) * PersistentVoiceClient.FrameBytes20ms))),
                $"Hybrid {failure} loss wakes only for fresh PCM, not an interrupted suffix (opens={sockets.Count}, starts={starts.Count}, finals={finals.Count})");
        }
    }

    private static async Task RunQueuedHandshakeLossCheckAsync(Action<bool, string> check, string scenario)
    {
        var first = new FakeVoiceSocket((_, _) => throw new WebSocketException("Wake failed"), autoCreated: false);
        var next = new FakeVoiceSocket((s, m) =>
        {
            if (m.GetProperty("type").GetString() == "session.update")
                s.EnqueueServer(SessionUpdatedJson);
        });
        int opens = 0;
        var starts = new List<string>();
        var discards = new ConcurrentQueue<string?>();
        bool clipped = scenario == "consecutive cuts";
        bool preRoll = scenario is "pending onset" or "pre-roll";
        var configuration = preRoll
            ? new HybridVadConfiguration { MaxTurnSeconds = 0.4 }
            : new HybridVadConfiguration { MinOnsetFrames = 1, SilenceDurationMs = 160, MaxTurnSeconds = clipped ? 0.4 : 30, PreRollChunks = 0 };
        using var client = new PersistentVoiceClient(configuration, socketFactory: () => ++opens == 1 ? first : next);
        client.SpeechStarted += starts.Add;
        client.SpeechDiscarded += (uid, _) => discards.Enqueue(uid);
        byte[] quiet = new byte[configuration.SilenceDurationMs / 20 * PersistentVoiceClient.FrameBytes20ms];
        byte[] fresh = MakePcm16Tone(24_000, 3840, 700, 8000);
        byte[] prefix = MakePcm16Tone(24_000, 4800, 300, 4000);
        if (preRoll)
            await client.AppendAudioPcm16Async(prefix);
        var opening = client.AppendAudioPcm16Async(prefix);
        int split = scenario == "pre-roll" ? quiet.Length / 2 : 0;
        var queued = Task.WhenAll(
            client.AppendAudioPcm16Async(MakePcm16Tone(24_000, 4800, 500, 6000)),
            clipped ? client.AppendAudioPcm16Async(MakePcm16Tone(24_000, 9600, 550, 6000)) : Task.CompletedTask,
            client.AppendAudioPcm16Async(quiet[..split]),
            client.AppendAudioPcm16Async(quiet[split..]),
            client.AppendAudioPcm16Async(fresh[..(fresh.Length / 2)]),
            client.AppendAudioPcm16Async(fresh[(fresh.Length / 2)..]),
            client.AppendAudioPcm16Async(quiet));
        first.EnqueueServer("""{"type":"session.created"}""");
        bool failed = false;
        try { await opening.WaitAsync(TimeSpan.FromSeconds(3)); }
        catch (WebSocketException) { failed = true; }
        await queued.WaitAsync(TimeSpan.FromSeconds(3));
        check(failed && starts.Count == (clipped ? 3 : 2) && discards.SequenceEqual(starts.SkipLast(1)) && opens == 2 &&
              next.CommitCount == 1 && next.GetAllAppendedAudio().SequenceEqual(fresh.Concat(quiet)),
            $"A failed wake drops only the interrupted PCM and keeps a queued fresh phrase ({scenario}, commits={next.CommitCount}, bytes={next.GetAllAppendedAudio().Length})");
    }

    private static async Task RunWakeBufferChecksAsync(Action<bool, string> check)
    {
        static byte[] Utterance(int frames, byte marker)
        {
            var audio = new byte[frames * PersistentVoiceClient.FrameBytes20ms];
            Array.Fill(audio, marker);
            audio[0] = (byte)AcousticState.SpeechStarted;
            audio[^PersistentVoiceClient.FrameBytes20ms] = (byte)AcousticState.TurnEnded;
            return audio;
        }

        static void Final(FakeVoiceSocket socket, string id)
        {
            socket.EnqueueServer($$"""{"type":"input_audio_buffer.committed","item_id":"{{id}}"}""");
            socket.EnqueueServer($$"""{"type":"conversation.item.input_audio_transcription.completed","item_id":"{{id}}","transcript":"{{id}}"}""");
        }

        var timeout = TimeSpan.FromSeconds(5);
        // Reproduce a cold microphone start: 25 pre-roll frames, then 108 uploads
        // queued before Ready. More speech arrives while the first write is blocked.
        var firstReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseWrite = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cold = new FakeVoiceSocket((s, m) =>
        {
            if (m.GetProperty("type").GetString() == "session.update") s.EnqueueServer(SessionUpdatedJson);
            if (m.GetProperty("type").GetString() == "input_audio_buffer.commit") Final(s, "first");
        }, autoCreated: false) { AppendGate = releaseWrite.Task };
        using (var client = new PersistentVoiceClient(() => cold, connectOnStart: true,
            turnOptions: new AcousticTurnOptions { OnsetWindowFrames = 11, OnsetRequiredVoicedFrames = 7, MinSpeechMs = 140 }))
        {
            var starts = new ConcurrentQueue<string>();
            var finals = new ConcurrentQueue<VoiceTranscriptEvent>();
            var discards = new ConcurrentQueue<SpeechDiscardReason>();
            client.SpeechStarted += starts.Enqueue;
            client.SpeechDiscarded += (_, reason) => discards.Enqueue(reason);
            client.TranscriptReceived += e => { if (e.IsFinal) finals.Enqueue(e); };
            client.TranscriptionConnected += (_, _) => firstReady.TrySetResult();
            var prefix = Silence40msChunks(8).Append(MakeQuietMarker40msChunk(0x47))
                .Concat(Speech40msChunks(111)).Append(Make20msSpeechFrame()).SelectMany(x => x).ToArray();
            var tail = Speech40msChunks(12).Concat(Silence40msChunks(17))
                .Append(new byte[PersistentVoiceClient.FrameBytes20ms]).SelectMany(x => x).ToArray();
            async IAsyncEnumerable<byte[]> ColdStart()
            {
                yield return prefix;
                cold.EnqueueServer("""{"type":"session.created"}""");
                await firstReady.Task.WaitAsync(timeout);
                yield return tail;
                releaseWrite.TrySetResult();
            }
            await client.RunAsync(ColdStart(), CancellationToken.None).WaitAsync(timeout);
            var uploaded = cold.GetAllAppendedAudio();
            check(prefix.Length == 231360 && uploaded.SequenceEqual(prefix.Concat(tail)) &&
                  cold.CommitCount == 1 && discards.IsEmpty && starts.Count == 1 &&
                  finals.Count == 1 && finals.Single().UtteranceId == starts.Single(),
                $"Cold start preserves all pre-roll and live speech through Ready and one owned Final (uploaded={uploaded.Length}, discarded={discards.Count})");
        }

        foreach (string condition in new[] { "maximum", "overflow", "failed", "partial frame", "onset", "mid-speech", "mute", "stop" })
        {
            bool speaking = condition is "onset" or "mid-speech";
            bool failedSetup = speaking || condition is "failed" or "partial frame";
            var initial = new FakeVoiceSocket((s, m) =>
            {
                if (m.GetProperty("type").GetString() == "session.update") s.EnqueueServer(SessionUpdatedJson);
                if (m.GetProperty("type").GetString() == "input_audio_buffer.commit") Final(s, "valid");
            }, autoCreated: false);
            var retry = new FakeVoiceSocket((s, m) =>
            {
                if (m.GetProperty("type").GetString() == "session.update") s.EnqueueServer(SessionUpdatedJson);
                if (m.GetProperty("type").GetString() == "input_audio_buffer.commit") Final(s, $"retry{s.CommitCount}");
            });
            int opens = 0;
            var discarded = new ConcurrentQueue<SpeechDiscardReason>();
            var failed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            IAcousticTurnDetector detector = condition switch
            {
                "onset" => new OnFirstOnsetDetector(() =>
                {
                    initial.EnqueueServer("""{"type":"session.closed"}""");
                    failed.Task.WaitAsync(timeout).GetAwaiter().GetResult();
                }),
                "mid-speech" => new AcousticTurnDetector(),
                _ => new MarkedTurnDetector()
            };
            using var client = new PersistentVoiceClient(() => ++opens == 1 ? initial : retry,
                turnDetector: detector, connectOnStart: true);
            client.ConnectionStateChanged += state =>
            {
                if (state == VoiceConnectionState.Hibernating) failed.TrySetResult();
            };
            client.SpeechDiscarded += (_, reason) => discarded.Enqueue(reason);
            byte[] first = speaking ? Speech40msChunks(10).SelectMany(x => x).ToArray() :
                Utterance(condition switch { "maximum" => 750, "overflow" => 751, "failed" => 45, _ => 300 }, 25);
            byte[] fresh = speaking
                ? Speech40msChunks(10).SelectMany(x => x).Concat(new byte[35 * PersistentVoiceClient.FrameBytes20ms]).ToArray()
                : Utterance(12, 83);
            async IAsyncEnumerable<byte[]> DuringSetup()
            {
                yield return first;
                if (condition == "stop")
                {
                    await client.StopAsync();
                    yield break;
                }
                if (condition == "mute") { client.Muted = true; client.Muted = false; }
                if (failedSetup)
                {
                    if (condition == "failed") yield return new byte[PersistentVoiceClient.FrameBytes20ms];
                    if (condition == "partial frame") yield return new byte[PersistentVoiceClient.FrameBytes20ms / 2];
                    if (condition != "onset") initial.EnqueueServer("""{"type":"session.closed"}""");
                    await failed.Task.WaitAsync(timeout);
                    if (speaking) yield return fresh;
                }
                if (condition != "maximum") yield return fresh;
                if (!failedSetup) initial.EnqueueServer("""{"type":"session.created"}""");
            }
            await client.RunAsync(DuringSetup(), CancellationToken.None).WaitAsync(timeout);
            byte[] expected = condition switch { "stop" => [], "maximum" => first, _ => fresh };
            bool retired = condition == "maximum" ? discarded.IsEmpty :
                discarded.SequenceEqual([condition is "stop" or "mute" ? SpeechDiscardReason.Cleared : SpeechDiscardReason.Disconnected]);
            check(retired && initial.GetAllAppendedAudio().Concat(retry.GetAllAppendedAudio()).SequenceEqual(expected) &&
                  initial.CommitCount + retry.CommitCount == (condition == "stop" ? 0 : 1),
                $"Cold setup {condition} keeps only intact eligible commands, with no stale replay (commits={initial.CommitCount + retry.CommitCount})");
        }

        // Issue #2: connectOnStart resolves auth headers BEFORE the 15s WebSocket HandshakeTimeout and
        // surfaces auth AssistantException via TranscriptionErrorReceived("voice_auth_failed") instead of failing silently.
        {
            var authErrors = new ConcurrentQueue<(string? Code, string Message)>();
            var hibernated = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var authClient = new PersistentVoiceClient(
                socketFactory: () => new FakeVoiceSocket((s, m) => s.EnqueueServer(SessionUpdatedJson)),
                headerProvider: _ => ValueTask.FromException<IReadOnlyDictionary<string, string>?>(
                    new AssistantException("请先登录微软账号")),
                turnDetector: new MarkedTurnDetector(),
                connectOnStart: true);
            authClient.ConnectionStateChanged += st => { if (st == VoiceConnectionState.Hibernating) hibernated.TrySetResult(); };
            authClient.TranscriptionErrorReceived += (code, msg, _) => authErrors.Enqueue((code, msg));
            async IAsyncEnumerable<byte[]> WaitForAuthError()
            {
                await hibernated.Task.WaitAsync(timeout);
                yield break;
            }
            await authClient.RunAsync(WaitForAuthError(), CancellationToken.None).WaitAsync(timeout);
            check(authErrors.TryDequeue(out var err) && err.Code == "voice_auth_failed" && err.Message.Contains("登录"),
                "v1.52 #2: connectOnStart auth failure surfaces voice_auth_failed instead of failing silently");
        }

        // Issue #2 R1 P1: Slow interactive login (>15s) MUST discard stale pre-login utterances by capture age
        // so short commands spoken before/during browser login are never replayed after login completes.
        {
            double clock = 100.0;
            var authEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseAuth = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var staleDiscards = new ConcurrentQueue<SpeechDiscardReason>();
            var slowLoginSocket = new FakeVoiceSocket((s, m) =>
            {
                if (m.GetProperty("type").GetString() == "session.update") s.EnqueueServer(SessionUpdatedJson);
                if (m.GetProperty("type").GetString() == "input_audio_buffer.commit") Final(s, "fresh_after_login");
            });
            using var slowClient = new PersistentVoiceClient(
                socketFactory: () => slowLoginSocket,
                headerProvider: async ct =>
                {
                    authEntered.TrySetResult();
                    await releaseAuth.Task.WaitAsync(ct);
                    clock += 20.0; // Simulate 20s browser sign-in
                    return new Dictionary<string, string> { ["Authorization"] = "Bearer fresh" };
                },
                turnDetector: new MarkedTurnDetector(),
                connectOnStart: true,
                nowProvider: () => clock);
            slowClient.SpeechDiscarded += (_, reason) => staleDiscards.Enqueue(reason);
            byte[] preLogin = Utterance(12, 41);
            byte[] postLogin = Utterance(12, 73);
            async IAsyncEnumerable<byte[]> SlowLoginAudio()
            {
                await authEntered.Task.WaitAsync(timeout);
                yield return preLogin;
                releaseAuth.TrySetResult();
                await Task.Delay(60);
                yield return postLogin;
            }
            await slowClient.RunAsync(SlowLoginAudio(), CancellationToken.None).WaitAsync(timeout);
            check(staleDiscards.SequenceEqual([SpeechDiscardReason.Disconnected]) &&
                  slowLoginSocket.CommitCount == 1 &&
                  slowLoginSocket.GetAllAppendedAudio().SequenceEqual(postLogin),
                "v1.52 #2 R1: slow login expires stale pre-login speech by 15s capture age and uploads only fresh post-login speech");
        }

        // Issue #2 R2 P1: Dormant wake reconnect after initial startup MUST ALSO discard utterances that aged >15s
        // while interactive re-authentication was in flight.
        {
            double clock = 300.0;
            int headerCalls = 0;
            var wakeFirstReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var dormantNow = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var wakeDiscards = new ConcurrentQueue<SpeechDiscardReason>();
            var firstSocket = new FakeVoiceSocket((s, m) => s.EnqueueServer(SessionUpdatedJson));
            var wakeSocket = new FakeVoiceSocket((s, m) =>
            {
                if (m.GetProperty("type").GetString() == "session.update") s.EnqueueServer(SessionUpdatedJson);
                if (m.GetProperty("type").GetString() == "input_audio_buffer.commit") Final(s, "fresh_wake");
            });
            int opens = 0;
            using var wakeClient = new PersistentVoiceClient(
                socketFactory: () => ++opens == 1 ? firstSocket : wakeSocket,
                headerProvider: _ =>
                {
                    if (Interlocked.Increment(ref headerCalls) >= 2)
                        clock += 20.0; // Simulate 20s interactive re-auth during dormant reconnect
                    return ValueTask.FromResult<IReadOnlyDictionary<string, string>?>(
                        new Dictionary<string, string> { ["Authorization"] = "Bearer fresh" });
                },
                turnDetector: new MarkedTurnDetector(),
                connectOnStart: true,
                nowProvider: () => clock);
            wakeClient.ConnectionStateChanged += st =>
            {
                if (st == VoiceConnectionState.Ready) wakeFirstReady.TrySetResult();
                if (st == VoiceConnectionState.Hibernating) dormantNow.TrySetResult();
            };
            wakeClient.SpeechDiscarded += (_, reason) => wakeDiscards.Enqueue(reason);
            byte[] staleWake = Utterance(12, 47);
            byte[] freshWake = Utterance(12, 89);
            async IAsyncEnumerable<byte[]> DormantSlowAuth()
            {
                await wakeFirstReady.Task.WaitAsync(timeout);
                firstSocket.SimulateServerIdleClose();
                await dormantNow.Task.WaitAsync(timeout);
                yield return staleWake;
                await Task.Delay(60);
                yield return freshWake;
            }
            await wakeClient.RunAsync(DormantSlowAuth(), CancellationToken.None).WaitAsync(timeout);
            check(opens == 2 && wakeDiscards.SequenceEqual([SpeechDiscardReason.Disconnected]) &&
                  wakeSocket.CommitCount == 1 &&
                  wakeSocket.GetAllAppendedAudio().SequenceEqual(freshWake),
                "v1.52 #2 R2: dormant reconnect slow re-auth expires stale pre-auth speech after EnsureConnectedAsync and commits only fresh speech");
        }

        foreach (var scenario in new[] { "overflow", "mute", "long turn" })
        {
            bool mute = scenario == "mute";
            bool longTurn = scenario == "long turn";
            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var dormant = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var drained = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var starts = new ConcurrentQueue<string>();
            var discards = new ConcurrentQueue<(string? Id, SpeechDiscardReason Reason)>();
            var finals = new ConcurrentQueue<VoiceTranscriptEvent>();
            var initial = new FakeVoiceSocket((s, m) => s.EnqueueServer(SessionUpdatedJson));
            var wake = new FakeVoiceSocket((s, m) =>
            {
                string? type = m.GetProperty("type").GetString();
                if (type == "session.update")
                    s.EnqueueServer(SessionUpdatedJson);
                if (type == "input_audio_buffer.commit")
                    Final(s, $"item{s.CommitCount}");
            }, autoCreated: false);
            int created = 0;
            using var client = new PersistentVoiceClient(() => ++created == 1 ? initial : wake,
                turnDetector: new MarkedTurnDetector(), connectOnStart: true);
            client.ConnectionStateChanged += state =>
            {
                if (state == VoiceConnectionState.Ready) ready.TrySetResult();
                if (state == VoiceConnectionState.Hibernating) dormant.TrySetResult();
            };
            client.SpeechStarted += starts.Enqueue;
            client.SpeechDiscarded += (id, reason) => discards.Enqueue((id, reason));
            client.TranscriptReceived += e => { if (e.IsFinal) finals.Enqueue(e); };
            var b = Utterance(100, 22);
            var c = Utterance(140, 33);
            async IAsyncEnumerable<byte[]> Audio()
            {
                await ready.Task.WaitAsync(timeout);
                initial.SimulateServerIdleClose();
                await dormant.Task.WaitAsync(timeout);
                yield return Utterance(longTurn ? 640 : 60, 11);
                if (mute)
                {
                    client.Muted = true;
                    client.Muted = false;
                }
                yield return b;
                if (!mute)
                    yield return c;
                drained.TrySetResult();
            }
            Task run = client.RunAsync(Audio(), CancellationToken.None);
            await drained.Task.WaitAsync(timeout);
            wake.EnqueueServer("""{"type":"session.created"}""");
            await run.WaitAsync(timeout);
            var expected = mute ? b : b.Concat(c).ToArray();
            check(created == 2 && wake.GetAllAppendedAudio().SequenceEqual(expected) &&
                  wake.CommitCount == starts.Count - 1 && finals.Select(f => f.UtteranceId).SequenceEqual(starts.Skip(1)) &&
                  discards.Count == 1 && discards.Single() == (starts.First(), mute ? SpeechDiscardReason.Cleared : SpeechDiscardReason.Disconnected),
                $"A held wake handshake ({scenario}) retains only complete later UIDs without blocking capture or replaying a dropped suffix");
        }

        var appendStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resumeAppend = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var blocked = new FakeVoiceSocket((s, m) =>
        {
            switch (m.GetProperty("type").GetString())
            {
                case "session.update": s.EnqueueServer(SessionUpdatedJson); break;
                case "input_audio_buffer.append": appendStarted.TrySetResult(); break;
                case "input_audio_buffer.commit": Final(s, "after_mute"); break;
            }
        }) { AppendGate = resumeAppend.Task };
        using (var client = new PersistentVoiceClient(() => blocked, turnDetector: new MarkedTurnDetector()))
        {
            var afterMute = Utterance(8, 88);
            async IAsyncEnumerable<byte[]> DuringAppend()
            {
                yield return Utterance(6, 99);
                await appendStarted.Task.WaitAsync(timeout);
                client.Muted = true;
                client.Muted = false;
                yield return afterMute;
                resumeAppend.TrySetResult();
            }

            await client.RunAsync(DuringAppend(), CancellationToken.None).WaitAsync(timeout);
            var messages = blocked.SentSnapshot;
            check(messages.Count(m => m.GetProperty("type").GetString() == "input_audio_buffer.clear") == 1 &&
                  messages[2].GetProperty("type").GetString() == "input_audio_buffer.clear" && blocked.CommitCount == 1 &&
                  messages.Skip(3).Where(m => m.TryGetProperty("audio", out _))
                      .SelectMany(m => m.GetProperty("audio").GetBytesFromBase64()).SequenceEqual(afterMute),
                "Mute during a blocked pre-roll sends a non-droppable clear before the next UID, even at EOF");
        }

        foreach (var failure in new[] { "none", "write", "disconnect" })
        {
            bool failClear = failure != "none";
            var sockets = new List<FakeVoiceSocket>();
            var discards = new ConcurrentQueue<SpeechDiscardReason>();
            var shortTurn = Utterance(4, 44);
            var validTurn = Utterance(5, 55);
            using var client = new PersistentVoiceClient(() =>
            {
                var socket = new FakeVoiceSocket((s, m) =>
                {
                    switch (m.GetProperty("type").GetString())
                    {
                        case "session.update": s.EnqueueServer(SessionUpdatedJson); break;
                        case "input_audio_buffer.clear" when failure == "write": throw new WebSocketException("Simulated clear failure");
                        case "input_audio_buffer.clear" when failure == "disconnect": s.SimulateServerIdleClose(); break;
                        case "input_audio_buffer.commit": Final(s, $"valid{s.CommitCount}"); break;
                    }
                }) { AutoClearAck = !failClear };
                sockets.Add(socket);
                return socket;
            }, turnDetector: new MarkedTurnDetector());
            client.SpeechDiscarded += (_, reason) => discards.Enqueue(reason);
            await client.RunAsync(FiniteChunks([shortTurn, validTurn]), CancellationToken.None).WaitAsync(timeout);
            var sent = sockets[0].SentSnapshot.Select(m => m.GetProperty("type").GetString()).ToList();
            int clear = sent.IndexOf("input_audio_buffer.clear");
            check(clear > 0 && !sent.Take(clear).Contains("input_audio_buffer.commit") &&
                  sockets.Count == (failClear ? 2 : 1) && sockets.Sum(s => s.CommitCount) == 1 &&
                  (!failClear || (clear == sent.Count - 1 && sockets[1].GetAllAppendedAudio().SequenceEqual(validTurn))) &&
                  discards.SequenceEqual([SpeechDiscardReason.CommitFailed]),
                $"A 3840-byte turn cannot commit; clear failure={failure} keeps residual audio out of the 4800-byte boundary turn");
        }

        var events = new ConcurrentQueue<VoiceTranscriptEvent>();
        var ids = new ConcurrentQueue<string>();
        var delayed = new FakeVoiceSocket((s, m) =>
        {
            if (m.GetProperty("type").GetString() == "session.update")
                s.EnqueueServer(SessionUpdatedJson);
            if (m.GetProperty("type").GetString() == "input_audio_buffer.commit" && s.CommitCount == 2)
            {
                s.EnqueueServer("""{"type":"input_audio_buffer.committed","item_id":"a"}""");
                Final(s, "a"); // duplicate ACK before Final A, with B still waiting
                Final(s, "b");
            }
        });
        using var paired = new PersistentVoiceClient(() => delayed, turnDetector: new MarkedTurnDetector());
        paired.SpeechStarted += ids.Enqueue;
        paired.TranscriptReceived += e => { if (e.IsFinal) events.Enqueue(e); };
        await paired.RunAsync(FiniteChunks([Utterance(6, 66), Utterance(6, 77)]), CancellationToken.None).WaitAsync(timeout);
        check(events.Select(e => e.Text).SequenceEqual(["a", "b"]) && events.Select(e => e.UtteranceId).SequenceEqual(ids),
            "Duplicate live ACK A never consumes a second UID while both completions are delayed");

        var failedFirst = new FakeVoiceSocket((s, m) =>
        {
            if (m.GetProperty("type").GetString() == "session.update")
                s.EnqueueServer(SessionUpdatedJson);
            if (m.GetProperty("type").GetString() == "input_audio_buffer.commit" && s.CommitCount == 2)
            {
                s.EnqueueServer("""{"type":"conversation.item.input_audio_transcription.failed","item_id":"failed_a"}""");
                Final(s, "survivor_b");
            }
        });
        using var afterFailure = new PersistentVoiceClient(() => failedFirst, turnDetector: new MarkedTurnDetector());
        var failedIds = new ConcurrentQueue<string>();
        var received = new ConcurrentQueue<VoiceTranscriptEvent>();
        afterFailure.SpeechStarted += failedIds.Enqueue;
        afterFailure.TranscriptReceived += e => { if (e.IsFinal) received.Enqueue(e); };
        await afterFailure.RunAsync(FiniteChunks([Utterance(6, 22), Utterance(6, 33)]), CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(8));
        check(received.Count == 1 && received.Single().UtteranceId == failedIds.Last() && received.Single().Text == "survivor_b",
            "Pre-ACK failure A retires its live context without stranding the ACK or Final for B");

        var clearSent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var fenced = new FakeVoiceSocket((s, m) =>
        {
            switch (m.GetProperty("type").GetString())
            {
                case "session.update": s.EnqueueServer(SessionUpdatedJson); break;
                case "input_audio_buffer.clear": clearSent.TrySetResult(); break;
                case "input_audio_buffer.commit": Final(s, "clean_b"); break;
            }
        }) { AutoClearAck = false };
        using var guarded = new PersistentVoiceClient(() => fenced, turnDetector: new MarkedTurnDetector());
        var live = new ConcurrentQueue<VoiceTranscriptEvent>();
        guarded.TranscriptReceived += live.Enqueue;
        var fencedRun = guarded.RunAsync(FiniteChunks([Utterance(4, 22), Utterance(6, 33)]), CancellationToken.None);
        await clearSent.Task.WaitAsync(timeout);
        ulong gen = guarded.CurrentConnectionGeneration;
        const string cleared = """{"type":"input_audio_buffer.cleared"}""";
        guarded.HandleServerEventJson(cleared, gen - 1);
        guarded.HandleServerEventJson("""{"type":"conversation.item.input_audio_transcription.delta","item_id":"late_a","delta":"old"}""", gen);
        await Task.Delay(40);
        bool waitedForAck = fenced.SentSnapshot.Last().GetProperty("type").GetString() == "input_audio_buffer.clear";
        guarded.HandleServerEventJson(cleared, gen);
        await fencedRun.WaitAsync(timeout);
        check(waitedForAck && live.All(e => e.Text != "old") && live.Single(e => e.IsFinal).Text == "clean_b",
            "A stale clear ACK and a late partial cannot cross the same-generation clear fence into B");

        var commitStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var commitSent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var posted = new FakeVoiceSocket((s, m) =>
        {
            if (m.GetProperty("type").GetString() == "session.update")
                s.EnqueueServer(SessionUpdatedJson);
            if (m.GetProperty("type").GetString() == "input_audio_buffer.commit")
                commitStarted.TrySetResult();
        }) { CommitGate = commitSent.Task };
        using var postedClient = new PersistentVoiceClient(() => posted, turnDetector: new MarkedTurnDetector());
        var committedFinals = new ConcurrentQueue<VoiceTranscriptEvent>();
        postedClient.TranscriptReceived += e => { if (e.IsFinal) committedFinals.Enqueue(e); };
        var postedRun = postedClient.RunAsync(FiniteChunks([Utterance(6, 44)]), CancellationToken.None);
        await commitStarted.Task.WaitAsync(timeout);
        postedClient.Muted = true;
        postedClient.Muted = false;
        commitSent.TrySetResult();
        Final(posted, "posted");
        await postedRun.WaitAsync(timeout);
        check(posted.CommitCount == 1 && committedFinals.Single().Text == "posted" &&
              posted.SentSnapshot.All(m => m.GetProperty("type").GetString() != "input_audio_buffer.clear"),
            "A mute after the commit has reached the socket does not clear or steal its pending Final");
    }

    private sealed class OnFirstOnsetDetector(Action onFirstOnset) : IAcousticTurnDetector
    {
        private readonly AcousticTurnDetector _detector = new();
        private bool _fired;

        public void Reset() => _detector.Reset();
        public AcousticFrameDecision ProcessFrame(ReadOnlySpan<byte> frame)
        {
            var decision = _detector.ProcessFrame(frame);
            if (!_fired && decision.State == AcousticState.SpeechStarted)
            {
                _fired = true;
                onFirstOnset();
            }
            return decision;
        }
    }

    private sealed class MarkedTurnDetector : IAcousticTurnDetector
    {
        public void Reset() { }
        public AcousticFrameDecision ProcessFrame(ReadOnlySpan<byte> frame) =>
            new(frame[0] switch
            {
                (byte)AcousticState.SpeechStarted => AcousticState.SpeechStarted,
                (byte)AcousticState.TurnEnded => AcousticState.TurnEnded,
                _ => AcousticState.Speaking
            }, 0.1, true);
    }

    // --- Synthetic PCM helpers ---

    private static byte[] MakeMultiChannelFloat(
        int sampleRate,
        int frames,
        int channels,
        int[] activeChannels,
        double frequencyHz,
        float amplitude,
        float backgroundNoiseOnInactive = 0f)
    {
        var activeSet = new HashSet<int>(activeChannels);
        var bytes = new byte[frames * channels * 4];
        for (int f = 0; f < frames; f++)
        {
            float sample = (float)(amplitude * Math.Sin(2.0 * Math.PI * frequencyHz * f / sampleRate));
            for (int c = 0; c < channels; c++)
            {
                float val = activeSet.Contains(c)
                    ? sample
                    : (backgroundNoiseOnInactive > 0f ? ((f + c) % 2 == 0 ? backgroundNoiseOnInactive : -backgroundNoiseOnInactive) : 0f);
                BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan((f * channels + c) * 4, 4), val);
            }
        }
        return bytes;
    }

    private static byte[] MakePcm16Tone(int sampleRate, int frames, double frequencyHz, short amplitude)
    {
        var bytes = new byte[frames * 2];
        for (int i = 0; i < frames; i++)
        {
            short sample = (short)Math.Round(amplitude * Math.Sin(2.0 * Math.PI * frequencyHz * i / sampleRate));
            BinaryPrimitives.WriteInt16LittleEndian(bytes.AsSpan(i * 2, 2), sample);
        }
        return bytes;
    }

    private static byte[] MakeStereoPcm24(int sampleRate, int frames, double frequencyHz, double amplitude)
    {
        var bytes = new byte[frames * 2 * 3];
        for (int f = 0; f < frames; f++)
        {
            int val = (int)Math.Round(amplitude * 8_388_607.0 * Math.Sin(2.0 * Math.PI * frequencyHz * f / sampleRate));
            for (int c = 0; c < 2; c++)
            {
                int offset = (f * 2 + c) * 3;
                bytes[offset] = (byte)(val & 0xFF);
                bytes[offset + 1] = (byte)((val >> 8) & 0xFF);
                bytes[offset + 2] = (byte)((val >> 16) & 0xFF);
            }
        }
        return bytes;
    }

    private static byte[] MakeMonoPcm32(int sampleRate, int frames, double frequencyHz, double amplitude)
    {
        var bytes = new byte[frames * 4];
        for (int f = 0; f < frames; f++)
        {
            int val = (int)Math.Round(amplitude * int.MaxValue * Math.Sin(2.0 * Math.PI * frequencyHz * f / sampleRate));
            BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(f * 4, 4), val);
        }
        return bytes;
    }

    private static byte[] Make20msSpeechFrame(short amplitude = 4_000, double frequencyHz = 300) =>
        MakePcm16Tone(PersistentVoiceClient.SampleRate, 480, frequencyHz, amplitude);

    private static byte[] MakeConstantFrame(short value)
    {
        var bytes = new byte[PersistentVoiceClient.FrameBytes20ms];
        for (int i = 0; i < bytes.Length / 2; i++)
            BinaryPrimitives.WriteInt16LittleEndian(bytes.AsSpan(i * 2, 2), value);
        return bytes;
    }

    private static byte[] MakeKeyClickTransientFrame()
    {
        var bytes = new byte[PersistentVoiceClient.FrameBytes20ms];
        // Sharp 4-sample mechanical key tap spike inside 480 samples (high crest factor + quarter-concentrated)
        BinaryPrimitives.WriteInt16LittleEndian(bytes.AsSpan(20, 2), 28_000);
        BinaryPrimitives.WriteInt16LittleEndian(bytes.AsSpan(22, 2), -26_000);
        BinaryPrimitives.WriteInt16LittleEndian(bytes.AsSpan(24, 2), 20_000);
        BinaryPrimitives.WriteInt16LittleEndian(bytes.AsSpan(26, 2), -14_000);
        return bytes;
    }

    private static byte[] MakeQuietMarker40msChunk(byte seed)
    {
        // Recognizable low-level waveform (amplitude ~90 -> RMS ~64, safely below 320 VAD threshold)
        var bytes = new byte[PersistentVoiceClient.ChunkBytes40ms];
        for (int i = 0; i < bytes.Length / 2; i++)
        {
            short val = (short)(((i + seed) % 7 - 3) * 30);
            BinaryPrimitives.WriteInt16LittleEndian(bytes.AsSpan(i * 2, 2), val);
        }
        return bytes;
    }

    private static IEnumerable<byte[]> Silence40msChunks(int count)
    {
        for (int i = 0; i < count; i++)
            yield return new byte[PersistentVoiceClient.ChunkBytes40ms];
    }

    private static IEnumerable<byte[]> Speech40msChunks(int count)
    {
        for (int i = 0; i < count; i++)
            yield return MakePcm16Tone(PersistentVoiceClient.SampleRate, 960, frequencyHz: 300, amplitude: 4_000);
    }

    private static async IAsyncEnumerable<byte[]> FiniteChunks(
        IEnumerable<byte[]> chunks,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        await Task.Yield();
        foreach (var chunk in chunks)
        {
            ct.ThrowIfCancellationRequested();
            yield return chunk;
        }
    }

    private static double ComputePcm16Rms(ReadOnlySpan<byte> pcm16)
    {
        int count = pcm16.Length / 2;
        if (count == 0) return 0;
        double sumSq = 0;
        for (int i = 0; i < count; i++)
        {
            double s = BinaryPrimitives.ReadInt16LittleEndian(pcm16.Slice(i * 2, 2));
            sumSq += s * s;
        }
        return Math.Sqrt(sumSq / count);
    }

    private static bool ContainsSubsequence(byte[] haystack, byte[] needle)
    {
        if (needle.Length == 0) return true;
        if (haystack.Length < needle.Length) return false;
        return haystack.AsSpan().IndexOf(needle) >= 0;
    }

    internal sealed class FakeVoiceSocket : IVoiceSocketAdapter
    {
        private readonly Channel<string?> _incoming = Channel.CreateUnbounded<string?>();
        private readonly List<JsonElement> _sent = [];
        private readonly object _gate = new();
        private readonly Action<FakeVoiceSocket, JsonElement>? _onSend;
        private WebSocketState _state = WebSocketState.None;
        private int _closed;

        public FakeVoiceSocket(Action<FakeVoiceSocket, JsonElement>? onSend = null, bool autoCreated = true)
        {
            _onSend = onSend;
            if (autoCreated)
                _incoming.Writer.TryWrite("""{"type":"session.created"}""");
        }

        public WebSocketState State
        {
            get { lock (_gate) return _state; }
        }

        public bool CloseCalled => Volatile.Read(ref _closed) != 0;
        public Task? AppendGate { get; init; }
        public Task? CommitGate { get; init; }
        public bool AutoClearAck { get; init; } = true;

        public IReadOnlyList<JsonElement> SentSnapshot
        {
            get { lock (_gate) return _sent.ToArray(); }
        }

        public int CommitCount
        {
            get { lock (_gate) return _sent.Count(m => m.GetProperty("type").GetString() == "input_audio_buffer.commit"); }
        }

        public byte[] GetAllAppendedAudio()
        {
            lock (_gate)
            {
                using var ms = new MemoryStream();
                foreach (var msg in _sent)
                {
                    if (msg.GetProperty("type").GetString() == "input_audio_buffer.append")
                    {
                        byte[] pcm = msg.GetProperty("audio").GetBytesFromBase64();
                        ms.Write(pcm, 0, pcm.Length);
                    }
                }
                return ms.ToArray();
            }
        }

        public Task ConnectAsync(Uri uri, IReadOnlyDictionary<string, string>? headers, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            lock (_gate) _state = WebSocketState.Open;
            return Task.CompletedTask;
        }

        public Task SendTextAsync(string json, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            JsonElement clone;
            using (var doc = JsonDocument.Parse(json))
                clone = doc.RootElement.Clone();

            lock (_gate)
            {
                if (_state != WebSocketState.Open)
                    throw new WebSocketException("Fake socket is not open.");
                _sent.Add(clone);
            }

            _onSend?.Invoke(this, clone);
            if (AutoClearAck && clone.GetProperty("type").GetString() == "input_audio_buffer.clear")
                EnqueueServer("""{"type":"input_audio_buffer.cleared"}""");
            if (AppendGate is not null && clone.GetProperty("type").GetString() == "input_audio_buffer.append")
                return AppendGate.WaitAsync(ct);
            if (CommitGate is not null && clone.GetProperty("type").GetString() == "input_audio_buffer.commit")
                return CommitGate.WaitAsync(ct);
            return Task.CompletedTask;
        }

        public async Task<string?> ReceiveTextAsync(CancellationToken ct)
        {
            if (!await _incoming.Reader.WaitToReadAsync(ct).ConfigureAwait(false))
                return null;
            return _incoming.Reader.TryRead(out var msg) ? msg : null;
        }

        public Task CloseAsync(WebSocketCloseStatus status, string? statusDescription, CancellationToken ct)
        {
            Interlocked.Exchange(ref _closed, 1);
            lock (_gate) _state = WebSocketState.Closed;
            _incoming.Writer.TryComplete();
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync()
        {
            Interlocked.Exchange(ref _closed, 1);
            lock (_gate) _state = WebSocketState.Closed;
            _incoming.Writer.TryComplete();
            return ValueTask.CompletedTask;
        }

        public void EnqueueServer(string json) => _incoming.Writer.TryWrite(json);

        public void SimulateServerIdleClose()
        {
            lock (_gate) _state = WebSocketState.CloseReceived;
            _incoming.Writer.TryWrite(null);
        }
    }
}
