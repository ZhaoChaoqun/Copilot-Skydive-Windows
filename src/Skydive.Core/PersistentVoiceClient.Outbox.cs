using System.Net.WebSockets;
using System.Runtime.CompilerServices;
using System.Threading.Channels;

namespace Skydive.Core;

public sealed partial class PersistentVoiceClient
{
    private const int PendingAudioLimit = 120 * ChunkBytes40ms;
    private const int MinimumCommitBytes = SampleRate * sizeof(short) / 10;

    // One reader, one capture producer. Only the wake-up is coalescible, never audio or control records.
    // All queue mutations share _stateLock with mute, connection ownership and the commit ledger.
    private sealed class VoiceOutbox(object stateLock)
    {
        private readonly Channel<byte> _wake = Channel.CreateBounded<byte>(new BoundedChannelOptions(1)
        {
            SingleReader = true,
            FullMode = BoundedChannelFullMode.DropWrite
        });
        private readonly LinkedList<OutboundCommand> _pending = new();
        private int _bytes;
        private long? _clearGeneration;

        public bool HasWork => _pending.Count != 0 || _clearGeneration.HasValue;
        public bool OwnsStart(string uid) =>
            _pending.First?.Value is { Kind: OutboundCommandKind.StartUtterance } first && first.UtteranceId == uid;

        public void Complete() => _wake.Writer.TryComplete();

        public void RequireClear(long generation)
        {
            _clearGeneration = generation;
            _wake.Writer.TryWrite(0);
        }

        public string? OldestOverBudget => _bytes > PendingAudioLimit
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

        public string[] Drain()
        {
            var ids = _pending.Select(c => c.UtteranceId).Distinct(StringComparer.Ordinal).ToArray();
            _pending.Clear();
            _bytes = 0;
            return ids;
        }

        private void Remove(LinkedListNode<OutboundCommand> node)
        {
            _bytes -= node.Value.Payload?.Length ?? 0;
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
                        if (_clearGeneration is { } generation)
                        {
                            _clearGeneration = null;
                            command = new OutboundCommand(OutboundCommandKind.ClearBuffer, string.Empty, null, ClearGeneration: generation);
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
        lock (_stateLock)
        {
            owner = _activeStreamingUtterance;
            if (owner is null || owner.UtteranceId != uid || owner.SocketGeneration != generation ||
                generation != _socketGeneration || !ReferenceEquals(socket, _socket) || Muted)
                return false;
        }
        await SendAudioAppendAsync(socket, payload, ct).ConfigureAwait(false);
        lock (_stateLock)
        {
            if (_activeStreamingUtterance != owner || generation != _socketGeneration || !ReferenceEquals(socket, _socket))
                return false;
            owner.AppendedBytes += payload.Length;
            return true;
        }
    }

    private async Task ClearResidualAudioAsync(long generation, CancellationToken ct)
    {
        IVoiceSocketAdapter? socket;
        lock (_stateLock)
            socket = generation == _socketGeneration ? GetOpenSocketLocked() : null;
        if (socket is null)
            return;
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(HandshakeTimeout);
            await socket.SendTextAsync("""{"type":"input_audio_buffer.clear"}""", deadline.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is WebSocketException or IOException or ObjectDisposedException or OperationCanceledException)
        {
            if (ct.IsCancellationRequested || Volatile.Read(ref _stopped) != 0)
                return;
            _telemetry.RecordEvent("voice.asr_residual_clear_failed", 0, new Dictionary<string, object?>
            {
                ["socket_generation"] = generation, ["error"] = ex.GetType().Name
            });
            await HandleSocketClosedAsync(socket, generation, isError: true).ConfigureAwait(false);
        }
    }
}
