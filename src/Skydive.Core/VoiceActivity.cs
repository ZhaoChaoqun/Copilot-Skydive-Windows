using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;

namespace Skydive.Core;

internal static class VoiceActivity
{
    private const int FrameBytes = VoiceLive.SampleRate * 2 / 50; // 20 ms, mono PCM16
    private const int PreRollFrames = 25;
    private const int EndSilenceFrames = 40;
    private const int MaxFrames = 60 * 50;

    internal static async IAsyncEnumerable<byte[]> OneTurnAsync(IAsyncEnumerable<byte[]> input,
        IProgress<VoiceUpdate> progress, [EnumeratorCancellation] CancellationToken cancellation = default)
    {
        var preRoll = new Queue<byte[]>(PreRollFrames);
        var frame = new byte[FrameBytes];
        var batch = new byte[5 * FrameBytes];
        int filled = 0, buffered = 0, sentFrames = 0, quietFrames = 0;
        uint recent = 0;
        bool listening = false;
        await foreach (var chunk in input.WithCancellation(cancellation).ConfigureAwait(false))
        {
            cancellation.ThrowIfCancellationRequested();
            if (chunk.Length is 0 or > VoiceLive.SampleRate * 2 || chunk.Length % 2 != 0)
                throw new AssistantException("麦克风返回了无效的 PCM16 音频。");
            if (!listening)
            {
                listening = true;
                progress.Report(new VoiceUpdate(VoicePhase.Listening));
            }
            for (int offset = 0; offset < chunk.Length;)
            {
                cancellation.ThrowIfCancellationRequested();
                int take = Math.Min(FrameBytes - filled, chunk.Length - offset);
                Buffer.BlockCopy(chunk, offset, frame, filled, take);
                filled += take;
                offset += take;
                if (filled < FrameBytes) continue;
                filled = 0;
                bool speech = IsSpeech(frame, sentFrames == 0 ? 500 : 280);
                if (sentFrames == 0)
                {
                    if (preRoll.Count == PreRollFrames) preRoll.Dequeue();
                    preRoll.Enqueue(frame);
                    frame = new byte[FrameBytes];
                    // Require 240 ms of voiced audio within 300 ms before any upload.
                    recent = ((recent << 1) | (speech ? 1u : 0u)) & 0x7fffu;
                    if (BitOperations.PopCount(recent) < 12) continue;
                    sentFrames = preRoll.Count;
                    progress.Report(new VoiceUpdate(VoicePhase.Speaking));
                    yield return preRoll.SelectMany(block => block).ToArray();
                    preRoll.Clear();
                    continue;
                }

                quietFrames = speech ? 0 : quietFrames + 1;
                Buffer.BlockCopy(frame, 0, batch, buffered, FrameBytes);
                buffered += FrameBytes;
                bool end = ++sentFrames >= MaxFrames || quietFrames >= EndSilenceFrames;
                if (buffered == batch.Length || end)
                {
                    yield return batch[..buffered];
                    if (end) yield break;
                    buffered = 0;
                }
            }
        }
        cancellation.ThrowIfCancellationRequested();
        throw new AssistantException("麦克风音频意外中断，未提交本轮。");
    }

    private static bool IsSpeech(ReadOnlySpan<byte> frame, int threshold)
    {
        long sum = 0, squares = 0;
        int crossings = 0, previous = 0;
        for (int i = 0; i < frame.Length; i += 2)
        {
            int sample = BinaryPrimitives.ReadInt16LittleEndian(frame[i..]);
            sum += sample;
            squares += (long)sample * sample;
            if (i != 0 && (sample < 0) != (previous < 0)) crossings++;
            previous = sample;
        }
        // Remove DC energy; reject low-frequency rumble and broadband hiss.
        int count = frame.Length / 2;
        return crossings is >= 2 and <= 135 &&
               squares * count - sum * sum >= (long)threshold * threshold * count * count;
    }
}
