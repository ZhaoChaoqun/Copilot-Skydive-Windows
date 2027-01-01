using System.Net.WebSockets;
using System.Runtime.CompilerServices;
using System.Threading.Channels;

namespace Skydive.Core;

public sealed partial class PersistentVoiceClient
{
    private const int PendingAudioLimit = 120 * ChunkBytes40ms;
    private const int MinimumCommitBytes = SampleRate * sizeof(short) / 10;

    private sealed class ResidualClear(long generation)
    {
        public long Generation { get; } = generation;
        public bool Sent { get; set; }
        public TaskCompletionSource Acknowledged { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Finished { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    // One reader, one capture producer. Only the wake-up is coalescible, never audio or control records.
    // All queue mutations share _stateLock with mute, connection ownership and the commit ledger.
    private sealed class VoiceOutbox(object stateLock, bool eagerConnect)
    {
        private readonly Channel<byte> _wake = Channel.CreateBounded<byte>(new BoundedChannelOptions(1)
        {
            SingleReader = true,
            FullMode = BoundedChannelFullMode.DropWrite
        });
        private readonly LinkedList<OutboundCommand> _pending = new();
        private int _bytes;
        // Eager authentication and the first handshake run concurrently with capture.
        // Bound this one-time reserve by the handshake deadline, including pre-roll.
        private int _byteLimit = eagerConnect
            ? checked((int)HandshakeTimeout.TotalSeconds * SampleRate * sizeof(short))
            : PendingAudioLimit;
        public bool Starting { get; private set; } = eagerConnect;
        public volatile bool ResetIdleCapture;
        public ResidualClear? PendingClear { get; private set; }

        public bool HasWork => _pending.Count != 0 || PendingClear is not null;
        public bool OwnsStart(string uid) =>
            _pending.First?.Value is { Kind: OutboundCommandKind.StartUtterance } first && first.UtteranceId == uid;

        public void Complete() => _wake.Writer.TryComplete();

        public void RequireClear(long generation)
        {
            PendingClear ??= new ResidualClear(generation);
            _wake.Writer.TryWrite(0);
        }

        public void FinishClear()
        {
            PendingClear?.Finished.TrySetResult();
            PendingClear = null;
        }

        public void FinishStartup()
        {
            Starting = false;
            // Keep only the backlog that actually arrived. Reclaim this headroom
            // on dequeue, not at Ready, when the first append is still in flight.
            _byteLimit = Math.Min(_byteLimit, _bytes + PendingAudioLimit);
        }

        public string? OldestOverBudget => _bytes > _byteLimit
            ? _pending.First(c => c.Payload is { Length: > 0 }).UtteranceId
            : null;

        public void Enqueue(OutboundCommand command)
        {
            _pending.AddLast(command);
            _bytes += command.Payload?.Length ?? 0;
            _wake.Writer.TryWrite(0);
        }

        public (int Bytes, int Chunks) RemoveUtterance(string uid)
        {
            int before = _bytes;
            int chunks = 0;
            for (var node = _pending.First; node is not null;)
            {
                var next = node.Next;
                if (node.Value.UtteranceId == uid)
                {
                    int length = node.Value.Payload?.Length ?? 0;
                    chunks += (length + ChunkBytes40ms - 1) / ChunkBytes40ms;
                    Remove(node);
                }
                node = next;
            }
            return (before - _bytes, chunks);
        }

        public string[] RemoveExpiredUtterances(double nowSeconds, double maxAgeSeconds)
        {
            if (!double.IsFinite(nowSeconds) || !double.IsFinite(maxAgeSeconds) || maxAgeSeconds <= 0.0 || _pending.Count == 0)
                return [];
            List<string>? expired = null;
            HashSet<string>? seen = null;
            for (var node = _pending.First; node is not null; node = node.Next)
            {
                var cmd = node.Value;
                if (cmd.CreatedAt <= 0.0 || string.IsNullOrEmpty(cmd.UtteranceId))
                    continue;
                if (nowSeconds - cmd.CreatedAt > maxAgeSeconds && (seen ??= new(StringComparer.Ordinal)).Add(cmd.UtteranceId))
                    (expired ??= []).Add(cmd.UtteranceId);
            }
            if (expired is null)
                return [];
            foreach (string uid in expired)
                RemoveUtterance(uid);
            return [.. expired];
        }

        public (int TotalBytes, double? OldestEnqueuedAt) GetBufferedAudioSnapshot()
        {
            int totalBytes = 0;
            double? oldest = null;
            for (var node = _pending.First; node is not null; node = node.Next)
            {
                var cmd = node.Value;
                if (cmd.Payload is not { Length: > 0 } payload)
                    continue;
                totalBytes += payload.Length;
                double? ts = cmd.EnqueuedAt ?? (cmd.CreatedAt > 0.0 ? cmd.CreatedAt : null);
                if (ts.HasValue && (!oldest.HasValue || ts.Value < oldest.Value))
                    oldest = ts.Value;
            }
            return (totalBytes, oldest);
        }

        public string[] Drain()
        {
            var ids = _pending.Select(c => c.UtteranceId).Distinct(StringComparer.Ordinal).ToArray();
            _pending.Clear();
            _bytes = 0;
            if (!Starting)
                _byteLimit = PendingAudioLimit;
            return ids;
        }

        private void Remove(LinkedListNode<OutboundCommand> node)
        {
            int removed = node.Value.Payload?.Length ?? 0;
            _bytes -= removed;
            if (!Starting)
                _byteLimit = Math.Max(PendingAudioLimit, _byteLimit - removed);
            _pending.Remove(node);
        }

        public async IAsyncEnumerable<OutboundCommand> ReadAllAsync([EnumeratorCancellation] CancellationToken ct)
        {
            await foreach (byte _ in _wake.Reader.ReadAllAsync(ct).ConfigureAwait(false))
            {
                while (true)
                {
                    OutboundCommand command;
                    LinkedListNode<OutboundCommand>? sending = null;
                    lock (stateLock)
                    {
                        if (PendingClear is { } clear)
                        {
                            command = new OutboundCommand(OutboundCommandKind.ClearBuffer, string.Empty, null, Clear: clear);
                        }
                        else if (_pending.First is { } first)
                        {
                            command = first.Value;
                            // Keep the pre-roll charged to its UID while the handshake or write is in flight.
                            if (command.Payload is not null)
                                sending = first;
                            else
                                Remove(first);
                        }
                        else
                            break;
                    }

                    yield return command;

                    lock (stateLock)
                    {
                        if (sending?.List is not null)
                            Remove(sending);
                    }
                }
            }
        }
    }

    private void EnqueueAudio(VoiceOutbox outbox, OutboundCommand command, int captureEpoch)
    {
        List<(string Uid, SpeechDiscardReason Reason)>? discards = null;
        List<(string Uid, int Bytes, int Chunks)>? evictions = null;
        lock (_stateLock)
        {
            if (captureEpoch != _muteEpoch || Muted || Volatile.Read(ref _stopped) != 0 ||
                _currentAudioUtteranceId != command.UtteranceId)
                return;
            outbox.Enqueue(command);
            if (command.Kind == OutboundCommandKind.CommitUtterance)
                _currentAudioUtteranceId = null;
            while (outbox.OldestOverBudget is { } evicted)
            {
                var dropped = outbox.RemoveUtterance(evicted);
                (evictions ??= []).Add((evicted, dropped.Bytes, dropped.Chunks));
                RetireUploadLocked(outbox, evicted, SpeechDiscardReason.Disconnected, ref discards);
            }
        }
        if (evictions is null)
            return;
        foreach (var dropped in evictions)
        {
            _telemetry.RecordEvent("voice.asr_pending_utterance_evicted", 0, new Dictionary<string, object?>
            {
                ["utterance_id"] = dropped.Uid, ["dropped_bytes"] = dropped.Bytes, ["dropped_chunks"] = dropped.Chunks
            });
        }
        EmitDiscards(discards);
    }

    private void RetireUploadLocked(VoiceOutbox outbox, string uid, SpeechDiscardReason reason,
        ref List<(string Uid, SpeechDiscardReason Reason)>? discards)
    {
        if (_currentAudioUtteranceId == uid)
        {
            _currentAudioUtteranceId = null;
            _localAudioLoopSpeaking = false;
            _localAudioLoopTrailingSilenceMs = 0;
            _localAudioLoopUtteranceMetrics = null;
            _activeShadow.Reset();
        }
        if (_activeStreamingUtterance is { } active && active.UtteranceId == uid)
        {
            outbox.RequireClear(active.SocketGeneration);
            active.Cancelled = true;
            active.Finalized = true;
            active.CompletedTcs.TrySetResult();
            if (active.ItemId is { } item && _byItemId.Remove(item))
                _completedItemIds.Add(item);
            _activeStreamingUtterance = null;
        }
        QueueDiscardLocked(ref discards, uid, reason);
    }

    private void DiscardExpiredLocked(VoiceOutbox outbox, double nowSeconds, double maxAgeSeconds,
        ref List<(string Uid, SpeechDiscardReason Reason)>? discards)
    {
        foreach (string uid in outbox.RemoveExpiredUtterances(nowSeconds, maxAgeSeconds))
            RetireUploadLocked(outbox, uid, SpeechDiscardReason.Disconnected, ref discards);
    }

    private void DiscardUnsentLocked(VoiceOutbox outbox, SpeechDiscardReason reason,
        ref List<(string Uid, SpeechDiscardReason Reason)>? discards)
    {
        foreach (string uid in outbox.Drain())
            RetireUploadLocked(outbox, uid, reason, ref discards);
        if (_currentAudioUtteranceId is { } capturing)
            RetireUploadLocked(outbox, capturing, reason, ref discards);
        if (_activeStreamingUtterance is { } sending)
            RetireUploadLocked(outbox, sending.UtteranceId, reason, ref discards);
    }

    private async Task<bool> AppendOwnedAudioAsync(IVoiceSocketAdapter socket, long generation,
        string uid, byte[] payload, CancellationToken ct)
    {
        UtteranceContext? owner;
        Task write;
        lock (_stateLock)
        {
            owner = _activeStreamingUtterance;
            if (owner is null || owner.UtteranceId != uid || owner.SocketGeneration != generation ||
                generation != _socketGeneration || !ReferenceEquals(socket, _socket) || Muted)
                return false;
            write = SendAudioAppendAsync(socket, payload, ct);
        }
        await write.ConfigureAwait(false);
        lock (_stateLock)
        {
            if (_activeStreamingUtterance != owner || generation != _socketGeneration || !ReferenceEquals(socket, _socket))
                return false;
            owner.AppendedBytes += payload.Length;
            return true;
        }
    }

    // Surface even a synchronous adapter failure through the same rollback path after leaving _stateLock.
    private static async Task WriteLiveCommitAsync(IVoiceSocketAdapter socket, CancellationToken ct) =>
        await socket.SendTextAsync("""{"type":"input_audio_buffer.commit"}""", ct).ConfigureAwait(false);

    private async Task ClearResidualAudioAsync(VoiceOutbox outbox, ResidualClear clear, CancellationToken ct)
    {
        IVoiceSocketAdapter? socket = null;
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(TimeSpan.FromSeconds(3));
            Task write;
            lock (_stateLock)
            {
                socket = clear.Generation == _socketGeneration ? GetOpenSocketLocked() : null;
                if (socket is null || outbox.PendingClear != clear)
                    return;
                clear.Sent = true;
                write = socket.SendTextAsync("""{"type":"input_audio_buffer.clear"}""", deadline.Token);
            }
            await write.ConfigureAwait(false);
            await clear.Acknowledged.Task.WaitAsync(deadline.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is WebSocketException or IOException or InvalidOperationException or OperationCanceledException)
        {
            if (ct.IsCancellationRequested || Volatile.Read(ref _stopped) != 0 || socket is null)
                return;
            _telemetry.RecordEvent("voice.asr_residual_clear_failed", 0, new Dictionary<string, object?>
            {
                ["socket_generation"] = clear.Generation, ["error"] = ex.GetType().Name
            });
            await HandleSocketClosedAsync(socket, clear.Generation, isError: true).ConfigureAwait(false);
        }
        finally
        {
            lock (_stateLock)
                if (outbox.PendingClear == clear)
                    outbox.FinishClear();
        }
    }
}
