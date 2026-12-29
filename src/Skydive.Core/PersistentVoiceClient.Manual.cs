namespace Skydive.Core;

public sealed partial class PersistentVoiceClient
{
    private byte[]? _manualPrefix;
    private int _manualPrefixBytes;
    private bool _manualAudioSent;
    private bool _manualClipOpen;
    private bool _manualAtCapacity;
    private bool _discardManualTail;
    private (ulong Generation, bool Sent, bool Acknowledged) _manualUpdate;
    private ManualSetupQueue? _manualSetup;
    private (int Thread, ManualBatch? Batch) _manualSender;

    // One write or one setup phrase. Settle receipts and cancel deadlines at
    // ingress; only subscriber notifications may wait for the sender to return.
    private sealed class ManualBatch(ulong epoch, TaskCompletionSource gate)
    {
        public ulong Epoch { get; } = epoch;
        public TaskCompletionSource Gate { get; } = gate;
        public Action? AfterSend;
        public List<(Action Notify, string? TerminalUid)>? Notifications;

        public void Defer(Action notify, string? terminalUid = null) => (Notifications ??= []).Add((notify, terminalUid));
    }

    private void FinishManualBatch(ManualBatch batch, ulong generation, bool sent)
    {
        batch.Gate.TrySetResult();
        if (sent)
            batch.AfterSend?.Invoke();
        if (batch.Notifications is null) return;
        foreach (var (notify, terminalUid) in batch.Notifications)
        {
            if (sent && ActiveConnectionGeneration == generation && Volatile.Read(ref _stopped) == 0)
                notify();
            // Ingress already retired this slot, so disconnect cleanup cannot discard it.
            else if (terminalUid is not null && Volatile.Read(ref _disposed) == 0)
                SpeechDiscarded?.Invoke(terminalUid, Volatile.Read(ref _stopped) == 0
                    ? SpeechDiscardReason.Disconnected : SpeechDiscardReason.Cleared);
        }
    }

    private async Task SendDirectControlAsync(string json, CancellationToken ct, ulong generation, TaskCompletionSource gate)
    {
        var batch = _turnDetectionMode == AzureTurnDetectionMode.ManualCommit ? new ManualBatch(0, gate) : null;
        bool sent = false;
        try
        {
            await SendRawJsonDirectAsync(json, ct, generation, batch).ConfigureAwait(false);
            sent = true;
        }
        finally
        {
            if (batch is not null)
                FinishManualBatch(batch, generation, sent);
        }
    }

    // Connecting callers may reuse their arrays before session.updated. Evict complete
    // phrases, or discard an oversized open phrase through its next commit (null).
    private sealed class ManualSetupQueue
    {
        private readonly Queue<byte[]?> _packets = new();
        private int _bytes;
        private bool _open;
        public bool Discarding { get; private set; }
        public bool IsEmpty => _packets.Count == 0;

        public List<byte[]?> TakePhrase()
        {
            var phrase = new List<byte[]?>();
            while (_packets.TryDequeue(out var packet))
            {
                phrase.Add(packet);
                if (packet is null) break;
                _bytes -= packet.Length;
            }
            return phrase;
        }

        public long Enqueue(byte[]? pcm)
        {
            if (pcm is null)
            {
                if (_open)
                    _packets.Enqueue(null);
                _open = Discarding = false;
                return 0;
            }
            if (Discarding)
                return 0;

            long dropped = 0;
            while (pcm.Length > PendingAudioLimit - _bytes)
            {
                byte[]? prior;
                do
                {
                    if (!_packets.TryDequeue(out prior))
                    {
                        Discarding = true;
                        _open = false;
                        return dropped + pcm.Length;
                    }
                    if (prior is not null)
                    {
                        _bytes -= prior.Length;
                        dropped += prior.Length;
                    }
                } while (prior is not null);
            }
            _packets.Enqueue(pcm.ToArray());
            _bytes += pcm.Length;
            _open = true;
            return dropped;
        }
    }

    private void ResetManualAudioLocked(bool recovering = false)
    {
        ResetManualClipLocked();
        // The next PCM during automatic recovery is still part of the interrupted
        // clip, even when its first write was queued behind another commit.
        _discardManualTail = recovering && (_manualClipOpen || _discardManualTail);
        _manualClipOpen = false;
        _manualSetup = null;
    }

    private void ResetManualClipLocked()
    {
        if (_manualPrefix is not null)
            Array.Clear(_manualPrefix, 0, _manualPrefixBytes);
        _manualPrefixBytes = 0;
        _manualAudioSent = false;
        _manualAtCapacity = false;
    }

    private byte[]? StageManualAudioLocked(byte[] pcm)
    {
        if (_manualAudioSent)
            return pcm;
        if (pcm.Length < MinimumCommitBytes - _manualPrefixBytes)
        {
            _manualPrefix ??= new byte[MinimumCommitBytes];
            pcm.CopyTo(_manualPrefix, _manualPrefixBytes);
            _manualPrefixBytes += pcm.Length;
            return null;
        }
        if (_manualPrefixBytes == 0)
            return pcm;

        var combined = new byte[checked(_manualPrefixBytes + pcm.Length)];
        _manualPrefix.AsSpan(0, _manualPrefixBytes).CopyTo(combined);
        pcm.CopyTo(combined, _manualPrefixBytes);
        ResetManualClipLocked();
        return combined;
    }

    private bool IsDirectManualLocked => _turnDetectionMode == AzureTurnDetectionMode.ManualCommit &&
        _activeOutbox is null && _connectionGeneration != 0;

    private async Task SendManualSessionUpdateAsync(ulong generation, bool recovery, CancellationToken ct)
    {
        (Task Previous, TaskCompletionSource Gate) slot;
        lock (_stateLock)
        {
            if (_activeConnectionGeneration != generation || Volatile.Read(ref _stopped) != 0)
                return;
            slot = ReserveDirectSendSlotLocked();
        }
        try
        {
            await slot.Previous.ConfigureAwait(false);
            lock (_stateLock)
            {
                if (_activeConnectionGeneration != generation || Volatile.Read(ref _stopped) != 0)
                    return;
                _manualUpdate = (generation, false, false);
            }
            await SendDirectControlAsync(BuildSessionUpdateJson(), ct, generation, slot.Gate).ConfigureAwait(false);
        }
        catch (Exception ex) when (recovery && (IsDirectTransportFailure(ex) || ex is InvalidOperationException or TimeoutException))
        {
            ReportManualFailure(generation, "manual_reconnect_failed", "语音重连失败，请重新连接。", ex);
            return;
        }
        finally
        {
            slot.Gate.TrySetResult();
        }
        ObserveManualUpdate(generation, sent: true);
    }

    // A direct sender can synchronously deliver session.updated and still fail the write.
    // Ready handlers may send PCM, so publish only after the reply AND release of the write slot.
    private void ObserveManualUpdate(ulong? generation, bool sent)
    {
        ulong current;
        lock (_stateLock)
        {
            if (_activeConnectionGeneration is not { } active || IsEventGenerationStaleLocked(generation) ||
                _manualUpdate.Generation != active || (_manualUpdate.Sent && _manualUpdate.Acknowledged))
                return;
            if (sent)
                _manualUpdate.Sent = true;
            else
                _manualUpdate.Acknowledged = true;
            if (!_manualUpdate.Sent || !_manualUpdate.Acknowledged)
                return;
            current = active;
        }
        PublishSessionReady(current);
    }

    private Task SendManualAudioAsync(byte[]? pcm, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        (Task Previous, TaskCompletionSource Gate)? slot = null;
        long dropped = 0;
        ulong generation, epoch;
        lock (_stateLock)
        {
            if (Muted || Volatile.Read(ref _stopped) != 0)
                return Task.CompletedTask;
            if (_discardManualTail)
            {
                if (pcm is null)
                    _discardManualTail = _manualClipOpen = false;
                return Task.CompletedTask;
            }
            if (_activeOutbox is not null || _activeConnectionGeneration is not { } active ||
                ConnectionState is not (VoiceConnectionState.Connecting or VoiceConnectionState.Ready) ||
                (_outboundSenderOverride is null && GetOpenSocketLocked() is null))
                throw new InvalidOperationException("Manual audio requires a direct transcription connection.");
            generation = active;
            epoch = _audioBufferClearEpoch;
            _manualClipOpen = pcm is not null;
            if (ConnectionState == VoiceConnectionState.Connecting || _manualUpdate.Generation != active || _manualSetup is not null)
                dropped = (_manualSetup ??= new()).Enqueue(pcm);
            else
                slot = ReserveDirectSendSlotLocked();
        }
        if (dropped != 0)
            _telemetry.RecordEvent("voice.asr_pending_utterance_evicted", 0,
                new Dictionary<string, object?> { ["dropped_bytes"] = dropped, ["commit_reason"] = "manual" });
        return slot is { } send ? SendManualBatchAsync(send, generation, epoch, pcm, ct) : Task.CompletedTask;
    }

    private async Task FlushManualSetupAsync(ulong generation)
    {
        // Reserve only the next whole phrase. Its deadline must run even if the
        // following append blocks. New arrivals queue behind any remaining phrases.
        while (true)
        {
            (Task Previous, TaskCompletionSource Gate) slot;
            List<byte[]?> phrase;
            ulong epoch;
            lock (_stateLock)
            {
                if (_manualSetup is not { } pending || _activeConnectionGeneration != generation ||
                    ConnectionState != VoiceConnectionState.Ready)
                    return;
                phrase = pending.TakePhrase();
                if (pending.IsEmpty)
                {
                    _manualSetup = null;
                    _discardManualTail = pending.Discarding;
                }
                if (phrase.Count == 0) return;
                epoch = _audioBufferClearEpoch;
                slot = ReserveDirectSendSlotLocked();
            }
            await SendManualBatchAsync(slot, generation, epoch, null, CancellationToken.None, phrase).ConfigureAwait(false);
        }
    }

    private async Task SendManualBatchAsync((Task Previous, TaskCompletionSource Gate) slot,
        ulong generation, ulong epoch, byte[]? pcm, CancellationToken ct, List<byte[]?>? pending = null)
    {
        var batch = new ManualBatch(epoch, slot.Gate);
        bool sent = false;
        try
        {
            await slot.Previous.ConfigureAwait(false);
            if (ct.IsCancellationRequested)
            {
                IsolateManualSender(generation, slot.Gate, epoch);
                ct.ThrowIfCancellationRequested();
            }
            if (pending is null)
                await WriteAsync(pcm).ConfigureAwait(false);
            else
                foreach (var packet in pending)
                    await WriteAsync(packet).ConfigureAwait(false);
            sent = true;
        }
        catch (Exception ex) when (pending is not null && (IsDirectTransportFailure(ex) || ex is InvalidOperationException or TimeoutException))
        {
            ReportManualFailure(generation, "manual_flush_failed", "语音连接中断，待提交的音频已丢弃。", ex);
            return;
        }
        finally
        {
            FinishManualBatch(batch, generation, sent);
        }

        bool OwnsBufferLocked() => _activeConnectionGeneration == generation && _audioBufferClearEpoch == epoch &&
            !Muted && Volatile.Read(ref _stopped) == 0;

        // Only a successful qualifying write earns a commit. Short clips stay entirely local.
        async Task WriteAsync(byte[]? packet)
        {
            double now = _nowProvider();
            if (packet is not null)
            {
                byte[]? payload;
                (string Text, string? ItemId, SpeechUtteranceMetrics? Metrics)? stable = null;
                lock (_stateLock)
                {
                    if (!OwnsBufferLocked())
                        return;
                    // There is only one manual writer. Refuse the entire next clip locally
                    // before its first append rather than evicting an unacknowledged commit.
                    if (_manualAtCapacity || (!_manualAudioSent && _pendingCommitSlots.Count >= MaxTrackedCommittedItemIds))
                    {
                        _manualAtCapacity = true;
                        return;
                    }
                    CancelDirectDormancyTimerLocked();
                    double startRms = _hybridVad?.Configuration.EffectiveStartRms ?? HybridVadConfiguration.Default.EffectiveStartRms;
                    if (HybridVoiceActivityDetector.ComputeEnergy(packet).Rms >= startRms)
                        _activeShadow.RecordVoicedFrame(now);
                    else if (_activeShadow.LastVoicedFrameAt.HasValue &&
                             _activeShadow.CheckPartialStability(now, _activeShadow.WallSilenceMs(now)) is { } text)
                        stable = TryBuildStablePartialEmissionLocked(text, _activeShadow.LatestItemId);
                    payload = StageManualAudioLocked(packet);
                }
                if (payload is null)
                    return;
                await SendAudioAppendDirectAsync(payload, ct, generation, batch).ConfigureAwait(false);
                lock (_stateLock)
                {
                    if (!OwnsBufferLocked())
                        return;
                    _manualAudioSent = true;
                }
                if (stable is { } st)
                    batch.AfterSend += () =>
                    {
                        lock (_stateLock)
                            if (!OwnsBufferLocked()) return;
                        StablePartialReceived?.Invoke(st.Text, st.ItemId, st.Metrics);
                    };
                return;
            }

            int buffered;
            bool qualified, atCapacity;
            PartialASRShadowSnapshot snapshot;
            string? itemId;
            lock (_stateLock)
            {
                if (!OwnsBufferLocked())
                    return;
                qualified = _manualAudioSent;
                atCapacity = _manualAtCapacity;
                buffered = _manualPrefixBytes;
                ResetManualClipLocked();
                _activeShadow.CheckPartialStability(now, _activeShadow.WallSilenceMs(now));
                itemId = _activeShadow.LatestItemId;
                snapshot = _activeShadow.MakePreCommitSnapshotAndReset();
                ResetDirectDormancyTimerLocked();
            }
            if (atCapacity)
            {
                _telemetry.RecordEvent("voice.asr_manual_commit_limit", 0,
                    new Dictionary<string, object?> { ["max_pending"] = MaxTrackedCommittedItemIds });
                batch.AfterSend += () => TranscriptionErrorReceived?.Invoke(
                    "manual_commit_limit", "等待识别结果的语音过多，本段未上传。", null);
                return;
            }
            if (!qualified)
            {
                _telemetry.RecordEvent("voice.asr_pending_commit_dropped_empty", 0, new Dictionary<string, object?>
                {
                    ["buffered_bytes"] = buffered, ["min_commit_bytes"] = MinimumCommitBytes, ["commit_reason"] = "manual"
                });
                return;
            }
            await SendCommitDirectAsync(null, snapshot, null, null, itemId, ct, generation, manual: batch)
                .ConfigureAwait(false);
        }
    }

    private void ReportManualFailure(ulong generation, string code, string message, Exception error)
    {
        lock (_stateLock)
            if (_connectionGeneration != generation || Volatile.Read(ref _stopped) != 0) return;
        _telemetry.RecordEvent($"voice.asr_{code}", 0, new Dictionary<string, object?> { ["error"] = error.GetType().Name });
        TranscriptionErrorReceived?.Invoke(code, message, null);
    }

    private void IsolateManualSender(ulong generation, TaskCompletionSource sendGate, ulong? epoch = null)
    {
        List<CancellationTokenSource>? cancels = null;
        List<(string Uid, SpeechDiscardReason Reason)>? discards = null;
        lock (_stateLock)
        {
            if (_activeConnectionGeneration != generation || (epoch.HasValue && epoch != _audioBufferClearEpoch))
                return;
            _activeConnectionGeneration = null;
            FailInFlightUtterancesLocked(ref cancels, ref discards, SpeechDiscardReason.Disconnected);
        }
        // First invalidate queued writes, then release their predecessor before any reconnect callback.
        sendGate.TrySetResult();
        CancelAllCts(cancels);
        SetConnectionState(VoiceConnectionState.Disconnected, expectedConnection: generation);
        EmitDiscards(discards);
    }
}
