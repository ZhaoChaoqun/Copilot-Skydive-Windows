using System.Net;
using System.Net.Http.Headers;
using System.Net.ServerSentEvents;
using System.Text;
using System.Text.Json;

namespace Skydive.Core;

public sealed record TerraClientOptions(
    bool EnableChaining = true,
    string Model = AzureConnection.ChatModel,
    int MaxOutputTokens = 4096,
    int ImageHighWatermark = TerraConversationWindow.DefaultImageWatermarkThreshold,
    int ImageTargetAfterPrune = TerraConversationWindow.DefaultImageWatermarkRetainCount,
    int ImageEmergencyTarget = TerraConversationWindow.ImageLimitRecoveryRetainCount,
    TimeSpan? RequestTimeout = null,
    string? DefaultReasoningEffort = null,
    int ItemHighWatermark = 160,
    int ItemTargetAfterPrune = 80,
    int? MaxRetainedScreenshots = null,
    TerraImageDetail ImageDetail = TerraImageDetail.Auto)
{
    public const string ImageWatermarkThresholdEnvVar = "SKYDIVE_TERRA_IMAGE_WATERMARK_THRESHOLD";
    public const string ImageWatermarkRetainEnvVar = "SKYDIVE_TERRA_IMAGE_WATERMARK_RETAIN";

    /// <summary>
    /// Resolves <see cref="TerraClientOptions"/> applying `SKYDIVE_TERRA_IMAGE_WATERMARK_THRESHOLD` (default 24),
    /// `SKYDIVE_TERRA_IMAGE_WATERMARK_RETAIN` (default 8, clamped strictly below threshold, PR #24), and
    /// `SKYDIVE_IMAGE_DETAIL` (`auto`|`low`|`high`, default `auto`, PR #33).
    /// </summary>
    public static TerraClientOptions FromEnvironment(
        Func<string, string?>? envReader = null,
        bool enableChaining = true,
        string model = AzureConnection.ChatModel,
        int maxOutputTokens = 4096,
        TimeSpan? requestTimeout = null,
        string? defaultReasoningEffort = null,
        int? maxRetainedScreenshots = null)
    {
        envReader ??= Environment.GetEnvironmentVariable;
        int threshold = ResolveWatermarkThreshold(envReader(ImageWatermarkThresholdEnvVar));
        int retain = ResolveWatermarkRetainCount(envReader(ImageWatermarkRetainEnvVar), threshold);
        TerraImageDetail imageDetail = SkydiveEnvConfig.ResolveImageDetail(envReader);
        return new TerraClientOptions(
            EnableChaining: enableChaining,
            Model: model,
            MaxOutputTokens: maxOutputTokens,
            ImageHighWatermark: threshold,
            ImageTargetAfterPrune: retain,
            ImageEmergencyTarget: TerraConversationWindow.ImageLimitRecoveryRetainCount,
            RequestTimeout: requestTimeout,
            DefaultReasoningEffort: defaultReasoningEffort,
            MaxRetainedScreenshots: maxRetainedScreenshots,
            ImageDetail: imageDetail);
    }

    public static int ResolveWatermarkThreshold(string? raw)
    {
        if (!string.IsNullOrWhiteSpace(raw) &&
            int.TryParse(raw.Trim(), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int v) &&
            v >= 2)
        {
            return TerraConversationWindow.ClampWatermarkThreshold(v);
        }
        return TerraConversationWindow.DefaultImageWatermarkThreshold;
    }

    public static int ResolveWatermarkRetainCount(string? raw, int threshold)
    {
        int requested;
        if (!string.IsNullOrWhiteSpace(raw) &&
            int.TryParse(raw.Trim(), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int v) &&
            v >= TerraConversationWindow.MinRetainedScreenshots)
        {
            requested = v;
        }
        else
        {
            requested = TerraConversationWindow.DefaultImageWatermarkRetainCount;
        }
        return TerraConversationWindow.ClampWatermarkRetainCount(requested, threshold);
    }
}

public sealed record ConversationMessageSnapshot(
    string Role,
    IReadOnlyList<string> TextParts,
    int ImageCount,
    bool IsContinuation);

public sealed class TerraConversationWindow
{
    public const string PrunedImagePlaceholder = "[earlier image pruned]";
    public const int DefaultImageWatermarkThreshold = 24;
    public const int DefaultImageWatermarkRetainCount = 8;
    public const int ImageLimitRecoveryRetainCount = 12;
    public const int MinRetainedScreenshots = 1;
    public const int MaxAllowedRetainedScreenshots = 64;

    public static int ClampScreenshotLimit(int value) =>
        Math.Clamp(value, MinRetainedScreenshots, MaxAllowedRetainedScreenshots);

    public static int ClampWatermarkThreshold(int value) =>
        Math.Clamp(value, 2, MaxAllowedRetainedScreenshots);

    public static int ClampWatermarkRetainCount(int value, int threshold)
    {
        int clampedThreshold = ClampWatermarkThreshold(threshold);
        return Math.Clamp(value, MinRetainedScreenshots, clampedThreshold - 1);
    }

    private abstract record ContentPart;
    private sealed record TextPart(string Text) : ContentPart;
    private sealed record ImagePart(byte[] Jpeg, int Width, int Height, TerraImageDetail Detail = TerraImageDetail.Auto) : ContentPart;

    public readonly record struct TurnRollbackStats(
        bool RolledBack,
        int RemovedItems,
        int RemovedImages,
        int RetainedItems,
        bool PreservedChain);

    private sealed class MessageItem(string role, List<ContentPart> parts, bool isContinuation)
    {
        public string Role { get; } = role;
        public List<ContentPart> Parts { get; } = parts;
        public bool IsContinuation { get; } = isContinuation;
    }

    private readonly record struct PrunedImageBackup(int ItemIndex, int PartIndex, ImagePart OriginalImage);

    private sealed class PendingTurnCheckpoint(
        int startIndex,
        string? previousResponseId,
        bool chainInvalidated,
        int prunedItemCountBefore,
        int prunedScreenshotCountBefore)
    {
        public int StartIndex { get; } = startIndex;
        public string? PreviousResponseId { get; } = previousResponseId;
        public bool ChainInvalidated { get; } = chainInvalidated;
        public int PrunedItemCountBefore { get; } = prunedItemCountBefore;
        public int PrunedScreenshotCountBefore { get; } = prunedScreenshotCountBefore;
        public List<MessageItem>? ItemsSnapshotBeforeItemPrune { get; set; }
        public List<PrunedImageBackup> PrunedBackups { get; } = [];
    }

    private readonly List<MessageItem> _items = [];
    private PendingTurnCheckpoint? _pendingTurn;

    public TerraConversationWindow(
        int highWatermark = DefaultImageWatermarkThreshold,
        int targetAfterPrune = DefaultImageWatermarkRetainCount,
        int itemHighWatermark = 160,
        int itemTargetAfterPrune = 80,
        int? maxRetainedScreenshots = null)
    {
        if (highWatermark < 1)
            throw new ArgumentOutOfRangeException(nameof(highWatermark), "High watermark must be >= 1.");
        if (targetAfterPrune < 0 || targetAfterPrune > highWatermark)
            throw new ArgumentOutOfRangeException(nameof(targetAfterPrune), "Target after prune must be between 0 and highWatermark.");

        if (highWatermark >= 2 && targetAfterPrune >= MinRetainedScreenshots)
        {
            int clampedThreshold = ClampWatermarkThreshold(highWatermark);
            HighWatermark = clampedThreshold;
            TargetAfterPrune = ClampWatermarkRetainCount(targetAfterPrune, clampedThreshold);
        }
        else
        {
            HighWatermark = highWatermark;
            TargetAfterPrune = targetAfterPrune;
        }
        MaxRetainedScreenshots = maxRetainedScreenshots.HasValue ? ClampScreenshotLimit(maxRetainedScreenshots.Value) : null;
        ItemHighWatermark = Math.Max(4, itemHighWatermark);
        ItemTargetAfterPrune = Math.Clamp(itemTargetAfterPrune, 1, ItemHighWatermark - 2);
    }

    public int HighWatermark { get; }
    public int TargetAfterPrune { get; }
    public int? MaxRetainedScreenshots { get; }
    public int ItemHighWatermark { get; }
    public int ItemTargetAfterPrune { get; }
    public int ItemCount => _items.Count;
    public int PrunedItemCount { get; private set; }
    public int PrunedScreenshotCount { get; private set; }
    public int LastPrunedScreenshotCount { get; private set; }
    public int ImageCount => CountImages();
    public string? PreviousResponseId { get; private set; }
    public bool ChainInvalidated { get; private set; }
    public bool HasPendingTurn => _pendingTurn is not null;

    public bool AppendUserTurn(
        string userText,
        IReadOnlyList<FrameAttachment>? images = null,
        bool isContinuation = false,
        TerraImageDetail imageDetail = TerraImageDetail.Auto)
    {
        var checkpoint = new PendingTurnCheckpoint(_items.Count, PreviousResponseId, ChainInvalidated, PrunedItemCount, PrunedScreenshotCount);
        LastPrunedScreenshotCount = 0;
        var parts = new List<ContentPart>();

        if (!string.IsNullOrEmpty(userText))
            parts.Add(new TextPart(userText));

        if (images is { Count: > 0 })
        {
            foreach (var img in images)
            {
                if (!string.IsNullOrWhiteSpace(img.Caption))
                    parts.Add(new TextPart(img.Caption));
                parts.Add(new ImagePart(img.Jpeg, img.Width, img.Height, imageDetail));
            }
        }

        if (parts.Count == 0)
            parts.Add(new TextPart(string.Empty));

        _items.Add(new MessageItem("user", parts, isContinuation));
        _pendingTurn = checkpoint;

        bool prunedItems = PruneExcessItemsIfNeededCore(checkpoint) > 0;
        bool prunedImages = PruneIfNeededCore(checkpoint);
        return prunedItems || prunedImages;
    }

    public void CommitAssistantTurn(string assistantText, string? responseId)
    {
        _items.Add(new MessageItem("assistant", [new TextPart(assistantText ?? string.Empty)], isContinuation: false));
        _pendingTurn = null;
        PreviousResponseId = string.IsNullOrWhiteSpace(responseId) ? null : responseId;
        ChainInvalidated = false;
    }

    public bool RollbackIncompleteTurn() => RollbackIncompleteTurnWithStats().RolledBack;

    /// <summary>
    /// Rolls back unsynced pending user+image items (and restores any items/images pruned during the aborted turn)
    /// while preserving <see cref="PreviousResponseId"/> so Azure Prompt Cache never busts and replacement turns
    /// prefill 1 image instead of 2 (aligned with macOS PR #33 Issue #28/#31).
    /// </summary>
    public TurnRollbackStats RollbackIncompleteTurnWithStats()
    {
        if (_pendingTurn is not { } checkpoint)
            return new TurnRollbackStats(false, 0, 0, _items.Count, !string.IsNullOrEmpty(PreviousResponseId));

        int removedItems;
        int removedImages = 0;

        if (checkpoint.ItemsSnapshotBeforeItemPrune is { } snapshot)
        {
            int pendingStart = Math.Min(checkpoint.StartIndex, _items.Count);
            removedItems = Math.Max(1, _items.Count - snapshot.Count);
            for (int i = Math.Max(0, _items.Count - 1); i >= 0; i--)
            {
                if (i >= _items.Count - 1)
                {
                    foreach (var p in _items[i].Parts)
                        if (p is ImagePart) removedImages++;
                }
            }
            _items.Clear();
            _items.AddRange(snapshot);
            PrunedItemCount = checkpoint.PrunedItemCountBefore;
        }
        else
        {
            removedItems = checkpoint.StartIndex < _items.Count ? _items.Count - checkpoint.StartIndex : 0;
            for (int i = checkpoint.StartIndex; i < _items.Count; i++)
            {
                foreach (var p in _items[i].Parts)
                    if (p is ImagePart) removedImages++;
            }
            if (checkpoint.StartIndex < _items.Count)
                _items.RemoveRange(checkpoint.StartIndex, _items.Count - checkpoint.StartIndex);

            for (int i = checkpoint.PrunedBackups.Count - 1; i >= 0; i--)
            {
                var backup = checkpoint.PrunedBackups[i];
                if (backup.ItemIndex < _items.Count && backup.PartIndex < _items[backup.ItemIndex].Parts.Count)
                    _items[backup.ItemIndex].Parts[backup.PartIndex] = backup.OriginalImage;
            }
        }

        PrunedScreenshotCount = checkpoint.PrunedScreenshotCountBefore;
        LastPrunedScreenshotCount = 0;
        PreviousResponseId = checkpoint.PreviousResponseId;
        ChainInvalidated = checkpoint.ChainInvalidated;
        _pendingTurn = null;
        return new TurnRollbackStats(
            RolledBack: true,
            RemovedItems: removedItems,
            RemovedImages: removedImages,
            RetainedItems: _items.Count,
            PreservedChain: !string.IsNullOrEmpty(PreviousResponseId) && !ChainInvalidated);
    }

    public int PruneExcessItemsInPlace(int? threshold = null, int? retainTailCount = null) =>
        PruneExcessItemsIfNeededCore(_pendingTurn, threshold, retainTailCount);

    public bool PruneIfNeeded() => PruneIfNeededCore(_pendingTurn);

    public int EmergencyPrune(int target = ImageLimitRecoveryRetainCount)
    {
        if (target < 0)
            throw new ArgumentOutOfRangeException(nameof(target), "Target image count cannot be negative.");

        int pruned = PruneOldestImagesTo(target, _pendingTurn);
        if (pruned > 0)
        {
            PrunedScreenshotCount += pruned;
            LastPrunedScreenshotCount = pruned;
        }
        InvalidateChain();
        return pruned;
    }

    public void InvalidateChain()
    {
        PreviousResponseId = null;
        ChainInvalidated = true;
    }

    public void Clear()
    {
        _items.Clear();
        _pendingTurn = null;
        PrunedItemCount = 0;
        PrunedScreenshotCount = 0;
        LastPrunedScreenshotCount = 0;
        PreviousResponseId = null;
        ChainInvalidated = false;
    }

    public IReadOnlyList<ConversationMessageSnapshot> GetMessages()
    {
        var snapshots = new List<ConversationMessageSnapshot>(_items.Count);
        foreach (var item in _items)
        {
            var texts = new List<string>();
            int images = 0;
            foreach (var part in item.Parts)
            {
                if (part is TextPart tp)
                    texts.Add(tp.Text);
                else if (part is ImagePart)
                    images++;
            }
            snapshots.Add(new ConversationMessageSnapshot(item.Role, texts, images, item.IsContinuation));
        }
        return snapshots;
    }

    internal List<object> BuildPayloadInput(bool deltaOnly)
    {
        int startIndex = deltaOnly && _pendingTurn is not null ? _pendingTurn.StartIndex : 0;
        var input = new List<object>(Math.Max(1, _items.Count - startIndex));

        for (int i = startIndex; i < _items.Count; i++)
        {
            var item = _items[i];
            if (item.Role == "assistant")
            {
                string text = string.Join("\n", item.Parts.OfType<TextPart>().Select(static p => p.Text));
                input.Add(new { role = "assistant", content = text });
                continue;
            }

            if (item.Parts.Count == 1 && item.Parts[0] is TextPart singleText)
            {
                input.Add(new { role = "user", content = singleText.Text });
                continue;
            }

            var content = new object[item.Parts.Count];
            for (int p = 0; p < item.Parts.Count; p++)
            {
                content[p] = item.Parts[p] switch
                {
                    TextPart tp => (object)new { type = "input_text", text = tp.Text },
                    ImagePart ip => new
                    {
                        type = "input_image",
                        image_url = "data:image/jpeg;base64," + Convert.ToBase64String(ip.Jpeg),
                        detail = ip.Detail.ToWireValue()
                    },
                    _ => throw new InvalidOperationException("Unsupported conversation content part.")
                };
            }
            input.Add(new { role = "user", content });
        }

        return input;
    }

    /// <summary>
    /// High-watermark batch pruning for conversation text items (160 -> [head, marker] + 80 tail) aligned with macOS 9d392ed:
    /// keeps unbounded sessions within context limits while keeping the prefix immutable between watermarks for Prompt Cache warmth.
    /// </summary>
    private int PruneExcessItemsIfNeededCore(PendingTurnCheckpoint? checkpoint, int? thresholdOverride = null, int? retainTailOverride = null)
    {
        int effectiveThreshold = Math.Max(4, thresholdOverride ?? ItemHighWatermark);
        int effectiveTail = Math.Clamp(retainTailOverride ?? ItemTargetAfterPrune, 1, effectiveThreshold - 2);
        if (_items.Count < effectiveThreshold)
            return 0;

        int droppedCount = _items.Count - 1 - effectiveTail;
        if (droppedCount <= 0)
            return 0;

        if (checkpoint is not null && checkpoint.ItemsSnapshotBeforeItemPrune is null)
        {
            // Snapshot items prior to the newly appended pending user turn for exact rollback on failure.
            var snapshot = new List<MessageItem>(checkpoint.StartIndex);
            for (int i = 0; i < checkpoint.StartIndex && i < _items.Count; i++)
                snapshot.Add(new MessageItem(_items[i].Role, [.. _items[i].Parts], _items[i].IsContinuation));
            checkpoint.ItemsSnapshotBeforeItemPrune = snapshot;
        }

        var head = _items[0];
        var tail = _items.GetRange(_items.Count - effectiveTail, effectiveTail);
        var summaryMarker = new MessageItem(
            "user",
            [new TextPart($"[earlier {droppedCount} conversation items archived to stay within context window]")],
            isContinuation: true);

        _items.Clear();
        _items.Add(head);
        _items.Add(summaryMarker);
        _items.AddRange(tail);
        PrunedItemCount += droppedCount;
        InvalidateChain();
        return droppedCount;
    }

    private bool PruneIfNeededCore(PendingTurnCheckpoint? checkpoint)
    {
        if (MaxRetainedScreenshots is { } slidingCap)
        {
            if (CountImages() <= slidingCap)
                return false;
            int slidingPruned = PruneOldestImagesTo(slidingCap, checkpoint);
            if (slidingPruned > 0)
            {
                PrunedScreenshotCount += slidingPruned;
                LastPrunedScreenshotCount = slidingPruned;
                InvalidateChain();
            }
            return slidingPruned > 0;
        }

        if (CountImages() < HighWatermark)
            return false;

        int pruned = PruneOldestImagesTo(TargetAfterPrune, checkpoint);
        if (pruned > 0)
        {
            PrunedScreenshotCount += pruned;
            LastPrunedScreenshotCount = pruned;
            InvalidateChain();
        }
        return pruned > 0;
    }

    private int PruneOldestImagesTo(int target, PendingTurnCheckpoint? checkpoint)
    {
        int current = CountImages();
        int toPrune = current - target;
        if (toPrune <= 0)
            return 0;

        int pruned = 0;
        for (int i = 0; i < _items.Count && pruned < toPrune; i++)
        {
            var parts = _items[i].Parts;
            for (int p = 0; p < parts.Count && pruned < toPrune; p++)
            {
                if (parts[p] is not ImagePart img)
                    continue;

                if (checkpoint is not null && i < checkpoint.StartIndex)
                    checkpoint.PrunedBackups.Add(new PrunedImageBackup(i, p, img));

                parts[p] = new TextPart(PrunedImagePlaceholder);
                pruned++;
            }
        }

        return pruned;
    }

    private int CountImages()
    {
        int count = 0;
        foreach (var item in _items)
        {
            foreach (var part in item.Parts)
            {
                if (part is ImagePart)
                    count++;
            }
        }
        return count;
    }
}

public sealed class TerraResponsesClient : IAgentModelClient, IDisposable
{
    private const int MaxOutputChars = 131_072;
    private const int MaxSseEvents = 25_000;
    private const int MaxSseEventChars = 1_048_576;
    private const int MaxImageBytes = 10_485_760;

    private readonly AzureConnection _connection;
    private readonly TerraClientOptions _options;
    private readonly ITelemetrySink _telemetry;
    private readonly HttpClient _client;
    private readonly TerraConversationWindow _window;
    private readonly object _turnGate = new();
    private readonly bool _managesSystemPrompt;
    private readonly string? _userCustomInstructions;
    private readonly Func<string?>? _memorySnapshotLoader;
    private string? _frozenMemorySnapshot;
    private string _currentInstructions;
    private CancellationTokenSource? _activeTurnCts;
    private int _syncedPictureWidth;
    private int _syncedPictureHeight;
    private double _syncedPointsPerPixel;
    private CursorSpeedPreset _syncedCursorSpeedPreset = CursorSpeedPreset.Balanced;
    private long _lastPreWarmUtcTicks;
    private int _preWarmInFlight;

    public TerraResponsesClient(
        AzureConnection connection,
        TerraClientOptions? options = null,
        ITelemetrySink? telemetry = null,
        VFSMemoryStore? vfsMemory = null,
        string? memorySnapshot = null,
        string? instructions = null,
        string? userCustomInstructions = null)
        : this(connection, AzureConnection.CreateHandler(), options, telemetry, vfsMemory, memorySnapshot, instructions, userCustomInstructions)
    {
    }

    internal TerraResponsesClient(
        AzureConnection connection,
        HttpMessageHandler handler,
        TerraClientOptions? options = null,
        ITelemetrySink? telemetry = null,
        VFSMemoryStore? vfsMemory = null,
        string? memorySnapshot = null,
        string? instructions = null,
        string? userCustomInstructions = null)
    {
        _connection = connection ?? throw new ArgumentNullException(nameof(connection));
        ArgumentNullException.ThrowIfNull(handler);
        _options = options ?? new TerraClientOptions();
        _telemetry = telemetry ?? NullTelemetrySink.Instance;
        _managesSystemPrompt = instructions is null;
        _userCustomInstructions = string.IsNullOrWhiteSpace(userCustomInstructions) ? null : userCustomInstructions.Trim();

        if (memorySnapshot is not null)
        {
            _frozenMemorySnapshot = NormalizeMemorySnapshot(memorySnapshot);
            _memorySnapshotLoader = vfsMemory is not null
                ? () => NormalizeMemorySnapshot(vfsMemory.ReadLongTermMemorySnapshotSync())
                : null;
        }
        else if (vfsMemory is not null)
        {
            _memorySnapshotLoader = () => NormalizeMemorySnapshot(vfsMemory.ReadLongTermMemorySnapshotSync());
            _frozenMemorySnapshot = _memorySnapshotLoader();
        }
        else
        {
            _frozenMemorySnapshot = null;
            _memorySnapshotLoader = null;
        }

        int defaultWidth = SkydiveEnvConfig.DefaultCaptureMaxWidth;
        int defaultHeight = (int)Math.Round(defaultWidth * 9.0 / 16.0);
        _currentInstructions = instructions ?? SkydiveWireProtocol.Default.BuildSystemPrompt(
            SkydiveWireProtocol.Default.SupportedToolNames,
            defaultWidth,
            defaultHeight,
            visibleOverlaysSummary: null,
            memorySnapshot: _frozenMemorySnapshot,
            userCustomInstructions: _userCustomInstructions);

        _window = new TerraConversationWindow(
            _options.ImageHighWatermark,
            _options.ImageTargetAfterPrune,
            _options.ItemHighWatermark,
            _options.ItemTargetAfterPrune,
            _options.MaxRetainedScreenshots);
        _client = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
    }

    public TerraClientOptions Options => _options;
    public TerraConversationWindow Window => _window;
    public int SyncedPictureWidth => _syncedPictureWidth;
    public int SyncedPictureHeight => _syncedPictureHeight;
    public double SyncedPointsPerPixel => _syncedPointsPerPixel;
    public string CurrentInstructions { get { lock (_turnGate) return _currentInstructions; } }
    public string? CurrentFrozenMemorySnapshot { get { lock (_turnGate) return _frozenMemorySnapshot; } }

    public void SetInstructions(string instructions)
    {
        lock (_turnGate)
            _currentInstructions = instructions ?? string.Empty;
    }

    public void Dispose()
    {
        CancelInFlightTurn();
        _client.Dispose();
    }

    public void ResetConversation() => ResetConversation(rotateCacheKey: false);

    public void ResetConversation(bool rotateCacheKey)
    {
        _ = rotateCacheKey;
        CancelInFlightTurn();
        lock (_turnGate)
        {
            _window.Clear();
            if (_managesSystemPrompt && _memorySnapshotLoader is not null)
            {
                string? refreshed = _memorySnapshotLoader();
                if (!string.Equals(refreshed, _frozenMemorySnapshot, StringComparison.Ordinal))
                {
                    _frozenMemorySnapshot = refreshed;
                    int width = _syncedPictureWidth > 0 ? _syncedPictureWidth : SkydiveEnvConfig.DefaultCaptureMaxWidth;
                    int height = _syncedPictureHeight > 0 ? _syncedPictureHeight : (int)Math.Round(width * 9.0 / 16.0);
                    _currentInstructions = SkydiveWireProtocol.Default.BuildSystemPrompt(
                        SkydiveWireProtocol.Default.SupportedToolNames,
                        width,
                        height,
                        visibleOverlaysSummary: null,
                        memorySnapshot: _frozenMemorySnapshot,
                        userCustomInstructions: _userCustomInstructions);
                }
            }
        }
    }

    public int? SyncPictureGeometry(
        int pictureWidth,
        int pictureHeight,
        double displayPointsPerPixel,
        CursorSpeedPreset cursorSpeedPreset)
    {
        lock (_turnGate)
        {
            _syncedPictureWidth = Math.Max(1, pictureWidth);
            _syncedPictureHeight = Math.Max(1, pictureHeight);
            _syncedPointsPerPixel = displayPointsPerPixel;
            _syncedCursorSpeedPreset = cursorSpeedPreset;
            if (_managesSystemPrompt)
            {
                _currentInstructions = SkydiveWireProtocol.Default.BuildSystemPrompt(
                    SkydiveWireProtocol.Default.SupportedToolNames,
                    _syncedPictureWidth,
                    _syncedPictureHeight,
                    visibleOverlaysSummary: null,
                    memorySnapshot: _frozenMemorySnapshot,
                    userCustomInstructions: _userCustomInstructions);
            }
            return _currentInstructions.Length;
        }
    }

    private static string? NormalizeMemorySnapshot(string? raw)
    {
        string trimmed = (raw ?? string.Empty).Trim();
        return trimmed.Length == 0 ? null : trimmed;
    }

    public void CancelInFlightTurn()
    {
        CancellationTokenSource? toCancel;
        lock (_turnGate)
        {
            toCancel = _activeTurnCts;
            _activeTurnCts = null;
        }
        if (toCancel is not null)
        {
            try { toCancel.Cancel(); } catch { }
        }
    }

    private void RollbackPendingTurnWithTelemetry()
    {
        TerraConversationWindow.TurnRollbackStats stats;
        lock (_turnGate)
            stats = _window.RollbackIncompleteTurnWithStats();

        if (stats.RolledBack)
        {
            _telemetry.RecordEvent("terra.aborted_turn_rollback", 0, new Dictionary<string, object?>
            {
                ["rolled_back_items"] = stats.RemovedItems,
                ["rolled_back_images"] = stats.RemovedImages,
                ["retained_items"] = stats.RetainedItems,
                ["preserved_chain"] = stats.PreservedChain
            });
        }
    }

    /// <summary>
    /// Deduplicated best-effort connection warm-up (aligned with macOS 2e5cfef):
    /// warms the Entra ID token cache and opens/pools the HTTPS + TLS + HTTP/2 socket to Azure Responses
    /// using a zero-token HEAD probe, at most once every 4 minutes. Never throws on transient errors.
    /// </summary>
    public async Task<bool> PreWarmConnectionAsync(CancellationToken ct = default)
    {
        long nowTicks = DateTimeOffset.UtcNow.Ticks;
        long lastTicks = Volatile.Read(ref _lastPreWarmUtcTicks);
        if (lastTicks > 0 && nowTicks - lastTicks < TimeSpan.FromMinutes(4).Ticks)
            return true;

        if (Interlocked.CompareExchange(ref _preWarmInFlight, 1, 0) != 0)
            return true;

        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(8));
            var auth = await _connection.AuthorizeAsync(timeout.Token).ConfigureAwait(false);
            using var probe = new HttpRequestMessage(HttpMethod.Head, AzureConnection.Responses);
            probe.Headers.Authorization = auth;
            using var resp = await _client.SendAsync(probe, HttpCompletionOption.ResponseHeadersRead, timeout.Token)
                .ConfigureAwait(false);
            Volatile.Write(ref _lastPreWarmUtcTicks, DateTimeOffset.UtcNow.Ticks);
            return true;
        }
        catch
        {
            return false;
        }
        finally
        {
            Interlocked.Exchange(ref _preWarmInFlight, 0);
        }
    }

    public async Task<ModelTurnOutcome> StreamTurnAsync(
        ModelTurnRequest request,
        Action<string> onTextDelta,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(onTextDelta);
        ct.ThrowIfCancellationRequested();

        if (string.IsNullOrWhiteSpace(request.UserText) && (request.Images is null || request.Images.Count == 0))
            throw new AssistantException("Model turn requires user text or at least one image attachment.");

        if (request.Images is { Count: > 0 })
        {
            foreach (var img in request.Images)
                ValidateAttachment(img);
        }

        string? reasoningEffort = NormalizeReasoningEffort(request.ReasoningEffort ?? _options.DefaultReasoningEffort);

        // PR #33 pre-append cancel & orphan rollback guard: cancel any lingering in-flight turn and roll back
        // any uncommitted pending user+image turn BEFORE appending the new turn so orphan frames never accumulate.
        CancelInFlightTurn();
        if (_window.HasPendingTurn)
            RollbackPendingTurnWithTelemetry();

        using var linkedTurnCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        lock (_turnGate)
            _activeTurnCts = linkedTurnCts;

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(linkedTurnCts.Token);
        deadline.CancelAfter(_options.RequestTimeout ?? TimeSpan.FromSeconds(90));
        var token = deadline.Token;

        bool receivedFirstSseEvent = false;
        bool retriedTransport = false;
        bool retriedStaleChain = false;
        bool retriedImageLimit = false;
        bool appendedCurrentTurn = false;

        try
        {
            var authorization = await _connection.AuthorizeAsync(token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();

            lock (_turnGate)
            {
                if (_window.HasPendingTurn)
                    _window.RollbackIncompleteTurnWithStats();
                _window.AppendUserTurn(request.UserText ?? string.Empty, request.Images, request.IsContinuation, _options.ImageDetail);
                appendedCurrentTurn = true;
            }

            if (_window.LastPrunedScreenshotCount > 0)
            {
                _telemetry.RecordEvent("terra.image_watermark_pruned", 0, new Dictionary<string, object?>
                {
                    ["pruned_count"] = _window.LastPrunedScreenshotCount,
                    ["retained_count"] = _window.ImageCount,
                    ["total_pruned"] = _window.PrunedScreenshotCount,
                    ["threshold"] = _window.HighWatermark,
                    ["retain_target"] = _window.TargetAfterPrune,
                    ["mode"] = _window.MaxRetainedScreenshots.HasValue ? "sliding_window" : "batch_watermark"
                });
            }

            while (true)
            {
                token.ThrowIfCancellationRequested();

                bool useDeltaChain = _options.EnableChaining &&
                                     !string.IsNullOrEmpty(_window.PreviousResponseId) &&
                                     !_window.ChainInvalidated;

                string effectiveInstructions = string.IsNullOrEmpty(request.Instructions)
                    ? CurrentInstructions
                    : request.Instructions;
                byte[] body = BuildRequestBody(effectiveInstructions, useDeltaChain, reasoningEffort);

                using var httpRequest = new HttpRequestMessage(HttpMethod.Post, AzureConnection.Responses);
                httpRequest.Headers.Authorization = authorization;
                httpRequest.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
                httpRequest.Content = new ByteArrayContent(body);
                httpRequest.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");

                try
                {
                    using var response = await _client.SendAsync(httpRequest, HttpCompletionOption.ResponseHeadersRead, token)
                        .ConfigureAwait(false);

                    if (!response.IsSuccessStatusCode)
                    {
                        string errorBody = await ReadBoundedStringAsync(response.Content, 4096, token).ConfigureAwait(false);

                        if (useDeltaChain && !retriedStaleChain &&
                            response.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.NotFound &&
                            IsStalePreviousResponseError(errorBody))
                        {
                            retriedStaleChain = true;
                            _window.InvalidateChain();
                            continue;
                        }

                        if (!retriedImageLimit &&
                            response.StatusCode == HttpStatusCode.BadRequest &&
                            IsImageLimitError(errorBody) &&
                            (_window.ImageCount > _options.ImageEmergencyTarget || !string.IsNullOrEmpty(_window.PreviousResponseId)))
                        {
                            retriedImageLimit = true;
                            _window.EmergencyPrune(_options.ImageEmergencyTarget);
                            continue;
                        }

                        throw ServiceError(response.StatusCode, _options.Model);
                    }

                    if (!string.Equals(response.Content.Headers.ContentType?.MediaType, "text/event-stream",
                        StringComparison.OrdinalIgnoreCase))
                    {
                        throw new AssistantException("Azure Responses did not return a text/event-stream payload.");
                    }

                    await using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
                    var decoder = new TerraSseDecoder(onTextDelta);

                    await foreach (var item in SseParser.Create(stream).EnumerateAsync(token).ConfigureAwait(false))
                    {
                        token.ThrowIfCancellationRequested();
                        receivedFirstSseEvent = true;

                        if (item.Data == "[DONE]")
                            break;

                        if (decoder.Read(item.Data) is { } outcome)
                        {
                            token.ThrowIfCancellationRequested();
                            if (outcome.CompletedCleanly)
                            {
                                lock (_turnGate)
                                {
                                    _window.CommitAssistantTurn(
                                        outcome.FullText,
                                        _options.EnableChaining ? outcome.ResponseId : null);
                                }

                                if (outcome.Usage is { } usage)
                                {
                                    _telemetry.RecordEvent("terra.usage", 0, new Dictionary<string, object?>
                                    {
                                        ["model"] = _options.Model,
                                        ["reasoning_effort"] = reasoningEffort ?? "none",
                                        ["input_tokens"] = usage.InputTokens,
                                        ["cached_tokens"] = usage.CachedTokens,
                                        ["output_tokens"] = usage.OutputTokens,
                                        ["reasoning_tokens"] = usage.ReasoningTokens,
                                        ["active_image_count"] = _window.ImageCount
                                    });
                                }
                            }
                            else
                            {
                                RollbackPendingTurnWithTelemetry();
                            }
                            return outcome;
                        }
                    }

                    throw new AssistantException("Azure Responses stream ended before a terminal event was received.");
                }
                catch (HttpRequestException ex) when (!retriedTransport && !receivedFirstSseEvent &&
                    !token.IsCancellationRequested &&
                    ex.HttpRequestError is HttpRequestError.ConnectionError or HttpRequestError.ResponseEnded)
                {
                    retriedTransport = true;
                    continue;
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested || linkedTurnCts.IsCancellationRequested)
        {
            if (appendedCurrentTurn)
                RollbackPendingTurnWithTelemetry();
            throw;
        }
        catch (OperationCanceledException)
        {
            if (appendedCurrentTurn)
                RollbackPendingTurnWithTelemetry();
            throw new AssistantException("Azure Responses request timed out.");
        }
        catch (AssistantException)
        {
            if (appendedCurrentTurn)
                RollbackPendingTurnWithTelemetry();
            throw;
        }
        catch (JsonException)
        {
            if (appendedCurrentTurn)
                RollbackPendingTurnWithTelemetry();
            throw new AssistantException("Failed to decode an event from Azure Responses.");
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidDataException)
        {
            if (appendedCurrentTurn)
                RollbackPendingTurnWithTelemetry();
            throw new AssistantException("Unable to complete Azure Responses request. Check network connectivity and retry.");
        }
        finally
        {
            lock (_turnGate)
            {
                if (ReferenceEquals(_activeTurnCts, linkedTurnCts))
                    _activeTurnCts = null;
            }
        }
    }

    private byte[] BuildRequestBody(string instructions, bool useDeltaChain, string? reasoningEffort)
    {
        var payload = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            ["model"] = _options.Model,
            ["instructions"] = instructions,
            ["input"] = _window.BuildPayloadInput(deltaOnly: useDeltaChain),
            ["stream"] = true,
            ["store"] = _options.EnableChaining,
            ["max_output_tokens"] = _options.MaxOutputTokens
        };

        if (useDeltaChain && !string.IsNullOrEmpty(_window.PreviousResponseId))
            payload["previous_response_id"] = _window.PreviousResponseId;

        if (reasoningEffort is not null)
            payload["reasoning"] = new { effort = reasoningEffort };

        return JsonSerializer.SerializeToUtf8Bytes(payload);
    }

    private static void ValidateAttachment(FrameAttachment attachment)
    {
        if (attachment is null || attachment.Width < 1 || attachment.Height < 1 ||
            attachment.Jpeg is null || attachment.Jpeg.Length is 0 or > MaxImageBytes)
        {
            throw new AssistantException("Image attachment is empty or exceeds size bounds.");
        }
    }

    private static string? NormalizeReasoningEffort(string? effort)
    {
        if (string.IsNullOrWhiteSpace(effort))
            return null;

        string normalized = effort.Trim().ToLowerInvariant();
        return normalized switch
        {
            "none" or "low" or "medium" or "high" => normalized,
            _ => throw new AssistantException($"Unsupported reasoning effort '{effort}'; expected none, low, medium, or high.")
        };
    }

    private static bool IsStalePreviousResponseError(string body) =>
        body.Contains("previous_response_id", StringComparison.OrdinalIgnoreCase) ||
        body.Contains("previous response", StringComparison.OrdinalIgnoreCase);

    private static bool IsImageLimitError(string body) =>
        body.Contains("max_images", StringComparison.OrdinalIgnoreCase) ||
        (body.Contains("image", StringComparison.OrdinalIgnoreCase) &&
         (body.Contains("limit", StringComparison.OrdinalIgnoreCase) ||
          body.Contains("maximum", StringComparison.OrdinalIgnoreCase) ||
          body.Contains("too many", StringComparison.OrdinalIgnoreCase) ||
          body.Contains("exceed", StringComparison.OrdinalIgnoreCase)));

    private static async Task<string> ReadBoundedStringAsync(HttpContent content, int maxChars, CancellationToken ct)
    {
        try
        {
            await using var stream = await content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, leaveOpen: false);
            var buffer = new char[maxChars];
            int total = 0;
            while (total < maxChars)
            {
                int read = await reader.ReadAsync(buffer.AsMemory(total, maxChars - total), ct).ConfigureAwait(false);
                if (read == 0)
                    break;
                total += read;
            }
            return new string(buffer, 0, total);
        }
        catch (Exception ex) when (ex is IOException or HttpRequestException)
        {
            return string.Empty;
        }
    }

    private static AssistantException ServiceError(HttpStatusCode status, string model) => new(status switch
    {
        HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => AzureConnection.AccessDenied,
        HttpStatusCode.NotFound => $"Model deployment '{model}' was not found on the configured Azure resource.",
        HttpStatusCode.TooManyRequests => "Azure Responses quota or rate limit exceeded. Please try again later.",
        HttpStatusCode.BadRequest => "Azure Responses rejected the request.",
        _ => $"Azure Responses request failed (HTTP {(int)status})."
    });

    private sealed class TerraSseDecoder(Action<string> onTextDelta)
    {
        private sealed class PartState
        {
            public StringBuilder Streamed { get; } = new();
            public bool Done { get; set; }
        }

        private readonly StringBuilder _text = new();
        private readonly Dictionary<string, PartState> _parts = new(StringComparer.Ordinal);
        private string? _activePartKey;
        private string? _responseId;
        private int _events;

        public ModelTurnOutcome? Read(string data)
        {
            if (++_events > MaxSseEvents || data.Length > MaxSseEventChars)
                throw new AssistantException("Azure Responses stream exceeded event or payload size limit.");

            using var doc = JsonDocument.Parse(data);
            var root = doc.RootElement;
            string type = Field(root, "type") ?? throw InvalidEvent("Missing SSE event type.");

            var response = root.TryGetProperty("response", out var respProp) ? respProp : default;
            string? id = Field(response, "id") ?? Field(root, "response_id");
            if (id is not null)
            {
                if (_responseId is null)
                    _responseId = id;
                else if (!string.Equals(_responseId, id, StringComparison.Ordinal))
                    throw InvalidEvent("Inconsistent response ID across SSE events.");
            }

            switch (type)
            {
                case "response.output_text.delta":
                {
                    string delta = Field(root, "delta") ?? throw InvalidEvent("Missing delta field.");
                    string partKey = ResolvePartKey(root);
                    if (!_parts.TryGetValue(partKey, out var part))
                    {
                        part = new PartState();
                        _parts[partKey] = part;
                    }
                    else if (part.Done)
                    {
                        // Azure Responses can emit multiple sequential text messages without distinct item_id/index
                        // on some proxy paths; start a fresh synthetic part rather than aborting a valid stream.
                        partKey = $"{partKey}#seq{_parts.Count}";
                        part = new PartState();
                        _parts[partKey] = part;
                    }

                    EnsurePartSeparator(partKey, delta);
                    part.Streamed.Append(delta);
                    AppendDelta(delta);
                    return null;
                }

                case "response.output_text.done":
                {
                    string fullPartText = Field(root, "text") ?? throw InvalidEvent("Missing text field in output_text.done.");
                    string partKey = ResolvePartKey(root);
                    if (!_parts.TryGetValue(partKey, out var part))
                    {
                        part = new PartState();
                        _parts[partKey] = part;
                    }

                    if (part.Streamed.Length == 0 && fullPartText.Length > 0)
                    {
                        EnsurePartSeparator(partKey, fullPartText);
                        part.Streamed.Append(fullPartText);
                        AppendDelta(fullPartText);
                    }
                    part.Done = true;
                    return null;
                }

                case "response.completed":
                {
                    string? status = Field(response, "status");
                    if (status is not null && !string.Equals(status, "completed", StringComparison.Ordinal))
                        throw InvalidEvent($"response.completed carried unexpected status '{status}'.");

                    if (response.ValueKind == JsonValueKind.Object &&
                        response.TryGetProperty("output", out var output) &&
                        output.ValueKind == JsonValueKind.Array)
                    {
                        var combined = new StringBuilder();
                        bool sawOutputText = false;
                        foreach (var item in output.EnumerateArray())
                        {
                            string? itemType = Field(item, "type");
                            if (itemType == "reasoning")
                                continue;
                            if (itemType != "message" ||
                                !item.TryGetProperty("content", out var parts) ||
                                parts.ValueKind != JsonValueKind.Array)
                            {
                                continue;
                            }

                            foreach (var part in parts.EnumerateArray())
                            {
                                string? partType = Field(part, "type");
                                if (partType == "refusal")
                                    throw new AssistantException("Model refused the request.");
                                if (partType != "output_text")
                                    continue;
                                string partText = Field(part, "text") ?? string.Empty;
                                if (combined.Length > 0 && partText.Length > 0 &&
                                    combined[^1] != '\n' && partText[0] != '\n')
                                {
                                    combined.Append('\n');
                                }
                                combined.Append(partText);
                                sawOutputText = true;
                            }
                        }

                        if (sawOutputText && _text.Length == 0)
                            AppendDelta(combined.ToString());
                    }

                    string finalText = _text.ToString();
                    if (string.IsNullOrWhiteSpace(finalText))
                        throw InvalidEvent("response.completed contained empty output text.");

                    ModelTokenUsage? usage = ParseUsage(response);
                    return new ModelTurnOutcome(finalText, _responseId, "completed", CompletedCleanly: true, Usage: usage);
                }

                case "response.failed":
                    return new ModelTurnOutcome(_text.ToString(), _responseId, "failed", CompletedCleanly: false);

                case "response.incomplete":
                    return new ModelTurnOutcome(_text.ToString(), _responseId, "incomplete", CompletedCleanly: false);

                case "response.cancelled":
                    return new ModelTurnOutcome(_text.ToString(), _responseId, "cancelled", CompletedCleanly: false);

                case "response.refusal.delta":
                case "response.refusal.done":
                    throw new AssistantException("Model refused the request.");

                case "error":
                    throw new AssistantException("Azure Responses stream returned an error event.");

                default:
                    return null;
            }
        }

        private void EnsurePartSeparator(string partKey, string incoming)
        {
            if (_activePartKey != null &&
                !string.Equals(_activePartKey, partKey, StringComparison.Ordinal) &&
                _text.Length > 0 && incoming.Length > 0 &&
                _text[^1] != '\n' && incoming[0] != '\n')
            {
                AppendDelta("\n");
            }
            _activePartKey = partKey;
        }

        private static string ResolvePartKey(JsonElement root)
        {
            string itemId = Field(root, "item_id") ?? string.Empty;
            int outputIdx = IntField(root, "output_index");
            int contentIdx = IntField(root, "content_index");
            return $"{itemId}:{outputIdx}:{contentIdx}";
        }

        private static int IntField(JsonElement obj, string name) =>
            obj.ValueKind == JsonValueKind.Object &&
            obj.TryGetProperty(name, out var f) &&
            f.ValueKind == JsonValueKind.Number &&
            f.TryGetInt32(out int v) ? v : 0;

        private void AppendDelta(string delta)
        {
            if (_text.Length + delta.Length > MaxOutputChars)
                throw new AssistantException("Azure Responses output exceeded maximum length.");
            if (delta.Length == 0)
                return;
            _text.Append(delta);
            onTextDelta(delta);
        }

        private static ModelTokenUsage? ParseUsage(JsonElement response)
        {
            if (response.ValueKind != JsonValueKind.Object ||
                !response.TryGetProperty("usage", out var usage) ||
                usage.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            int inputTokens = IntField(usage, "input_tokens");
            int outputTokens = IntField(usage, "output_tokens");
            int cachedTokens = usage.TryGetProperty("input_tokens_details", out var inDetails)
                ? IntField(inDetails, "cached_tokens")
                : 0;
            int reasoningTokens = usage.TryGetProperty("output_tokens_details", out var outDetails)
                ? IntField(outDetails, "reasoning_tokens")
                : 0;
            return new ModelTokenUsage(inputTokens, cachedTokens, outputTokens, reasoningTokens);
        }

        private static string? Field(JsonElement item, string name) =>
            item.ValueKind == JsonValueKind.Object &&
            item.TryGetProperty(name, out var field) &&
            field.ValueKind == JsonValueKind.String
                ? field.GetString()
                : null;

        private static AssistantException InvalidEvent(string reason) =>
            new($"Invalid Azure Responses stream: {reason}");
    }
}
