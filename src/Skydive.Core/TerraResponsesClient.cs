using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.ServerSentEvents;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Skydive.Core;

public delegate Task<(string Body, int StatusCode)> TerraKvWarmupExecutor(HttpRequestMessage request, CancellationToken ct);
public delegate Task<int> TerraPrewarmHandler(HttpRequestMessage request, CancellationToken ct);
public delegate Task<HttpResponseMessage> TerraStreamExecutor(HttpRequestMessage request, CancellationToken ct);

public sealed record TerraClientOptions(
    bool EnableChaining = true,
    string Model = AzureConnection.DefaultChatModel,
    int MaxOutputTokens = SkydiveEnvConfig.DefaultTerraMaxOutputTokens,
    int ImageHighWatermark = TerraConversationWindow.DefaultImageWatermarkThreshold,
    int ImageTargetAfterPrune = TerraConversationWindow.DefaultImageWatermarkRetainCount,
    int ImageEmergencyTarget = TerraConversationWindow.ImageLimitRecoveryRetainCount,
    TimeSpan? RequestTimeout = null,
    string? DefaultReasoningEffort = null,
    int ItemHighWatermark = 160,
    int ItemTargetAfterPrune = 80,
    int? MaxRetainedScreenshots = null,
    TerraImageDetail ImageDetail = TerraImageDetail.Auto,
    bool KvWarmupEnabled = true,
    bool VisualKvWarmupEnabled = true,
    ReplyActionOrder? ReplyActionOrder = null,
    bool IncludeVoiceAdmissionRules = false)
{
    public const string ImageWatermarkThresholdEnvVar = "SKYDIVE_TERRA_IMAGE_WATERMARK_THRESHOLD";
    public const string ImageWatermarkRetainEnvVar = "SKYDIVE_TERRA_IMAGE_WATERMARK_RETAIN";

    /// <summary>
    /// Resolves <see cref="TerraClientOptions"/> applying `SKYDIVE_TERRA_MODEL`,
    /// `SKYDIVE_TERRA_MAX_OUTPUT_TOKENS` (default 1024, clamped 16..16384, PR #62),
    /// `SKYDIVE_TERRA_IMAGE_WATERMARK_THRESHOLD` (default 12, PR #62),
    /// `SKYDIVE_TERRA_IMAGE_WATERMARK_RETAIN` (default 4, clamped strictly below threshold, PR #62),
    /// `SKYDIVE_IMAGE_DETAIL` (`auto`|`low`|`high`, default `auto`, PR #33),
    /// `SKYDIVE_KV_WARMUP` (default `true`, PR #49),
    /// `SKYDIVE_REPLY_ACTION_ORDER` (`action_before_reply` default | `reply_before_action`, PR #175), and
    /// `SKYDIVE_SPEAKER_ADMISSION_MODE` (`active` static voice admission rules, PR #139).
    /// </summary>
    public static TerraClientOptions FromEnvironment(
        Func<string, string?>? envReader = null,
        bool enableChaining = true,
        string? model = null,
        int? maxOutputTokens = null,
        TimeSpan? requestTimeout = null,
        string? defaultReasoningEffort = null,
        int? maxRetainedScreenshots = null,
        bool? includeVoiceAdmissionRules = null)
    {
        envReader ??= SkydiveEnvConfig.GetValue;
        string resolvedModel = string.IsNullOrWhiteSpace(model)
            ? SkydiveEnvConfig.ResolveTerraModel(envReader)
            : model.Trim();
        int resolvedMaxOutputTokens = maxOutputTokens is { } explicitMax && explicitMax > 0
            ? Math.Clamp(explicitMax, SkydiveEnvConfig.MinTerraMaxOutputTokens, SkydiveEnvConfig.MaxTerraMaxOutputTokens)
            : SkydiveEnvConfig.ResolveTerraMaxOutputTokens(envReader);
        int threshold = ResolveWatermarkThreshold(envReader(ImageWatermarkThresholdEnvVar));
        int retain = ResolveWatermarkRetainCount(envReader(ImageWatermarkRetainEnvVar), threshold);
        TerraImageDetail imageDetail = SkydiveEnvConfig.ResolveImageDetail(envReader);
        bool kvWarmupEnabled = SkydiveEnvConfig.ResolveKvWarmupEnabled(envReader);
        bool visualKvWarmupEnabled = SkydiveEnvConfig.ResolveVisualKvWarmupEnabled(envReader);
        ReplyActionOrder replyActionOrder = SkydiveEnvConfig.ResolveReplyActionOrder(envReader);
        bool resolvedIncludeVoiceAdmissionRules = includeVoiceAdmissionRules
            ?? (SkydiveEnvConfig.ResolveSpeakerAdmissionMode(envReader) == SpeakerAdmissionRuntimeMode.Active);
        return new TerraClientOptions(
            EnableChaining: enableChaining,
            Model: resolvedModel,
            MaxOutputTokens: resolvedMaxOutputTokens,
            ImageHighWatermark: threshold,
            ImageTargetAfterPrune: retain,
            ImageEmergencyTarget: TerraConversationWindow.ImageLimitRecoveryRetainCount,
            RequestTimeout: requestTimeout,
            DefaultReasoningEffort: defaultReasoningEffort,
            MaxRetainedScreenshots: maxRetainedScreenshots,
            ImageDetail: imageDetail,
            KvWarmupEnabled: kvWarmupEnabled,
            VisualKvWarmupEnabled: visualKvWarmupEnabled,
            ReplyActionOrder: replyActionOrder,
            IncludeVoiceAdmissionRules: resolvedIncludeVoiceAdmissionRules);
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
    public const int DefaultImageWatermarkThreshold = 12;
    public const int DefaultImageWatermarkRetainCount = 4;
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

    public static string MakePromptCacheKey(string? sessionId = null)
    {
        string raw = (sessionId ?? Guid.NewGuid().ToString("N")).Trim();
        string cleaned = raw.Length == 0 ? Guid.NewGuid().ToString("N")[..16] : raw;
        const string prefix = "skydive-terra-";
        // OpenAI / Azure Responses API caps prompt_cache_key at 64 characters.
        int maxSuffixLen = Math.Max(1, 64 - prefix.Length);
        string suffix = cleaned.StartsWith(prefix, StringComparison.Ordinal)
            ? cleaned[prefix.Length..]
            : cleaned;
        if (suffix.Length > maxSuffixLen)
            suffix = suffix[..maxSuffixLen];
        return prefix + suffix;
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
        Uri? previousResponseUri,
        bool chainInvalidated,
        int prunedItemCountBefore,
        int prunedScreenshotCountBefore)
    {
        public int StartIndex { get; } = startIndex;
        public string? PreviousResponseId { get; } = previousResponseId;
        public Uri? PreviousResponseUri { get; } = previousResponseUri;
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
        int? maxRetainedScreenshots = null,
        string? sessionId = null)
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
        PromptCacheKey = MakePromptCacheKey(sessionId);
    }

    public int HighWatermark { get; }
    public int TargetAfterPrune { get; }
    public int? MaxRetainedScreenshots { get; }
    public int ItemHighWatermark { get; }
    public int ItemTargetAfterPrune { get; }
    public string PromptCacheKey { get; private set; }
    public int ItemCount => _items.Count;
    public int PrunedItemCount { get; private set; }
    public int PrunedScreenshotCount { get; private set; }
    public int LastPrunedScreenshotCount { get; private set; }
    public int ImageCount => CountImages();
    public string? PreviousResponseId { get; private set; }
    public Uri? PreviousResponseUri { get; private set; }
    public bool ChainInvalidated { get; private set; }
    public bool HasPendingTurn => _pendingTurn is not null;

    /// <summary>
    /// Creates an isolated deep snapshot of the formal conversation window for TTFT-4 speculative inference
    /// so unpromoted speculative requests NEVER mutate formal items, pruning counters, or chain state (PR #53).
    /// </summary>
    public TerraConversationWindow CloneSnapshot()
    {
        var clone = new TerraConversationWindow(
            highWatermark: HighWatermark,
            targetAfterPrune: TargetAfterPrune,
            itemHighWatermark: ItemHighWatermark,
            itemTargetAfterPrune: ItemTargetAfterPrune,
            maxRetainedScreenshots: MaxRetainedScreenshots,
            sessionId: PromptCacheKey);
        clone.PromptCacheKey = PromptCacheKey;
        foreach (var item in _items)
            clone._items.Add(new MessageItem(item.Role, [.. item.Parts], item.IsContinuation));
        clone.PrunedItemCount = PrunedItemCount;
        clone.PrunedScreenshotCount = PrunedScreenshotCount;
        clone.LastPrunedScreenshotCount = 0;
        clone.PreviousResponseId = PreviousResponseId;
        clone.PreviousResponseUri = PreviousResponseUri;
        clone.ChainInvalidated = ChainInvalidated;
        clone._pendingTurn = null;
        return clone;
    }

    public bool AppendUserTurn(
        string userText,
        IReadOnlyList<FrameAttachment>? images = null,
        bool isContinuation = false,
        TerraImageDetail imageDetail = TerraImageDetail.Auto)
    {
        var checkpoint = new PendingTurnCheckpoint(_items.Count, PreviousResponseId, PreviousResponseUri, ChainInvalidated, PrunedItemCount, PrunedScreenshotCount);
        LastPrunedScreenshotCount = 0;
        var parts = new List<ContentPart>();

        // PR #168 Visual KV prefix-cache invariant:
        // When all attached non-empty images are uncaptioned (initial turns, speculative turns, single-frame
        // turns), emit `input_image` BEFORE dynamic `input_text` so out-of-band speech-start visual KV warmup
        // and the real turn share a byte-for-byte identical prefix through `input_image`.
        // Captioned multi-image turns retain leading text followed by paired `(caption, input_image)` parts.
        List<FrameAttachment>? nonEmptyImages = null;
        bool hasAnyCaption = false;
        if (images is { Count: > 0 })
        {
            nonEmptyImages = new List<FrameAttachment>(images.Count);
            foreach (var img in images)
            {
                if (img.Jpeg is not { Length: > 0 })
                    continue;
                nonEmptyImages.Add(img);
                if (!string.IsNullOrWhiteSpace(img.Caption))
                    hasAnyCaption = true;
            }
        }

        if (nonEmptyImages is { Count: > 0 } && !hasAnyCaption)
        {
            foreach (var img in nonEmptyImages)
                parts.Add(new ImagePart(img.Jpeg, img.Width, img.Height, imageDetail));
            if (!string.IsNullOrEmpty(userText))
                parts.Add(new TextPart(userText));
        }
        else
        {
            if (!string.IsNullOrEmpty(userText))
                parts.Add(new TextPart(userText));

            if (nonEmptyImages is { Count: > 0 })
            {
                foreach (var img in nonEmptyImages)
                {
                    if (!string.IsNullOrWhiteSpace(img.Caption))
                        parts.Add(new TextPart(img.Caption));
                    parts.Add(new ImagePart(img.Jpeg, img.Width, img.Height, imageDetail));
                }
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

    public void CommitAssistantTurn(string assistantText, string? responseId, Uri? responseUri = null)
    {
        _items.Add(new MessageItem("assistant", [new TextPart(assistantText ?? string.Empty)], isContinuation: false));
        _pendingTurn = null;
        PreviousResponseId = string.IsNullOrWhiteSpace(responseId) ? null : responseId;
        PreviousResponseUri = PreviousResponseId is not null ? responseUri : null;
        ChainInvalidated = false;
    }

    /// <summary>
    /// Appends ephemeral single-send context (such as volatile 15s <c>[Recent ambient]</c> lines) onto the
    /// latest user message in a cloned wire snapshot so ambient non-owner text never enters persisted
    /// conversation history or replay windows while preserving uncaptioned leading <c>input_image</c> order.
    /// </summary>
    public void AppendEphemeralContextToLatestUserTurn(string ephemeralContext)
    {
        if (string.IsNullOrWhiteSpace(ephemeralContext) || _items.Count == 0)
            return;

        MessageItem last = _items[^1];
        if (!string.Equals(last.Role, "user", StringComparison.Ordinal))
            return;

        string trimmed = ephemeralContext.Trim();
        var updatedParts = new List<ContentPart>(last.Parts.Count + 1);
        bool inserted = false;
        for (int i = last.Parts.Count - 1; i >= 0; i--)
        {
            if (last.Parts[i] is TextPart tp)
            {
                for (int j = 0; j < last.Parts.Count; j++)
                {
                    if (j == i)
                    {
                        string merged = string.IsNullOrEmpty(tp.Text)
                            ? trimmed
                            : $"{trimmed}\n\n{tp.Text}";
                        updatedParts.Add(new TextPart(merged));
                    }
                    else
                    {
                        updatedParts.Add(last.Parts[j]);
                    }
                }
                inserted = true;
                break;
            }
        }

        if (!inserted)
        {
            updatedParts.AddRange(last.Parts);
            updatedParts.Add(new TextPart(trimmed));
        }

        _items[^1] = new MessageItem(last.Role, updatedParts, last.IsContinuation);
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
        PreviousResponseUri = checkpoint.PreviousResponseUri;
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
        PreviousResponseUri = null;
        ChainInvalidated = true;
    }

    public void Clear(bool rotateCacheKey = false)
    {
        _items.Clear();
        _pendingTurn = null;
        PrunedItemCount = 0;
        PrunedScreenshotCount = 0;
        LastPrunedScreenshotCount = 0;
        PreviousResponseId = null;
        PreviousResponseUri = null;
        ChainInvalidated = false;
        if (rotateCacheKey)
            PromptCacheKey = MakePromptCacheKey();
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

    public int PruneScreenshotsToRetain(int targetRetain)
    {
        int clamped = Math.Max(MinRetainedScreenshots, targetRetain);
        int pruned = PruneOldestImagesTo(clamped, checkpoint: null);
        if (pruned > 0)
        {
            PrunedScreenshotCount += pruned;
            LastPrunedScreenshotCount = pruned;
            InvalidateChain();
        }
        return pruned;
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
    public const double DefaultKvWarmupMaxIdleSeconds = 240.0;
    public const double DefaultConnectionPrewarmMaxIdleSeconds = 45.0;
    public const double DefaultVisualKvWarmupDedupSeconds = 30.0;
    public const double DefaultVisualKvWarmupMinIntervalSeconds = 3.0;
    public const int KvWarmupMaxOutputTokens = 16;
    public const string KvWarmupProbeText = "Reply with ok.";

    private const int MaxOutputChars = 131_072;
    private const int MaxSseEvents = 25_000;
    private const int MaxSseEventChars = 1_048_576;
    private const int MaxImageBytes = 10_485_760;
    private const int MaxRateLimitRetries = 3;
    private const double MaxSingleRateLimitWaitSeconds = 30.0;
    private const double MinRateLimitResponseReserveSeconds = 10.0;
    private static readonly double[] DefaultRateLimitBackoffSeconds = [6.0, 12.0, 24.0];

    internal const string RateLimitExhaustedMessage =
        "模型触发速率限制（TPM），自动重试后仍繁忙，请稍候片刻再继续；已保留当前任务上下文。";

    private readonly record struct KvWarmupPrefixKey(
        string InstructionsHash,
        string PromptCacheKey,
        string ReasoningEffort);

    private readonly record struct VisualKvWarmupScope(
        KvWarmupPrefixKey PrefixKey,
        ulong ConversationStateVersion,
        string TargetResourceKey);

    private readonly record struct VisualKvWarmupKey(
        KvWarmupPrefixKey PrefixKey,
        string? PreviousResponseId,
        ulong ConversationStateVersion,
        TerraImageDetail ImageDetail,
        string FrameHash,
        string TargetResourceKey);

    private readonly AzureConnection _connection;
    private readonly AzureConnection _prewarmConnection;
    private readonly TerraClientOptions _options;
    private readonly ITelemetrySink _telemetry;
    private readonly HttpMessageHandler? _injectedHandler;
    private readonly bool _hasCustomHttpHandler;
    private readonly bool _allowKvWarmupWithCustomHandler;
    private readonly TerraStreamExecutor? _streamExecutorOverride;
    private readonly TerraPrewarmHandler? _prewarmHandlerOverride;
    private readonly TerraKvWarmupExecutor? _kvWarmupExecutorOverride;
    private readonly Func<double> _nowProvider;
    private readonly TerraRateLimitGate _rateLimitGate;
    private readonly Func<double, CancellationToken, Task> _retrySleep;
    private TerraConversationWindow _window;

    public TerraRateLimitGate RateLimitGate => _rateLimitGate;
    public event Action<int, int, double>? RateLimitRetryScheduled;

    public string? SpeculativeSkipReason
    {
        get
        {
            if (_rateLimitGate.IsCoolingDown)
                return "rate_limit_cooldown";
            lock (_turnGate)
                return _window.ImageCount >= 8 ? "image_budget" : null;
        }
    }

    private sealed class TerraStreamRateLimitException(string message) : Exception(message);
    private readonly object _turnGate = new();
    private readonly bool _managesSystemPrompt;
    private readonly string? _userCustomInstructions;
    private readonly Func<string?>? _memorySnapshotLoader;
    private ReplyActionOrder _replyActionOrder;
    private bool _includeVoiceAdmissionRules;

    private sealed record UncommittedZeroActionRollbackRecord(
        ulong Generation,
        ulong StateVersion,
        TerraConversationWindow WindowSnapshot,
        bool CompletedRealTurnInConversation,
        HashSet<KvWarmupPrefixKey> CompletedRealTurnPrefixes);

    private sealed class SpeculativeEntry(
        Guid id,
        ModelTurnRequest request,
        ulong baseVersion,
        KvWarmupPrefixKey turnPrefixKey,
        string? reasoningEffort,
        CancellationTokenSource cts,
        string? utteranceId,
        SpeculativeAttemptState attempt)
    {
        public Guid Id { get; } = id;
        public ModelTurnRequest Request { get; } = request;
        public ulong BaseVersion { get; } = baseVersion;
        public KvWarmupPrefixKey TurnPrefixKey { get; } = turnPrefixKey;
        public string? ReasoningEffort { get; } = reasoningEffort;
        public CancellationTokenSource Cts { get; } = cts;
        public string? UtteranceId { get; } = utteranceId;
        public SpeculativeAttemptState Attempt { get; } = attempt;
        public Task? StreamTask { get; set; }

        public bool IsDiscarded { get; set; }
        public bool IsPromoted { get; set; }
        public ulong? PromotedGeneration { get; set; }

        public bool ReceivedResponseCreated { get; set; }
        public string? ResponseId { get; set; }
        public Uri? TargetUri { get; set; }
        public bool UsedPreviousResponseId { get; set; }
        public int TransmittedImageCount { get; set; }
        public ResponseTerminalMetadata? TerminalMetadata { get; set; }
        public bool TerminalTelemetryLogged { get; set; }
        public UncommittedZeroActionRollbackRecord? PrePromoteZeroActionSnapshot { get; set; }
        public List<string> BufferedDeltas { get; } = [];
        public string? FullAssistantTextIfNoDeltas { get; set; }
        public StringBuilder AccumulatedText { get; } = new();
        public ModelTokenUsage? Usage { get; set; }
        public bool IsCompleted { get; set; }
        public bool IsIncomplete { get; set; }
        public bool SawError { get; set; }
        public string? ErrorMessage { get; set; }

        // Post-promotion live FIFO handoff
        public List<string> PostPromoteDeltas { get; } = [];
        public Action<string>? LiveDeltaCallback { get; set; }
        public TaskCompletionSource<ModelTurnOutcome> CompletionTcs { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private HttpClient? _client;
    private HttpMessageHandler? _ownedLiveHandler;
    private string? _frozenMemorySnapshot;
    private string _currentInstructions;
    private string? _reasoningEffort;
    private CancellationTokenSource? _activeTurnCts;
    private long _generationCounter;
    private ulong _activeStreamGeneration;
    private ulong _conversationStateVersion;
    private SpeculativeEntry? _activeSpeculativeEntry;
    private Guid? _activePromotedSpeculativeId;
    private readonly Dictionary<Guid, SpeculativeEntry> _promotedEntries = [];
    private bool _isExplicitlyDisconnected;
    private bool _isPreparingResponse;
    private bool _disposed;
    private int _syncedPictureWidth;
    private int _syncedPictureHeight;
    private double _syncedPointsPerPixel;
    private CursorSpeedPreset _syncedCursorSpeedPreset = CursorSpeedPreset.Balanced;

    private double? _lastConnectionActivityAt;
    private Task<bool>? _prewarmTask;
    private CancellationTokenSource? _prewarmCts;
    private ulong _prewarmGeneration;
    private readonly HashSet<Guid> _prewarmWaiters = [];
    private int _prewarmRunCount;

    private Task<TerraKvWarmupOutcome>? _kvWarmupTask;
    private CancellationTokenSource? _kvWarmupCts;
    private KvWarmupPrefixKey? _kvWarmupInFlightPrefix;
    private ulong _kvWarmupGeneration;
    private readonly HashSet<Guid> _kvWarmupWaiters = [];
    private readonly Dictionary<KvWarmupPrefixKey, double> _kvWarmupLastWarmedAt = [];
    private readonly HashSet<KvWarmupPrefixKey> _kvWarmupCompletedRealTurnPrefixes = [];
    private int _kvWarmupRunCount;
    private bool _completedRealTurnInConversation;

    private Task<TerraKvWarmupOutcome>? _visualKvWarmupTask;
    private CancellationTokenSource? _visualKvWarmupCts;
    private VisualKvWarmupKey? _visualKvWarmupInFlightKey;
    private ulong _visualKvWarmupGeneration;
    private readonly HashSet<Guid> _visualKvWarmupWaiters = [];
    private readonly Dictionary<VisualKvWarmupKey, double> _visualKvWarmupLastWarmedAt = [];
    private (VisualKvWarmupScope Scope, double FinishedAt)? _visualKvWarmupLastAttempt;
    private int _visualKvWarmupRunCount;

    // PR #111 (Round-1 simplified): Two-phase mutually exclusive promoted speculative adoption & atomic rollback gate.
    // Guarded strictly under _turnGate (zero nested lock!) so check, transition, and _window restore are 100% atomic.
    private sealed record PromotedSpeculativeRollbackSnapshot(
        Guid Id,
        ulong PromotedGeneration,
        ulong PostPromoteVersion,
        TerraConversationWindow WindowSnapshot,
        bool CompletedRealTurnInConversation,
        HashSet<KvWarmupPrefixKey> CompletedRealTurnPrefixes,
        ModelTokenUsage? CompletedUsage,
        string? ReasoningEffort,
        int RetainedImagesAfterCommit);

    private sealed class PromotedSpeculativeAdoptionGate
    {
        private enum Phase { AwaitingAdoption, Adopted, Aborted }

        private sealed class Entry(PromotedSpeculativeRollbackSnapshot rollback)
        {
            public Phase Phase = Phase.AwaitingAdoption;
            public PromotedSpeculativeRollbackSnapshot? Rollback = rollback;
        }

        private readonly Dictionary<ulong, Entry> _entries = [];

        public bool HasAwaitingRollback =>
            _entries.Values.Any(static e => e.Phase == Phase.AwaitingAdoption && e.Rollback is not null);

        public bool IsAwaitingAdoption(ulong generation) =>
            _entries.TryGetValue(generation, out var e) && e.Phase == Phase.AwaitingAdoption && e.Rollback is not null;

        public void MarkAwaitingAdoption(ulong generation, PromotedSpeculativeRollbackSnapshot rollback)
        {
            if (_entries.Count >= 32)
            {
                ulong oldest = _entries.Keys.Min();
                _entries.Remove(oldest);
            }
            _entries[generation] = new Entry(rollback);
        }

        public bool TryConfirmAdoption(ulong generation, out PromotedSpeculativeRollbackSnapshot? confirmed)
        {
            confirmed = null;
            if (!_entries.TryGetValue(generation, out var entry) || entry.Phase != Phase.AwaitingAdoption)
                return false;
            confirmed = entry.Rollback;
            entry.Phase = Phase.Adopted;
            entry.Rollback = null;
            return true;
        }

        public PromotedSpeculativeRollbackSnapshot? AbortAdoption(ulong? generation, Guid? id = null)
        {
            ulong? key = generation;
            if (key is null && id is { } targetId)
            {
                foreach (var kv in _entries)
                {
                    if (kv.Value.Phase == Phase.AwaitingAdoption && kv.Value.Rollback?.Id == targetId)
                    {
                        key = kv.Key;
                        break;
                    }
                }
            }
            if (key is not { } resolvedKey || !_entries.TryGetValue(resolvedKey, out var entry))
                return null;
            if (entry.Phase != Phase.AwaitingAdoption)
                return null;
            if (id is { } expectedId && entry.Rollback?.Id != expectedId)
                return null;
            var snap = entry.Rollback;
            entry.Phase = Phase.Aborted;
            entry.Rollback = null;
            return snap;
        }

        public PromotedSpeculativeRollbackSnapshot? AbortAllAwaitingRollbacks(out List<(ModelTokenUsage Usage, string? ReasoningEffort, int RetainedImages)> bufferedUsages)
        {
            bufferedUsages = [];
            PromotedSpeculativeRollbackSnapshot? latest = null;
            foreach (var entry in _entries.Values)
            {
                if (entry.Phase == Phase.AwaitingAdoption && entry.Rollback is { } rb)
                {
                    entry.Phase = Phase.Aborted;
                    entry.Rollback = null;
                    if (rb.CompletedUsage is { } usage)
                        bufferedUsages.Add((usage, rb.ReasoningEffort, rb.RetainedImagesAfterCommit));
                    if (latest is null || rb.PromotedGeneration > latest.PromotedGeneration)
                        latest = rb;
                }
            }
            return latest;
        }

        public bool? TryRecordOrBufferUsage(
            ulong generation,
            ModelTokenUsage usage,
            string? reasoningEffort,
            int retainedImages)
        {
            if (!_entries.TryGetValue(generation, out var entry))
                return true;
            if (entry.Phase == Phase.AwaitingAdoption && entry.Rollback is { } rb)
            {
                entry.Rollback = rb with
                {
                    CompletedUsage = usage,
                    ReasoningEffort = reasoningEffort,
                    RetainedImagesAfterCommit = retainedImages
                };
                return null;
            }
            return entry.Phase == Phase.Adopted;
        }
    }

    private readonly PromotedSpeculativeAdoptionGate _promotedAdoptionGate = new();
    private UncommittedZeroActionRollbackRecord? _uncommittedZeroActionRollback;

    public TerraResponsesClient(
        AzureConnection connection,
        TerraClientOptions? options = null,
        ITelemetrySink? telemetry = null,
        VFSMemoryStore? vfsMemory = null,
        string? memorySnapshot = null,
        string? instructions = null,
        string? userCustomInstructions = null,
        string? sessionId = null,
        TerraStreamExecutor? streamExecutorOverride = null,
        TerraPrewarmHandler? prewarmHandlerOverride = null,
        TerraKvWarmupExecutor? kvWarmupExecutorOverride = null,
        Func<double>? nowProvider = null,
        TerraRateLimitGate? rateLimitGate = null,
        Func<double, CancellationToken, Task>? retrySleep = null,
        AzureConnection? prewarmConnection = null)
        : this(
            connection,
            prewarmConnection,
            handler: null,
            hasCustomHttpHandler: false,
            allowKvWarmupWithCustomHandler: false,
            options,
            telemetry,
            vfsMemory,
            memorySnapshot,
            instructions,
            userCustomInstructions,
            sessionId,
            streamExecutorOverride,
            prewarmHandlerOverride,
            kvWarmupExecutorOverride,
            nowProvider,
            rateLimitGate,
            retrySleep)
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
        string? userCustomInstructions = null,
        string? sessionId = null,
        TerraStreamExecutor? streamExecutorOverride = null,
        TerraPrewarmHandler? prewarmHandlerOverride = null,
        TerraKvWarmupExecutor? kvWarmupExecutorOverride = null,
        Func<double>? nowProvider = null,
        bool allowKvWarmupWithCustomHandler = false,
        TerraRateLimitGate? rateLimitGate = null,
        Func<double, CancellationToken, Task>? retrySleep = null,
        AzureConnection? prewarmConnection = null)
        : this(
            connection,
            prewarmConnection,
            handler ?? throw new ArgumentNullException(nameof(handler)),
            hasCustomHttpHandler: true,
            allowKvWarmupWithCustomHandler: allowKvWarmupWithCustomHandler,
            options,
            telemetry,
            vfsMemory,
            memorySnapshot,
            instructions,
            userCustomInstructions,
            sessionId,
            streamExecutorOverride,
            prewarmHandlerOverride,
            kvWarmupExecutorOverride,
            nowProvider,
            rateLimitGate,
            retrySleep)
    {
    }

    private TerraResponsesClient(
        AzureConnection connection,
        AzureConnection? prewarmConnection,
        HttpMessageHandler? handler,
        bool hasCustomHttpHandler,
        bool allowKvWarmupWithCustomHandler,
        TerraClientOptions? options,
        ITelemetrySink? telemetry,
        VFSMemoryStore? vfsMemory,
        string? memorySnapshot,
        string? instructions,
        string? userCustomInstructions,
        string? sessionId,
        TerraStreamExecutor? streamExecutorOverride,
        TerraPrewarmHandler? prewarmHandlerOverride,
        TerraKvWarmupExecutor? kvWarmupExecutorOverride,
        Func<double>? nowProvider,
        TerraRateLimitGate? rateLimitGate,
        Func<double, CancellationToken, Task>? retrySleep)
    {
        _connection = connection ?? throw new ArgumentNullException(nameof(connection));
        _prewarmConnection = prewarmConnection ?? _connection;
        _injectedHandler = handler;
        _hasCustomHttpHandler = hasCustomHttpHandler;
        _allowKvWarmupWithCustomHandler = allowKvWarmupWithCustomHandler;
        _options = options ?? new TerraClientOptions { Model = _connection.EffectiveChatModel };
        _replyActionOrder = _options.ReplyActionOrder ?? ReplyActionOrder.ActionBeforeReply;
        _includeVoiceAdmissionRules = _options.IncludeVoiceAdmissionRules;
        _telemetry = telemetry ?? NullTelemetrySink.Instance;
        _streamExecutorOverride = streamExecutorOverride;
        _prewarmHandlerOverride = prewarmHandlerOverride;
        _kvWarmupExecutorOverride = kvWarmupExecutorOverride;
        _nowProvider = nowProvider ?? DefaultMonotonicSeconds;
        _rateLimitGate = TerraRateLimitGate.ResolveDefault(rateLimitGate);
        _retrySleep = retrySleep ?? ((seconds, token) => Task.Delay(TimeSpan.FromSeconds(seconds), token));
        _managesSystemPrompt = instructions is null;
        _userCustomInstructions = string.IsNullOrWhiteSpace(userCustomInstructions) ? null : userCustomInstructions.Trim();
        _reasoningEffort = NormalizeReasoningEffort(_options.DefaultReasoningEffort);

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
            userCustomInstructions: _userCustomInstructions,
            includeVoiceAdmissionRules: _includeVoiceAdmissionRules,
            replyActionOrder: _replyActionOrder);

        _window = new TerraConversationWindow(
            _options.ImageHighWatermark,
            _options.ImageTargetAfterPrune,
            _options.ItemHighWatermark,
            _options.ItemTargetAfterPrune,
            _options.MaxRetainedScreenshots,
            sessionId);
    }

    private static double DefaultMonotonicSeconds() =>
        Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency;

    /// <summary>
    /// Predicts the exact <c>(Width, Height, DisplayPointsPerPixel)</c> that <c>ScreenCaptureService</c>
    /// and <c>AgentSession.SyncTransportPictureGeometryIfNeeded</c> will compute for a display, so cold-start
    /// Tier-1 KV Cache warmup matches Turn 1's system instructions byte-for-byte before the first screenshot (PR #49).
    /// </summary>
    public static (int Width, int Height, double DisplayPointsPerPixel)? PredictPictureGeometry(
        double displayWidth,
        double displayHeight,
        int captureMaxWidth)
    {
        if (!double.IsFinite(displayWidth) || !double.IsFinite(displayHeight) ||
            displayWidth < 320.0 || displayHeight < 180.0)
        {
            return null;
        }

        int clampedMaxW = Math.Clamp(captureMaxWidth, SkydiveEnvConfig.MinCaptureMaxWidth, SkydiveEnvConfig.MaxCaptureMaxWidth);
        double scale = Math.Min(1.0, clampedMaxW / Math.Max(displayWidth, displayHeight));
        int w = Math.Max(1, (int)Math.Round(displayWidth * scale));
        int h = Math.Max(1, (int)Math.Round(displayHeight * scale));
        double ppp = Math.Round((displayWidth / w) * 100.0) / 100.0;
        return (w, h, Math.Max(0.05, ppp));
    }

    public TerraClientOptions Options => _options;
    public ReplyActionOrder? DefaultReplyActionOrder => _options.ReplyActionOrder;
    public ReplyActionOrder EffectiveReplyActionOrder { get { lock (_turnGate) return _replyActionOrder; } }
    public TerraConversationWindow Window => _window;
    public int SyncedPictureWidth => _syncedPictureWidth;
    public int SyncedPictureHeight => _syncedPictureHeight;
    public double SyncedPointsPerPixel => _syncedPointsPerPixel;
    public string CurrentInstructions { get { lock (_turnGate) return _currentInstructions; } }
    public string? CurrentFrozenMemorySnapshot { get { lock (_turnGate) return _frozenMemorySnapshot; } }
    public string? CurrentReasoningEffort { get { lock (_turnGate) return _reasoningEffort; } }
    public int PrewarmExecutionCount { get { lock (_turnGate) return _prewarmRunCount; } }
    public int KvWarmupExecutionCount { get { lock (_turnGate) return _kvWarmupRunCount; } }
    public int VisualKvWarmupExecutionCount { get { lock (_turnGate) return _visualKvWarmupRunCount; } }
    public bool IsVisualKvWarmupInFlight { get { lock (_turnGate) return _visualKvWarmupTask is not null; } }
    public bool HasCompletedRealTurnInConversation { get { lock (_turnGate) return _completedRealTurnInConversation; } }
    public bool SupportsSpeculativeResponses => true;
    internal bool HasActiveHttpClientForTesting { get { lock (_turnGate) return _client is not null; } }
    internal bool HasPendingSpeculativeResponseForTesting { get { lock (_turnGate) return _activeSpeculativeEntry is not null; } }
    internal ulong ActiveStreamGenerationForTesting { get { lock (_turnGate) return _activeStreamGeneration; } }

    public ulong? ReserveResponseGeneration() => NextGeneration();

    private ulong NextGeneration()
    {
        ulong next = unchecked((ulong)Interlocked.Increment(ref _generationCounter));
        if (next == 0)
            next = unchecked((ulong)Interlocked.Increment(ref _generationCounter));
        return next;
    }

    public bool MatchesSyncedPictureGeometry(
        int pictureWidth,
        int pictureHeight,
        double displayPointsPerPixel,
        CursorSpeedPreset cursorSpeedPreset)
    {
        lock (_turnGate)
        {
            if (_syncedPictureWidth <= 0 || _syncedPictureHeight <= 0)
                return true;
            return _syncedPictureWidth == Math.Max(1, pictureWidth) &&
                   _syncedPictureHeight == Math.Max(1, pictureHeight) &&
                   Math.Abs(_syncedPointsPerPixel - displayPointsPerPixel) < 0.01 &&
                   _syncedCursorSpeedPreset == cursorSpeedPreset;
        }
    }

    public bool HasCompletedRealTurnForCurrentPrefix()
    {
        lock (_turnGate)
            return _kvWarmupCompletedRealTurnPrefixes.Contains(CurrentKvWarmupPrefixKeyLocked());
    }

    public bool ShouldAutoRewarmAfterInstructionChange()
    {
        lock (_turnGate)
        {
            return !_disposed &&
                   !_isExplicitlyDisconnected &&
                   !_completedRealTurnInConversation &&
                   _window.ItemCount == 0 &&
                   !_isPreparingResponse &&
                   _activeTurnCts is null;
        }
    }

    public void SetReasoningEffort(string? effort)
    {
        string? normalized = NormalizeReasoningEffort(effort);
        CancellationTokenSource? toCancel = null;
        CancellationTokenSource? visualToCancel = null;
        CancellationTokenSource? specToCancel = null;
        List<CancellationTokenSource>? rollbackCancels = null;
        List<(ModelTokenUsage Usage, string? ReasoningEffort, int RetainedImages)>? abortedUsages = null;
        lock (_turnGate)
        {
            if (string.Equals(normalized, _reasoningEffort, StringComparison.Ordinal))
                return;
            // PR #111 P0 fix: restore any awaiting pre-adoption promotion BEFORE bumping _conversationStateVersion!
            specToCancel = DetachUnpromotedSpeculativeLocked(out rollbackCancels, out abortedUsages);
            _reasoningEffort = normalized;
            unchecked { _conversationStateVersion++; }
            KvWarmupPrefixKey curPrefix = CurrentKvWarmupPrefixKeyLocked();
            if (_kvWarmupInFlightPrefix is { } inFlight && inFlight != curPrefix)
                toCancel = DetachKvWarmupLocked();
            if (_visualKvWarmupInFlightKey is { } inFlightVisual &&
                !string.Equals(inFlightVisual.PrefixKey.ReasoningEffort, curPrefix.ReasoningEffort, StringComparison.Ordinal))
                visualToCancel = DetachVisualKvWarmupLocked();
        }
        TryCancel(specToCancel);
        CancelAll(rollbackCancels);
        EmitAbortedSpeculativeUsages(abortedUsages);
        TryCancelAndDispose(toCancel);
        TryCancel(visualToCancel);
    }

    public void SetInstructions(string instructions) =>
        _ = SetInstructionsCheckingChange(instructions);

    public bool SetInstructionsCheckingChange(string instructions)
    {
        string next = instructions ?? string.Empty;
        CancellationTokenSource? toCancel = null;
        CancellationTokenSource? visualToCancel = null;
        CancellationTokenSource? specToCancel = null;
        List<CancellationTokenSource>? rollbackCancels = null;
        List<(ModelTokenUsage Usage, string? ReasoningEffort, int RetainedImages)>? abortedUsages = null;
        bool changed;
        lock (_turnGate)
        {
            if (string.Equals(next, _currentInstructions, StringComparison.Ordinal))
                return false;
            // PR #111 P0 fix: restore any awaiting pre-adoption promotion BEFORE bumping _conversationStateVersion!
            specToCancel = DetachUnpromotedSpeculativeLocked(out rollbackCancels, out abortedUsages);
            _currentInstructions = next;
            unchecked { _conversationStateVersion++; }
            _window.InvalidateChain();
            changed = true;
            KvWarmupPrefixKey curPrefix = CurrentKvWarmupPrefixKeyLocked();
            if (_kvWarmupInFlightPrefix is { } inFlight && inFlight != curPrefix)
                toCancel = DetachKvWarmupLocked();
            if (_visualKvWarmupInFlightKey is not null)
                visualToCancel = DetachVisualKvWarmupLocked();
        }
        TryCancel(specToCancel);
        CancelAll(rollbackCancels);
        EmitAbortedSpeculativeUsages(abortedUsages);
        TryCancelAndDispose(toCancel);
        TryCancel(visualToCancel);
        return changed;
    }

    public async Task ConnectAsync(CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _ = await _connection.GetWebSocketAuthHeadersAsync(ct).ConfigureAwait(false);
        lock (_turnGate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _isExplicitlyDisconnected = false;
            if (_streamExecutorOverride is null)
                _ = EnsureHttpClientLocked();
        }
    }

    public void Disconnect()
    {
        CancellationTokenSource? turnToCancel;
        CancellationTokenSource? specToCancel;
        List<CancellationTokenSource>? rollbackCancels;
        List<(ModelTokenUsage Usage, string? ReasoningEffort, int RetainedImages)>? abortedUsages;
        CancellationTokenSource? prewarmToCancel;
        CancellationTokenSource? kvToCancel;
        CancellationTokenSource? visualToCancel;
        HttpClient? clientToDispose;
        HttpMessageHandler? liveHandlerToDispose;

        lock (_turnGate)
        {
            _isExplicitlyDisconnected = true;
            _isPreparingResponse = false;
            _uncommittedZeroActionRollback = null;
            specToCancel = DetachUnpromotedSpeculativeLocked(out rollbackCancels, out abortedUsages);
            _activeStreamGeneration = NextGeneration();
            _activePromotedSpeculativeId = null;
            turnToCancel = _activeTurnCts;
            _activeTurnCts = null;
            prewarmToCancel = DetachPrewarmConnectionLocked();
            kvToCancel = DetachKvWarmupLocked();
            visualToCancel = DetachVisualKvWarmupLocked();
            _lastConnectionActivityAt = null;
            _window.InvalidateChain();
            clientToDispose = _client;
            _client = null;
            liveHandlerToDispose = _ownedLiveHandler;
            _ownedLiveHandler = null;
        }

        TryCancel(specToCancel);
        TryCancel(turnToCancel);
        CancelAll(rollbackCancels);
        EmitAbortedSpeculativeUsages(abortedUsages);
        TryCancelAndDispose(prewarmToCancel);
        TryCancelAndDispose(kvToCancel);
        TryCancel(visualToCancel);
        try { clientToDispose?.Dispose(); } catch { }
        try { liveHandlerToDispose?.Dispose(); } catch { }
    }

    public void Dispose()
    {
        lock (_turnGate)
        {
            if (_disposed)
                return;
            _disposed = true;
        }
        Disconnect();
    }

    public void ResetConversation() => ResetConversation(rotateCacheKey: false);

    public void ResetConversation(bool rotateCacheKey)
    {
        CancelInFlightTurn();
        CancellationTokenSource? kvToCancel = null;
        CancellationTokenSource? visualToCancel = null;
        CancellationTokenSource? specToCancel = null;
        List<CancellationTokenSource>? rollbackCancels = null;
        List<(ModelTokenUsage Usage, string? ReasoningEffort, int RetainedImages)>? abortedUsages = null;
        lock (_turnGate)
        {
            _isExplicitlyDisconnected = false;
            _uncommittedZeroActionRollback = null;
            specToCancel = DetachUnpromotedSpeculativeLocked(out rollbackCancels, out abortedUsages);
            visualToCancel = DetachVisualKvWarmupLocked();
            _visualKvWarmupLastWarmedAt.Clear();
            _visualKvWarmupLastAttempt = null;
            _window.Clear(rotateCacheKey);
            unchecked { _conversationStateVersion++; }
            _completedRealTurnInConversation = false;
            if (rotateCacheKey &&
                _kvWarmupInFlightPrefix is { } inFlightRotate &&
                inFlightRotate != CurrentKvWarmupPrefixKeyLocked())
            {
                kvToCancel = DetachKvWarmupLocked();
            }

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
                        userCustomInstructions: _userCustomInstructions,
                        includeVoiceAdmissionRules: _includeVoiceAdmissionRules,
                        replyActionOrder: _replyActionOrder);
                    if (kvToCancel is null &&
                        _kvWarmupInFlightPrefix is { } inFlightMem &&
                        inFlightMem != CurrentKvWarmupPrefixKeyLocked())
                    {
                        kvToCancel = DetachKvWarmupLocked();
                    }
                }
            }
        }
        TryCancel(specToCancel);
        CancelAll(rollbackCancels);
        EmitAbortedSpeculativeUsages(abortedUsages);
        TryCancelAndDispose(kvToCancel);
        TryCancel(visualToCancel);
    }

    public void SyncSystemPromptOptions(ReplyActionOrder replyActionOrder, bool includeVoiceAdmissionRules)
    {
        CancellationTokenSource? kvToCancel = null;
        CancellationTokenSource? visualToCancel = null;
        CancellationTokenSource? specToCancel = null;
        List<CancellationTokenSource>? rollbackCancels = null;
        List<(ModelTokenUsage Usage, string? ReasoningEffort, int RetainedImages)>? abortedUsages = null;
        lock (_turnGate)
        {
            if (_replyActionOrder == replyActionOrder && _includeVoiceAdmissionRules == includeVoiceAdmissionRules)
                return;
            _replyActionOrder = replyActionOrder;
            _includeVoiceAdmissionRules = includeVoiceAdmissionRules;
            if (_managesSystemPrompt)
            {
                int width = _syncedPictureWidth > 0 ? _syncedPictureWidth : SkydiveEnvConfig.DefaultCaptureMaxWidth;
                int height = _syncedPictureHeight > 0 ? _syncedPictureHeight : (int)Math.Round(width * 9.0 / 16.0);
                string updated = SkydiveWireProtocol.Default.BuildSystemPrompt(
                    SkydiveWireProtocol.Default.SupportedToolNames,
                    width,
                    height,
                    visibleOverlaysSummary: null,
                    memorySnapshot: _frozenMemorySnapshot,
                    userCustomInstructions: _userCustomInstructions,
                    includeVoiceAdmissionRules: _includeVoiceAdmissionRules,
                    replyActionOrder: _replyActionOrder);
                if (!string.Equals(updated, _currentInstructions, StringComparison.Ordinal))
                {
                    specToCancel = DetachUnpromotedSpeculativeLocked(out rollbackCancels, out abortedUsages);
                    _currentInstructions = updated;
                    unchecked { _conversationStateVersion++; }
                    _window.InvalidateChain();
                    if (_kvWarmupInFlightPrefix is { } inFlight && inFlight != CurrentKvWarmupPrefixKeyLocked())
                        kvToCancel = DetachKvWarmupLocked();
                    if (_visualKvWarmupInFlightKey is not null)
                        visualToCancel = DetachVisualKvWarmupLocked();
                }
            }
        }
        TryCancel(specToCancel);
        CancelAll(rollbackCancels);
        EmitAbortedSpeculativeUsages(abortedUsages);
        TryCancelAndDispose(kvToCancel);
        TryCancel(visualToCancel);
    }

    public int? SyncPictureGeometry(
        int pictureWidth,
        int pictureHeight,
        double displayPointsPerPixel,
        CursorSpeedPreset cursorSpeedPreset)
    {
        _ = SyncPictureGeometryCheckingChange(pictureWidth, pictureHeight, displayPointsPerPixel, cursorSpeedPreset, out int? chars);
        return chars;
    }

    public bool SyncPictureGeometryCheckingChange(
        int pictureWidth,
        int pictureHeight,
        double displayPointsPerPixel,
        CursorSpeedPreset cursorSpeedPreset,
        out int? promptChars)
    {
        CancellationTokenSource? kvToCancel = null;
        CancellationTokenSource? visualToCancel = null;
        CancellationTokenSource? specToCancel = null;
        List<CancellationTokenSource>? rollbackCancels = null;
        List<(ModelTokenUsage Usage, string? ReasoningEffort, int RetainedImages)>? abortedUsages = null;
        bool changed = false;
        lock (_turnGate)
        {
            _syncedPictureWidth = Math.Max(1, pictureWidth);
            _syncedPictureHeight = Math.Max(1, pictureHeight);
            _syncedPointsPerPixel = displayPointsPerPixel;
            _syncedCursorSpeedPreset = cursorSpeedPreset;
            if (_managesSystemPrompt)
            {
                string updated = SkydiveWireProtocol.Default.BuildSystemPrompt(
                    SkydiveWireProtocol.Default.SupportedToolNames,
                    _syncedPictureWidth,
                    _syncedPictureHeight,
                    visibleOverlaysSummary: null,
                    memorySnapshot: _frozenMemorySnapshot,
                    userCustomInstructions: _userCustomInstructions,
                    includeVoiceAdmissionRules: _includeVoiceAdmissionRules,
                    replyActionOrder: _replyActionOrder);
                if (!string.Equals(updated, _currentInstructions, StringComparison.Ordinal))
                {
                    // PR #111 P0 fix: restore any awaiting pre-adoption promotion BEFORE bumping _conversationStateVersion!
                    specToCancel = DetachUnpromotedSpeculativeLocked(out rollbackCancels, out abortedUsages);
                    _currentInstructions = updated;
                    unchecked { _conversationStateVersion++; }
                    _window.InvalidateChain();
                    changed = true;
                    if (_kvWarmupInFlightPrefix is { } inFlight && inFlight != CurrentKvWarmupPrefixKeyLocked())
                        kvToCancel = DetachKvWarmupLocked();
                    if (_visualKvWarmupInFlightKey is not null)
                        visualToCancel = DetachVisualKvWarmupLocked();
                }
            }
            promptChars = _currentInstructions.Length;
        }
        TryCancel(specToCancel);
        CancelAll(rollbackCancels);
        EmitAbortedSpeculativeUsages(abortedUsages);
        TryCancelAndDispose(kvToCancel);
        TryCancel(visualToCancel);
        return changed;
    }

    public void CancelKvWarmup()
    {
        CancellationTokenSource? toCancel;
        lock (_turnGate)
            toCancel = DetachKvWarmupLocked();
        TryCancelAndDispose(toCancel);
    }

    public void CancelVisualKvWarmup()
    {
        CancellationTokenSource? toCancel;
        lock (_turnGate)
            toCancel = DetachVisualKvWarmupLocked();
        TryCancel(toCancel);
    }

    private void CancelVisualKvWarmupIfMatching(ulong expectedGeneration, CancellationTokenSource? expectedCts)
    {
        CancellationTokenSource? toCancel = null;
        lock (_turnGate)
        {
            if (_visualKvWarmupGeneration == expectedGeneration &&
                (expectedCts is null || ReferenceEquals(_visualKvWarmupCts, expectedCts)))
            {
                toCancel = DetachVisualKvWarmupLocked();
            }
        }
        TryCancel(toCancel ?? expectedCts);
    }

    public void CancelPrewarmTasks() => CancelPrewarmTasks(includeVisualWarmup: true);

    public void CancelTextAndConnectionPrewarms() => CancelPrewarmTasks(includeVisualWarmup: false);

    internal void CancelPrewarmTasks(bool includeVisualWarmup)
    {
        CancellationTokenSource? prewarmToCancel;
        CancellationTokenSource? kvToCancel;
        CancellationTokenSource? visualToCancel = null;
        lock (_turnGate)
        {
            prewarmToCancel = DetachPrewarmConnectionLocked();
            kvToCancel = DetachKvWarmupLocked();
            if (includeVisualWarmup)
                visualToCancel = DetachVisualKvWarmupLocked();
        }
        TryCancelAndDispose(prewarmToCancel);
        TryCancelAndDispose(kvToCancel);
        TryCancel(visualToCancel);
    }

    /// <summary>
    /// Builds the isolated 1-token Tier-1 KV Cache warmup JSON payload matching the exact
    /// <c>(model, instructions, prompt_cache_key, reasoning)</c> prefix sent by real user turns,
    /// with <c>store: false</c>, <c>stream: false</c>, <c>max_output_tokens: 16</c>, and zero screenshots (PR #49).
    /// </summary>
    public Dictionary<string, object> BuildKvWarmupRequestPayload()
    {
        lock (_turnGate)
            return BuildKvWarmupRequestPayloadLocked();
    }

    internal byte[] BuildRequestBodyForTesting(string? instructions = null, bool useDeltaChain = false, string? reasoningEffort = null)
    {
        lock (_turnGate)
        {
            string effectiveInstructions = string.IsNullOrEmpty(instructions) ? _currentInstructions : instructions;
            string? effectiveEffort = NormalizeReasoningEffort(reasoningEffort ?? _reasoningEffort ?? _options.DefaultReasoningEffort);
            return BuildRequestBodyLocked(effectiveInstructions, useDeltaChain, effectiveEffort);
        }
    }

    /// <summary>
    /// Runs an isolated, non-mutating 1-token Tier-1 KV Prompt Cache warmup on <c>/openai/v1/responses</c>
    /// (<c>store: false</c>, <c>stream: false</c>, <c>max_output_tokens: 16</c>, zero images) sharing the exact same
    /// pooled <see cref="HttpClient"/>, <c>model</c>, <c>instructions</c>, <c>prompt_cache_key</c>, and <c>reasoning</c>
    /// as real user turns (aligned 1:1 with macOS PR #49 <c>TerraResponsesClient.prewarmKVCache</c>).
    /// </summary>
    public async Task<TerraKvWarmupOutcome> PrewarmKvCacheAsync(
        double maxIdleSeconds = DefaultKvWarmupMaxIdleSeconds,
        CancellationToken ct = default)
    {
        if (ct.IsCancellationRequested)
        {
            LogKvWarmupSkipped("cancelled");
            return TerraKvWarmupOutcome.Cancelled;
        }

        Task<TerraKvWarmupOutcome> taskToAwait;
        Guid waiterId;
        ulong targetGeneration;
        bool coalesced = false;
        CancellationTokenSource? replacedCts = null;

        lock (_turnGate)
        {
            if (_rateLimitGate.IsCoolingDown)
            {
                LogKvWarmupSkipped(TerraKvWarmupOutcome.RateLimited.ToWireReason());
                return TerraKvWarmupOutcome.RateLimited;
            }
            if (_isExplicitlyDisconnected || _disposed)
            {
                LogKvWarmupSkipped("disconnected");
                return TerraKvWarmupOutcome.Disconnected;
            }
            if (!_options.KvWarmupEnabled)
            {
                LogKvWarmupSkipped("disabled");
                return TerraKvWarmupOutcome.SkippedDisabled;
            }
            if (_kvWarmupExecutorOverride is null &&
                !(_allowKvWarmupWithCustomHandler && _hasCustomHttpHandler) &&
                (TelemetryLogger.IsRunningUnderTestHarness || _streamExecutorOverride is not null))
            {
                LogKvWarmupSkipped("xctest_disabled");
                return TerraKvWarmupOutcome.SkippedTestHarness;
            }
            if (_isPreparingResponse || _activeTurnCts is not null)
            {
                LogKvWarmupSkipped("active_turn");
                return TerraKvWarmupOutcome.SkippedActiveTurn;
            }
            if (_visualKvWarmupTask is not null)
            {
                LogKvWarmupSkipped("in_flight");
                return TerraKvWarmupOutcome.CoalescedInFlight;
            }

            KvWarmupPrefixKey prefixKey = CurrentKvWarmupPrefixKeyLocked();
            if (_kvWarmupCompletedRealTurnPrefixes.Contains(prefixKey))
            {
                LogKvWarmupSkipped("real_turn_completed");
                return TerraKvWarmupOutcome.SkippedRealTurnCompleted;
            }

            double now = _nowProvider();
            if (_kvWarmupLastWarmedAt.TryGetValue(prefixKey, out double last) &&
                maxIdleSeconds > 0 &&
                (now - last) < maxIdleSeconds)
            {
                LogKvWarmupSkipped("already_warm");
                return TerraKvWarmupOutcome.SkippedCooldown;
            }

            if (_kvWarmupTask is { } existing && _kvWarmupInFlightPrefix == prefixKey)
            {
                targetGeneration = _kvWarmupGeneration;
                waiterId = Guid.NewGuid();
                _kvWarmupWaiters.Add(waiterId);
                taskToAwait = existing;
                coalesced = true;
            }
            else
            {
                if (_kvWarmupTask is not null)
                    replacedCts = DetachKvWarmupLocked();

                targetGeneration = ++_kvWarmupGeneration;
                waiterId = Guid.NewGuid();
                var warmupCts = new CancellationTokenSource();
                CancellationToken warmupToken = warmupCts.Token;
                _kvWarmupCts = warmupCts;
                _kvWarmupInFlightPrefix = prefixKey;
                _kvWarmupWaiters.Clear();
                _kvWarmupWaiters.Add(waiterId);
                double startedAt = _nowProvider();
                taskToAwait = Task.Run(() => PerformKvWarmupAsync(prefixKey, targetGeneration, startedAt, warmupToken));
                _kvWarmupTask = taskToAwait;
            }
        }

        TryCancel(replacedCts);
        if (coalesced)
            LogKvWarmupSkipped("in_flight");

        try
        {
            TerraKvWarmupOutcome outcome = await taskToAwait.WaitAsync(ct).ConfigureAwait(false);
            RemoveKvWarmupWaiter(waiterId, targetGeneration, cancelIfEmpty: false);
            return ct.IsCancellationRequested ? TerraKvWarmupOutcome.Cancelled : outcome;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            RemoveKvWarmupWaiter(waiterId, targetGeneration, cancelIfEmpty: true);
            return TerraKvWarmupOutcome.Cancelled;
        }
    }

    private async Task<TerraKvWarmupOutcome> PerformKvWarmupAsync(
        KvWarmupPrefixKey prefixKey,
        ulong generation,
        double startedAt,
        CancellationToken warmupToken)
    {
        try
        {
            if (TryCheckKvWarmupAbort(generation, prefixKey, checkPrefix: false, warmupToken, out TerraKvWarmupOutcome abortEarly))
            {
                LogKvWarmupSkipped(abortEarly.ToWireReason(), startedAt);
                return abortEarly;
            }

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(warmupToken);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(15));
            var token = timeoutCts.Token;

            Uri warmupUri = _prewarmConnection.ResponsesUri;
            var authHeaders = await _prewarmConnection.GetWebSocketAuthHeadersForTargetAsync(warmupUri, token).ConfigureAwait(false);

            if (TryCheckKvWarmupAbort(generation, prefixKey, checkPrefix: true, warmupToken, out TerraKvWarmupOutcome abortPostAuth))
            {
                LogKvWarmupSkipped(abortPostAuth.ToWireReason(), startedAt);
                return abortPostAuth;
            }

            byte[] bodyBytes;
            HttpClient? httpClient = null;
            lock (_turnGate)
            {
                if (_isExplicitlyDisconnected || _disposed)
                {
                    LogKvWarmupSkipped("disconnected", startedAt);
                    return TerraKvWarmupOutcome.Disconnected;
                }
                if (_isPreparingResponse || _activeTurnCts is not null)
                {
                    LogKvWarmupSkipped("active_turn", startedAt);
                    return TerraKvWarmupOutcome.SkippedActiveTurn;
                }
                if (_kvWarmupGeneration != generation || CurrentKvWarmupPrefixKeyLocked() != prefixKey)
                {
                    LogKvWarmupSkipped("cancelled", startedAt);
                    return TerraKvWarmupOutcome.Cancelled;
                }

                bodyBytes = JsonSerializer.SerializeToUtf8Bytes(BuildKvWarmupRequestPayloadLocked());
                if (_kvWarmupExecutorOverride is null)
                    httpClient = EnsureHttpClientLocked();
            }

            using var request = new HttpRequestMessage(HttpMethod.Post, warmupUri);
            ApplyAuthHeaders(request, authHeaders);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            request.Content = new ByteArrayContent(bodyBytes);
            request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");

            if (_rateLimitGate.IsCoolingDown)
            {
                LogKvWarmupSkipped(TerraKvWarmupOutcome.RateLimited.ToWireReason(), startedAt);
                return TerraKvWarmupOutcome.RateLimited;
            }

            string responseBody;
            int statusCode;
            double? headerRetryAfter = null;
            if (_kvWarmupExecutorOverride is not null)
            {
                (responseBody, statusCode) = await _kvWarmupExecutorOverride(request, token).ConfigureAwait(false);
            }
            else
            {
                using var resp = await httpClient!.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token)
                    .ConfigureAwait(false);
                statusCode = (int)resp.StatusCode;
                if (resp.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                    _prewarmConnection.NotifyAuthRejected(AzureConnection.TryExtractBearerToken(request));
                if (statusCode == 429)
                {
                    headerRetryAfter = TerraRateLimitGate.ExtractRetryAfterSeconds(resp);
                    _rateLimitGate.Arm(headerRetryAfter);
                }
                responseBody = await ReadBoundedStringAsync(resp.Content, 16_384, token).ConfigureAwait(false);
            }

            if (statusCode == 429)
            {
                double? bodyHint = TerraRateLimitGate.ExtractRetryAfterSeconds(null, responseBody);
                double? combined = headerRetryAfter is { } h && bodyHint is { } b ? Math.Max(h, b) : (headerRetryAfter ?? bodyHint);
                _rateLimitGate.Arm(combined);
            }

            if (TryCheckKvWarmupAbort(generation, prefixKey, checkPrefix: false, warmupToken, out TerraKvWarmupOutcome abortPostSend))
            {
                LogKvWarmupSkipped(abortPostSend.ToWireReason(), startedAt);
                return abortPostSend;
            }

            double finishedAt = _nowProvider();
            int elapsedMs = Math.Max(0, (int)Math.Round((finishedAt - startedAt) * 1000.0));
            if (statusCode is < 200 or >= 300)
            {
                string detail = FormatHttpErrorDetail(responseBody, statusCode);
                _telemetry.RecordEvent("terra.kv_warmup_done", 0, new Dictionary<string, object?>
                {
                    ["status_code"] = statusCode,
                    ["elapsed_ms"] = elapsedMs,
                    ["duration_ms"] = elapsedMs,
                    ["input_tokens"] = 0,
                    ["cached_tokens"] = 0,
                    ["output_tokens"] = 0,
                    ["error"] = Truncate(detail, 200)
                });
                return TerraKvWarmupOutcome.Failed;
            }

            ModelTokenUsage? usage = ParseNonStreamingUsage(responseBody);
            lock (_turnGate)
                RecordKvWarmupSuccessLocked(prefixKey, finishedAt);

            _telemetry.RecordEvent("terra.kv_warmup_done", 0, new Dictionary<string, object?>
            {
                ["status_code"] = statusCode,
                ["elapsed_ms"] = elapsedMs,
                ["duration_ms"] = elapsedMs,
                ["input_tokens"] = usage?.InputTokens ?? 0,
                ["cached_tokens"] = usage?.CachedTokens ?? 0,
                ["output_tokens"] = usage?.OutputTokens ?? 0
            });
            return TerraKvWarmupOutcome.Warmed;
        }
        catch (OperationCanceledException) when (warmupToken.IsCancellationRequested)
        {
            LogKvWarmupSkipped("cancelled", startedAt);
            return TerraKvWarmupOutcome.Cancelled;
        }
        catch (Exception ex)
        {
            double finishedAt = _nowProvider();
            int elapsedMs = Math.Max(0, (int)Math.Round((finishedAt - startedAt) * 1000.0));
            _telemetry.RecordEvent("terra.kv_warmup_done", 0, new Dictionary<string, object?>
            {
                ["status_code"] = 0,
                ["elapsed_ms"] = elapsedMs,
                ["duration_ms"] = elapsedMs,
                ["input_tokens"] = 0,
                ["cached_tokens"] = 0,
                ["output_tokens"] = 0,
                ["error"] = Truncate(ex.Message, 200)
            });
            return TerraKvWarmupOutcome.Failed;
        }
        finally
        {
            ClearKvWarmupTaskIfMatching(generation);
        }
    }

    private bool TryCheckKvWarmupAbort(
        ulong generation,
        KvWarmupPrefixKey prefixKey,
        bool checkPrefix,
        CancellationToken warmupToken,
        out TerraKvWarmupOutcome outcome)
    {
        if (warmupToken.IsCancellationRequested)
        {
            outcome = TerraKvWarmupOutcome.Cancelled;
            return true;
        }
        lock (_turnGate)
        {
            if (_kvWarmupGeneration != generation || (checkPrefix && CurrentKvWarmupPrefixKeyLocked() != prefixKey))
            {
                outcome = TerraKvWarmupOutcome.Cancelled;
                return true;
            }
            if (_isExplicitlyDisconnected || _disposed)
            {
                outcome = TerraKvWarmupOutcome.Disconnected;
                return true;
            }
            if (_isPreparingResponse || _activeTurnCts is not null)
            {
                outcome = TerraKvWarmupOutcome.SkippedActiveTurn;
                return true;
            }
        }
        outcome = TerraKvWarmupOutcome.Warmed;
        return false;
    }

    internal byte[] BuildVisualKvWarmupRequestBodyForTesting(
        byte[] jpegData,
        string? instructions = null,
        string? reasoningEffort = null)
    {
        lock (_turnGate)
            return BuildVisualKvWarmupRequestBodyLocked(jpegData, instructions, reasoningEffort);
    }

    private byte[] BuildVisualKvWarmupRequestBodyLocked(
        byte[] jpegData,
        string? instructions,
        string? reasoningEffort = null)
    {
        // PR #168 Playbook A subtraction #2 + P1 #1: Clone formal window, append uncaptioned image + probe text,
        // preserve identical watermark-prune & previous_response_id chain decision, and serialize via the SINGLE
        // shared BuildRequestBodyForWindow serializer with store=false, stream=false, max_output_tokens=16.
        TerraConversationWindow snapshotWindow = _window.CloneSnapshot();
        snapshotWindow.AppendUserTurn(
            KvWarmupProbeText,
            [new FrameAttachment(jpegData, 1, 1, string.Empty)],
            isContinuation: false,
            _options.ImageDetail);

        bool useDeltaChain = _options.EnableChaining &&
                             !string.IsNullOrEmpty(snapshotWindow.PreviousResponseId) &&
                             !snapshotWindow.ChainInvalidated;

        string effectiveInstructions = string.IsNullOrEmpty(instructions) ? _currentInstructions : instructions;
        string? effectiveEffort = NormalizeReasoningEffort(reasoningEffort ?? _reasoningEffort ?? _options.DefaultReasoningEffort);
        return BuildRequestBodyForWindow(
            snapshotWindow,
            effectiveInstructions,
            useDeltaChain,
            effectiveEffort,
            streamOverride: false,
            storeOverride: false,
            maxOutputTokensOverride: KvWarmupMaxOutputTokens);
    }

    private static string CanonicalResponsesTargetKey(Uri uri) =>
        SkydiveEnvConfig.NormalizeEndpointComparisonKey(uri.AbsoluteUri) ?? uri.AbsoluteUri.ToLowerInvariant();

    private VisualKvWarmupKey CurrentVisualKvWarmupKeyLocked(string? instructions, string frameHash, Uri? targetUri = null)
    {
        string effectiveInstructions = string.IsNullOrEmpty(instructions) ? _currentInstructions : instructions;
        string? effectiveEffort = NormalizeReasoningEffort(_reasoningEffort ?? _options.DefaultReasoningEffort);
        KvWarmupPrefixKey prefix = BuildPrefixKey(effectiveInstructions, _window.PromptCacheKey, effectiveEffort);
        string? prevRespId = _options.EnableChaining && !_window.ChainInvalidated ? _window.PreviousResponseId : null;
        string resourceKey = CanonicalResponsesTargetKey(targetUri ?? _prewarmConnection.ResponsesUri);
        return new VisualKvWarmupKey(
            prefix,
            prevRespId,
            _conversationStateVersion,
            _options.ImageDetail,
            frameHash,
            resourceKey);
    }

    public Task<TerraKvWarmupOutcome> PrewarmVisualKvCacheAsync(
        byte[] jpegData,
        string? frameHash = null,
        string? instructions = null,
        CancellationToken ct = default,
        CancellationToken hardRevocationToken = default) =>
        PrewarmVisualKvCacheAsync(
            jpegData,
            frameHash,
            instructions,
            DefaultVisualKvWarmupDedupSeconds,
            DefaultVisualKvWarmupMinIntervalSeconds,
            ct,
            hardRevocationToken);

    /// <summary>
    /// Runs an isolated, non-mutating visual KV Prompt Cache warmup on <c>/openai/v1/responses</c>
    /// (<c>store: false</c>, <c>stream: false</c>, <c>max_output_tokens: 16</c>) for a static speech-start
    /// screenshot sharing a byte-for-byte identical prefix through <c>input_image</c> with the next formal or
    /// speculative user turn (macOS PR #168 + Playbook A P1 #1/#4 + R1 P1 #1).
    /// </summary>
    public async Task<TerraKvWarmupOutcome> PrewarmVisualKvCacheAsync(
        byte[] jpegData,
        string? frameHash,
        string? instructions,
        double dedupSeconds,
        double minIntervalSeconds,
        CancellationToken ct = default,
        CancellationToken hardRevocationToken = default)
    {
        if (jpegData is not { Length: > 0 } || jpegData.Length > MaxImageBytes)
        {
            LogVisualKvWarmupSkipped("empty_image");
            return TerraKvWarmupOutcome.Failed;
        }
        if (ct.IsCancellationRequested || hardRevocationToken.IsCancellationRequested)
        {
            LogVisualKvWarmupSkipped("cancelled");
            return TerraKvWarmupOutcome.Cancelled;
        }

        string resolvedHash = string.IsNullOrWhiteSpace(frameHash) ? Sha256Hex(jpegData) : frameHash.Trim();

        Task<TerraKvWarmupOutcome> taskToAwait;
        Guid waiterId;
        ulong targetGeneration;
        bool coalesced = false;
        CancellationTokenSource? coalescedTargetCts = null;
        CancellationTokenSource? replacedVisualCts = null;
        CancellationTokenSource? textKvToCancel = null;
        CancellationTokenSource? prewarmToCancel = null;

        lock (_turnGate)
        {
            if (hardRevocationToken.IsCancellationRequested || ct.IsCancellationRequested)
            {
                LogVisualKvWarmupSkipped("cancelled");
                return TerraKvWarmupOutcome.Cancelled;
            }
            if (_rateLimitGate.IsCoolingDown)
            {
                LogVisualKvWarmupSkipped(TerraKvWarmupOutcome.RateLimited.ToWireReason());
                return TerraKvWarmupOutcome.RateLimited;
            }
            if (_isExplicitlyDisconnected || _disposed)
            {
                LogVisualKvWarmupSkipped("disconnected");
                return TerraKvWarmupOutcome.Disconnected;
            }
            if (!_options.VisualKvWarmupEnabled)
            {
                LogVisualKvWarmupSkipped("disabled");
                return TerraKvWarmupOutcome.SkippedDisabled;
            }
            if (_kvWarmupExecutorOverride is null &&
                !(_allowKvWarmupWithCustomHandler && _hasCustomHttpHandler) &&
                (TelemetryLogger.IsRunningUnderTestHarness || _streamExecutorOverride is not null))
            {
                LogVisualKvWarmupSkipped("xctest_disabled");
                return TerraKvWarmupOutcome.SkippedTestHarness;
            }
            if (_isPreparingResponse || _activeTurnCts is not null)
            {
                LogVisualKvWarmupSkipped("active_turn");
                return TerraKvWarmupOutcome.SkippedActiveTurn;
            }

            // R3 P2 #1/#2: Verify target resource & PreviousResponseUri BEFORE detaching any in-flight text KV or HEAD prewarm!
            Uri visualWarmupUri = _prewarmConnection.ResponsesUri;
            if (IsCrossResourceVisualWarmupLocked(visualWarmupUri))
            {
                LogVisualKvWarmupSkipped("cross_resource_prewarm");
                return TerraKvWarmupOutcome.SkippedDisabled;
            }

            VisualKvWarmupKey visualKey = CurrentVisualKvWarmupKeyLocked(instructions, resolvedHash, visualWarmupUri);
            double now = _nowProvider();
            if (_visualKvWarmupLastWarmedAt.TryGetValue(visualKey, out double last) &&
                dedupSeconds > 0.0 &&
                (now - last) < dedupSeconds)
            {
                LogVisualKvWarmupSkipped("already_warm");
                return TerraKvWarmupOutcome.SkippedCooldown;
            }

            if (_visualKvWarmupTask is { } existing && _visualKvWarmupInFlightKey == visualKey)
            {
                targetGeneration = _visualKvWarmupGeneration;
                coalescedTargetCts = _visualKvWarmupCts;
                waiterId = Guid.NewGuid();
                _visualKvWarmupWaiters.Add(waiterId);
                taskToAwait = existing;
                coalesced = true;
            }
            else
            {
                var scope = new VisualKvWarmupScope(visualKey.PrefixKey, visualKey.ConversationStateVersion, visualKey.TargetResourceKey);
                if (_visualKvWarmupLastAttempt is { } lastAttempt &&
                    lastAttempt.Scope == scope &&
                    minIntervalSeconds > 0.0 &&
                    (now - lastAttempt.FinishedAt) < minIntervalSeconds)
                {
                    LogVisualKvWarmupSkipped(TerraKvWarmupOutcome.SkippedFlickerCooldown.ToWireReason());
                    return TerraKvWarmupOutcome.SkippedFlickerCooldown;
                }

                if (_visualKvWarmupTask is not null)
                    replacedVisualCts = DetachVisualKvWarmupLocked();
                // Supersede any competing text-only KV warmup or HEAD connection prewarm so visual warmup owns the socket cleanly.
                textKvToCancel = DetachKvWarmupLocked();
                prewarmToCancel = DetachPrewarmConnectionLocked();

                targetGeneration = ++_visualKvWarmupGeneration;
                waiterId = Guid.NewGuid();
                // PR #168 R1 P1 #1: Directly link hardRevocationToken into the actual HTTP CTS so revoking
                // screen access cancels the outbound HTTP request immediately without waiting for _turnGate!
                var warmupCts = hardRevocationToken.CanBeCanceled
                    ? CancellationTokenSource.CreateLinkedTokenSource(hardRevocationToken)
                    : new CancellationTokenSource();
                CancellationToken warmupToken = warmupCts.Token;
                _visualKvWarmupCts = warmupCts;
                _visualKvWarmupInFlightKey = visualKey;
                _visualKvWarmupWaiters.Clear();
                _visualKvWarmupWaiters.Add(waiterId);
                double startedAt = now;
                taskToAwait = Task.Run(() => PerformVisualKvWarmupAsync(
                    visualWarmupUri,
                    jpegData,
                    instructions,
                    visualKey,
                    targetGeneration,
                    startedAt,
                    warmupCts,
                    warmupToken,
                    hardRevocationToken));
                _visualKvWarmupTask = taskToAwait;
            }
        }

        TryCancel(replacedVisualCts);
        TryCancel(textKvToCancel);
        TryCancel(prewarmToCancel);
        if (coalesced)
            LogVisualKvWarmupSkipped("in_flight");

        using var coalescedRevokeReg = coalesced && hardRevocationToken.CanBeCanceled
            ? hardRevocationToken.Register(() => CancelVisualKvWarmupIfMatching(targetGeneration, coalescedTargetCts))
            : default;
        using var waiterWaitCts = hardRevocationToken.CanBeCanceled
            ? CancellationTokenSource.CreateLinkedTokenSource(ct, hardRevocationToken)
            : CancellationTokenSource.CreateLinkedTokenSource(ct);
        try
        {
            TerraKvWarmupOutcome outcome = await taskToAwait.WaitAsync(waiterWaitCts.Token).ConfigureAwait(false);
            RemoveVisualKvWarmupWaiter(waiterId, targetGeneration, cancelIfEmpty: false);
            return (ct.IsCancellationRequested || hardRevocationToken.IsCancellationRequested)
                ? TerraKvWarmupOutcome.Cancelled
                : outcome;
        }
        catch (OperationCanceledException) when (waiterWaitCts.IsCancellationRequested)
        {
            RemoveVisualKvWarmupWaiter(waiterId, targetGeneration, cancelIfEmpty: true);
            return TerraKvWarmupOutcome.Cancelled;
        }
    }

    private static bool IsSameResponsesTarget(Uri left, Uri right) =>
        SkydiveEnvConfig.AreSameNormalizedResource(left.AbsoluteUri, right.AbsoluteUri) ||
        string.Equals(left.AbsoluteUri, right.AbsoluteUri, StringComparison.OrdinalIgnoreCase);

    private bool IsCrossResourceVisualWarmupLocked(Uri visualWarmupUri)
    {
        Uri formalResponsesUri = _connection.ResponsesUri;
        if (!ReferenceEquals(_prewarmConnection, _connection) &&
            !IsSameResponsesTarget(visualWarmupUri, formalResponsesUri))
        {
            return true;
        }
        return _window.PreviousResponseId is not null &&
               _window.PreviousResponseUri is { } prevUri &&
               !IsSameResponsesTarget(visualWarmupUri, prevUri);
    }

    private async Task<TerraKvWarmupOutcome> PerformVisualKvWarmupAsync(
        Uri visualWarmupUri,
        byte[] jpegData,
        string? instructions,
        VisualKvWarmupKey visualKey,
        ulong generation,
        double startedAt,
        CancellationTokenSource ownedWarmupCts,
        CancellationToken warmupToken,
        CancellationToken hardRevocationToken)
    {
        try
        {
            if (hardRevocationToken.IsCancellationRequested)
            {
                LogVisualKvWarmupSkipped("cancelled", startedAt);
                return TerraKvWarmupOutcome.Cancelled;
            }
            if (TryCheckVisualKvWarmupAbort(generation, instructions, visualKey, checkKey: false, warmupToken, out TerraKvWarmupOutcome abortEarly))
            {
                LogVisualKvWarmupSkipped(abortEarly.ToWireReason(), startedAt);
                return abortEarly;
            }

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(warmupToken);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(15));
            CancellationToken token = timeoutCts.Token;

            var authHeaders = await _prewarmConnection.GetWebSocketAuthHeadersForTargetAsync(visualWarmupUri, token).ConfigureAwait(false);

            byte[] bodyBytes;
            HttpClient? httpClient = null;
            lock (_turnGate)
            {
                if (warmupToken.IsCancellationRequested || hardRevocationToken.IsCancellationRequested)
                {
                    LogVisualKvWarmupSkipped("cancelled", startedAt);
                    return TerraKvWarmupOutcome.Cancelled;
                }
                if (_isExplicitlyDisconnected || _disposed)
                {
                    LogVisualKvWarmupSkipped("disconnected", startedAt);
                    return TerraKvWarmupOutcome.Disconnected;
                }
                if (_isPreparingResponse || _activeTurnCts is not null)
                {
                    LogVisualKvWarmupSkipped("active_turn", startedAt);
                    return TerraKvWarmupOutcome.SkippedActiveTurn;
                }
                if (_visualKvWarmupGeneration != generation ||
                    CurrentVisualKvWarmupKeyLocked(instructions, visualKey.FrameHash) != visualKey)
                {
                    LogVisualKvWarmupSkipped("cancelled", startedAt);
                    return TerraKvWarmupOutcome.Cancelled;
                }
                if (_rateLimitGate.IsCoolingDown)
                {
                    LogVisualKvWarmupSkipped(TerraKvWarmupOutcome.RateLimited.ToWireReason(), startedAt);
                    return TerraKvWarmupOutcome.RateLimited;
                }

                bodyBytes = BuildVisualKvWarmupRequestBodyLocked(jpegData, instructions);
                if (_kvWarmupExecutorOverride is null)
                    httpClient = EnsureHttpClientLocked();
            }

            // Re-verify immediately before network dispatch (no lock needed — atomic volatile CTS check!)
            if (warmupToken.IsCancellationRequested || hardRevocationToken.IsCancellationRequested)
            {
                LogVisualKvWarmupSkipped("cancelled", startedAt);
                return TerraKvWarmupOutcome.Cancelled;
            }

            using var request = new HttpRequestMessage(HttpMethod.Post, visualWarmupUri);
            ApplyAuthHeaders(request, authHeaders);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            request.Content = new ByteArrayContent(bodyBytes);
            request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");

            string responseBody;
            int statusCode;
            double? headerRetryAfter = null;
            if (_kvWarmupExecutorOverride is not null)
            {
                (responseBody, statusCode) = await _kvWarmupExecutorOverride(request, token).ConfigureAwait(false);
            }
            else
            {
                using var resp = await httpClient!.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token)
                    .ConfigureAwait(false);
                statusCode = (int)resp.StatusCode;
                if (resp.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                    _prewarmConnection.NotifyAuthRejected(AzureConnection.TryExtractBearerToken(request));
                if (statusCode == 429)
                {
                    headerRetryAfter = TerraRateLimitGate.ExtractRetryAfterSeconds(resp);
                    _rateLimitGate.Arm(headerRetryAfter);
                }
                responseBody = await ReadBoundedStringAsync(resp.Content, 16_384, token).ConfigureAwait(false);
            }

            if (statusCode == 429)
            {
                double? bodyHint = TerraRateLimitGate.ExtractRetryAfterSeconds(null, responseBody);
                double? combined = headerRetryAfter is { } h && bodyHint is { } b ? Math.Max(h, b) : (headerRetryAfter ?? bodyHint);
                _rateLimitGate.Arm(combined);
            }

            double finishedAt = _nowProvider();
            int elapsedMs = Math.Max(0, (int)Math.Round((finishedAt - startedAt) * 1000.0));

            if (statusCode is < 200 or >= 300)
            {
                if (hardRevocationToken.IsCancellationRequested)
                {
                    LogVisualKvWarmupSkipped("cancelled", startedAt);
                    return TerraKvWarmupOutcome.Cancelled;
                }
                if (TryCheckVisualKvWarmupAbort(generation, instructions, visualKey, checkKey: false, warmupToken, out TerraKvWarmupOutcome abortErr))
                {
                    LogVisualKvWarmupSkipped(abortErr.ToWireReason(), startedAt);
                    return abortErr;
                }
                string detail = FormatHttpErrorDetail(responseBody, statusCode);
                _telemetry.RecordEvent("terra.visual_kv_warmup_done", 0, new Dictionary<string, object?>
                {
                    ["status_code"] = statusCode,
                    ["elapsed_ms"] = elapsedMs,
                    ["duration_ms"] = elapsedMs,
                    ["input_tokens"] = 0,
                    ["cached_tokens"] = 0,
                    ["output_tokens"] = 0,
                    ["error"] = Truncate(detail, 200)
                });
                return TerraKvWarmupOutcome.Failed;
            }

            ModelTokenUsage? usage = ParseNonStreamingUsage(responseBody);

            // PR #168 Playbook A P1 #4 + R1 P1 #1: Re-verify generation, full key, revocation/cancellation, and
            // active turn inside a SINGLE _turnGate critical section before committing success or arming flicker cooldown!
            lock (_turnGate)
            {
                if (warmupToken.IsCancellationRequested ||
                    hardRevocationToken.IsCancellationRequested ||
                    _visualKvWarmupGeneration != generation ||
                    CurrentVisualKvWarmupKeyLocked(instructions, visualKey.FrameHash) != visualKey)
                {
                    LogVisualKvWarmupSkipped("cancelled", startedAt);
                    return TerraKvWarmupOutcome.Cancelled;
                }
                if (_isExplicitlyDisconnected || _disposed)
                {
                    LogVisualKvWarmupSkipped("disconnected", startedAt);
                    return TerraKvWarmupOutcome.Disconnected;
                }
                if (_isPreparingResponse || _activeTurnCts is not null)
                {
                    LogVisualKvWarmupSkipped("active_turn", startedAt);
                    return TerraKvWarmupOutcome.SkippedActiveTurn;
                }
                RecordVisualKvWarmupSuccessLocked(visualKey, finishedAt);
            }

            _telemetry.RecordEvent("terra.visual_kv_warmup_done", 0, new Dictionary<string, object?>
            {
                ["status_code"] = statusCode,
                ["elapsed_ms"] = elapsedMs,
                ["duration_ms"] = elapsedMs,
                ["input_tokens"] = usage?.InputTokens ?? 0,
                ["cached_tokens"] = usage?.CachedTokens ?? 0,
                ["output_tokens"] = usage?.OutputTokens ?? 0
            });
            return TerraKvWarmupOutcome.Warmed;
        }
        catch (OperationCanceledException) when (warmupToken.IsCancellationRequested || hardRevocationToken.IsCancellationRequested)
        {
            LogVisualKvWarmupSkipped("cancelled", startedAt);
            return TerraKvWarmupOutcome.Cancelled;
        }
        catch (Exception ex)
        {
            double finishedAt = _nowProvider();
            int elapsedMs = Math.Max(0, (int)Math.Round((finishedAt - startedAt) * 1000.0));
            _telemetry.RecordEvent("terra.visual_kv_warmup_done", 0, new Dictionary<string, object?>
            {
                ["status_code"] = 0,
                ["elapsed_ms"] = elapsedMs,
                ["duration_ms"] = elapsedMs,
                ["input_tokens"] = 0,
                ["cached_tokens"] = 0,
                ["output_tokens"] = 0,
                ["error"] = Truncate(ex.Message, 200)
            });
            return TerraKvWarmupOutcome.Failed;
        }
        finally
        {
            ClearVisualKvWarmupTaskIfMatching(generation);
            try { ownedWarmupCts.Dispose(); } catch { }
        }
    }

    private bool TryCheckVisualKvWarmupAbort(
        ulong generation,
        string? instructions,
        VisualKvWarmupKey visualKey,
        bool checkKey,
        CancellationToken warmupToken,
        out TerraKvWarmupOutcome outcome)
    {
        if (warmupToken.IsCancellationRequested)
        {
            outcome = TerraKvWarmupOutcome.Cancelled;
            return true;
        }
        lock (_turnGate)
        {
            if (_visualKvWarmupGeneration != generation ||
                (checkKey && CurrentVisualKvWarmupKeyLocked(instructions, visualKey.FrameHash) != visualKey))
            {
                outcome = TerraKvWarmupOutcome.Cancelled;
                return true;
            }
            if (_isExplicitlyDisconnected || _disposed)
            {
                outcome = TerraKvWarmupOutcome.Disconnected;
                return true;
            }
            if (_isPreparingResponse || _activeTurnCts is not null)
            {
                outcome = TerraKvWarmupOutcome.SkippedActiveTurn;
                return true;
            }
        }
        outcome = TerraKvWarmupOutcome.Warmed;
        return false;
    }

    private void RecordVisualKvWarmupSuccessLocked(VisualKvWarmupKey key, double finishedAt)
    {
        _visualKvWarmupLastWarmedAt[key] = finishedAt;
        if (_visualKvWarmupLastWarmedAt.Count > 16)
        {
            VisualKvWarmupKey oldestKey = default;
            double oldestVal = double.MaxValue;
            foreach (var kv in _visualKvWarmupLastWarmedAt)
            {
                if (kv.Value < oldestVal)
                {
                    oldestVal = kv.Value;
                    oldestKey = kv.Key;
                }
            }
            _visualKvWarmupLastWarmedAt.Remove(oldestKey);
        }
        // Only arm flicker cooldown upon completed visual warmup responses — NEVER on cancelled attempts (macOS PR #168).
        _visualKvWarmupLastAttempt = (new VisualKvWarmupScope(key.PrefixKey, key.ConversationStateVersion, key.TargetResourceKey), finishedAt);

        // Visual KV warmup also warms Tier-1 instructions and the shared HTTP/2 socket.
        _kvWarmupLastWarmedAt[key.PrefixKey] = finishedAt;
        if (_kvWarmupLastWarmedAt.Count > 16)
        {
            KvWarmupPrefixKey oldestKv = default;
            double oldestKvVal = double.MaxValue;
            foreach (var kv in _kvWarmupLastWarmedAt)
            {
                if (kv.Value < oldestKvVal)
                {
                    oldestKvVal = kv.Value;
                    oldestKv = kv.Key;
                }
            }
            _kvWarmupLastWarmedAt.Remove(oldestKv);
        }
        UpdateLastConnectionActivityLocked(finishedAt);
        _visualKvWarmupRunCount++;
    }

    private CancellationTokenSource? DetachVisualKvWarmupLocked()
    {
        _visualKvWarmupGeneration++;
        CancellationTokenSource? cts = _visualKvWarmupCts;
        _visualKvWarmupCts = null;
        _visualKvWarmupTask = null;
        _visualKvWarmupInFlightKey = null;
        _visualKvWarmupWaiters.Clear();
        return cts;
    }

    private void ClearVisualKvWarmupTaskIfMatching(ulong generation)
    {
        lock (_turnGate)
        {
            if (_visualKvWarmupGeneration != generation)
                return;
            _visualKvWarmupCts = null;
            _visualKvWarmupTask = null;
            _visualKvWarmupInFlightKey = null;
            _visualKvWarmupWaiters.Clear();
        }
    }

    private void RemoveVisualKvWarmupWaiter(Guid waiterId, ulong generation, bool cancelIfEmpty)
    {
        CancellationTokenSource? toCancel = null;
        lock (_turnGate)
        {
            if (_visualKvWarmupGeneration != generation)
                return;
            _visualKvWarmupWaiters.Remove(waiterId);
            if (cancelIfEmpty && _visualKvWarmupWaiters.Count == 0)
                toCancel = DetachVisualKvWarmupLocked();
        }
        TryCancel(toCancel);
    }

    private void LogVisualKvWarmupSkipped(string reason, double? startedAt = null)
    {
        int elapsedMs = startedAt is { } start
            ? Math.Max(0, (int)Math.Round((_nowProvider() - start) * 1000.0))
            : 0;
        _telemetry.RecordEvent("terra.visual_kv_warmup_done", 0, new Dictionary<string, object?>
        {
            ["status_code"] = 0,
            ["elapsed_ms"] = elapsedMs,
            ["duration_ms"] = elapsedMs,
            ["input_tokens"] = 0,
            ["cached_tokens"] = 0,
            ["output_tokens"] = 0,
            ["skipped_reason"] = reason
        });
    }

    /// <summary>
    /// Deduplicated best-effort connection warm-up (aligned with macOS PR #49 <c>prewarmConnection</c>):
    /// warms Entra ID auth headers and the pooled HTTP/2 + TLS socket on the exact same <see cref="HttpClient"/>,
    /// skipping during active/preparing turns, after explicit <see cref="Disconnect"/>, or under test harness without
    /// a mock handler/override. Never throws or blocks turns.
    /// </summary>
    public Task<bool> PreWarmConnectionAsync(CancellationToken ct = default) =>
        PreWarmConnectionAsync(DefaultConnectionPrewarmMaxIdleSeconds, ct);

    public async Task<bool> PreWarmConnectionAsync(double maxIdleSeconds, CancellationToken ct = default)
    {
        if (ct.IsCancellationRequested || _rateLimitGate.IsCoolingDown)
            return false;

        Task<bool> taskToAwait;
        Guid waiterId;
        ulong targetGeneration;

        lock (_turnGate)
        {
            if (_isExplicitlyDisconnected || _disposed || _isPreparingResponse || _activeTurnCts is not null || _visualKvWarmupTask is not null)
                return false;

            if (_prewarmHandlerOverride is null &&
                ((!_hasCustomHttpHandler && TelemetryLogger.IsRunningUnderTestHarness) ||
                 _streamExecutorOverride is not null))
            {
                return false;
            }

            double now = _nowProvider();
            if (_lastConnectionActivityAt is { } last && maxIdleSeconds > 0 && (now - last) < maxIdleSeconds)
                return true;

            if (_prewarmTask is { } existing)
            {
                targetGeneration = _prewarmGeneration;
                waiterId = Guid.NewGuid();
                _prewarmWaiters.Add(waiterId);
                taskToAwait = existing;
            }
            else
            {
                targetGeneration = ++_prewarmGeneration;
                waiterId = Guid.NewGuid();
                var prewarmCts = new CancellationTokenSource();
                CancellationToken prewarmToken = prewarmCts.Token;
                _prewarmCts = prewarmCts;
                _prewarmWaiters.Clear();
                _prewarmWaiters.Add(waiterId);
                double startedAt = _nowProvider();
                taskToAwait = Task.Run(() => PerformPrewarmConnectionAsync(targetGeneration, startedAt, prewarmToken));
                _prewarmTask = taskToAwait;
            }
        }

        try
        {
            bool ok = await taskToAwait.WaitAsync(ct).ConfigureAwait(false);
            RemovePrewarmWaiter(waiterId, targetGeneration, cancelIfEmpty: false);
            return !ct.IsCancellationRequested && ok;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            RemovePrewarmWaiter(waiterId, targetGeneration, cancelIfEmpty: true);
            return false;
        }
    }

    private async Task<bool> PerformPrewarmConnectionAsync(ulong generation, double startedAt, CancellationToken prewarmToken)
    {
        try
        {
            if (IsPrewarmConnectionAborted(generation, prewarmToken))
                return false;

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(prewarmToken);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(8));
            var token = timeoutCts.Token;

            Uri prewarmUri = _prewarmConnection.ResponsesUri;
            var authHeaders = await _prewarmConnection.GetWebSocketAuthHeadersForTargetAsync(prewarmUri, token).ConfigureAwait(false);
            if (IsPrewarmConnectionAborted(generation, prewarmToken))
                return false;

            using var probe = new HttpRequestMessage(HttpMethod.Head, prewarmUri);
            ApplyAuthHeaders(probe, authHeaders);

            if (_rateLimitGate.IsCoolingDown)
                return false;

            int statusCode;
            if (_prewarmHandlerOverride is not null)
            {
                statusCode = await _prewarmHandlerOverride(probe, token).ConfigureAwait(false);
                if (statusCode == 429)
                    _rateLimitGate.Arm();
            }
            else
            {
                HttpClient httpClient;
                lock (_turnGate)
                {
                    if (_isExplicitlyDisconnected || _disposed || _prewarmGeneration != generation ||
                        _isPreparingResponse || _activeTurnCts is not null)
                    {
                        return false;
                    }
                    httpClient = EnsureHttpClientLocked();
                }
                using var resp = await httpClient.SendAsync(probe, HttpCompletionOption.ResponseHeadersRead, token)
                    .ConfigureAwait(false);
                statusCode = (int)resp.StatusCode;
                if (resp.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                    _prewarmConnection.NotifyAuthRejected(AzureConnection.TryExtractBearerToken(probe));
                if (statusCode == 429)
                    _rateLimitGate.Arm(TerraRateLimitGate.ExtractRetryAfterSeconds(resp));
            }

            if (prewarmToken.IsCancellationRequested)
                return false;

            double finishedAt = _nowProvider();
            lock (_turnGate)
            {
                if (_prewarmGeneration != generation || _isExplicitlyDisconnected || _disposed)
                    return false;
                UpdateLastConnectionActivityLocked(finishedAt);
                _prewarmRunCount++;
            }

            int durationMs = Math.Max(0, (int)Math.Round((finishedAt - startedAt) * 1000.0));
            _telemetry.RecordEvent("terra.prewarm", 0, new Dictionary<string, object?>
            {
                ["status_code"] = statusCode,
                ["duration_ms"] = durationMs,
                ["host"] = prewarmUri.Host
            });
            return true;
        }
        catch
        {
            return false;
        }
        finally
        {
            ClearPrewarmTaskIfMatching(generation);
        }
    }

    private bool IsPrewarmConnectionAborted(ulong generation, CancellationToken prewarmToken)
    {
        if (prewarmToken.IsCancellationRequested)
            return true;
        lock (_turnGate)
        {
            return _prewarmGeneration != generation ||
                   _isExplicitlyDisconnected ||
                   _disposed ||
                   _isPreparingResponse ||
                   _activeTurnCts is not null;
        }
    }

    private static string? NormalizeMemorySnapshot(string? raw)
    {
        string trimmed = (raw ?? string.Empty).Trim();
        return trimmed.Length == 0 ? null : trimmed;
    }

    private static string Sha256Hex(string text) =>
        Sha256Hex(Encoding.UTF8.GetBytes(text));

    private static string Sha256Hex(byte[] data)
    {
        byte[] hash = SHA256.HashData(data);
        return Convert.ToHexStringLower(hash);
    }

    private KvWarmupPrefixKey CurrentKvWarmupPrefixKeyLocked() =>
        BuildPrefixKey(_currentInstructions, _window.PromptCacheKey, _reasoningEffort ?? _options.DefaultReasoningEffort);

    private static KvWarmupPrefixKey BuildPrefixKey(string instructions, string promptCacheKey, string? reasoningEffort) =>
        new(
            Sha256Hex(instructions ?? string.Empty),
            promptCacheKey ?? string.Empty,
            string.IsNullOrWhiteSpace(reasoningEffort) ? string.Empty : reasoningEffort.Trim().ToLowerInvariant());

    private HttpClient EnsureHttpClientLocked()
    {
        if (_client is not null)
            return _client;

        if (_injectedHandler is not null)
        {
            _client = new HttpClient(_injectedHandler, disposeHandler: false)
            {
                Timeout = Timeout.InfiniteTimeSpan
            };
            return _client;
        }

        _ownedLiveHandler = AzureConnection.CreateHandler();
        _client = new HttpClient(_ownedLiveHandler, disposeHandler: false)
        {
            Timeout = Timeout.InfiniteTimeSpan
        };
        return _client;
    }

    private Dictionary<string, object> BuildKvWarmupRequestPayloadLocked()
    {
        var payload = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            ["model"] = _options.Model,
            ["instructions"] = _currentInstructions,
            ["input"] = new object[]
            {
                new Dictionary<string, object>(StringComparer.Ordinal)
                {
                    ["type"] = "message",
                    ["role"] = "user",
                    ["content"] = new object[]
                    {
                        new Dictionary<string, object>(StringComparer.Ordinal)
                        {
                            ["type"] = "input_text",
                            ["text"] = KvWarmupProbeText
                        }
                    }
                }
            },
            ["stream"] = false,
            ["store"] = false,
            ["max_output_tokens"] = KvWarmupMaxOutputTokens,
            ["prompt_cache_key"] = _window.PromptCacheKey
        };

        string? effort = NormalizeReasoningEffort(_reasoningEffort ?? _options.DefaultReasoningEffort);
        if (effort is not null)
            payload["reasoning"] = new Dictionary<string, object>(StringComparer.Ordinal) { ["effort"] = effort };

        return payload;
    }

    private void RecordKvWarmupSuccessLocked(KvWarmupPrefixKey prefixKey, double finishedAt)
    {
        _kvWarmupLastWarmedAt[prefixKey] = finishedAt;
        if (_kvWarmupLastWarmedAt.Count > 16)
        {
            KvWarmupPrefixKey oldestKey = default;
            double oldestVal = double.MaxValue;
            foreach (var kv in _kvWarmupLastWarmedAt)
            {
                if (kv.Value < oldestVal)
                {
                    oldestVal = kv.Value;
                    oldestKey = kv.Key;
                }
            }
            _kvWarmupLastWarmedAt.Remove(oldestKey);
        }
        UpdateLastConnectionActivityLocked(finishedAt);
        _kvWarmupRunCount++;
    }

    private void RecordCompletedRealTurnPrefixLocked(KvWarmupPrefixKey prefixKey)
    {
        if (_kvWarmupCompletedRealTurnPrefixes.Count >= 32 &&
            !_kvWarmupCompletedRealTurnPrefixes.Contains(prefixKey))
        {
            using var enumerator = _kvWarmupCompletedRealTurnPrefixes.GetEnumerator();
            if (enumerator.MoveNext())
                _kvWarmupCompletedRealTurnPrefixes.Remove(enumerator.Current);
        }
        _kvWarmupCompletedRealTurnPrefixes.Add(prefixKey);
    }

    private void UpdateLastConnectionActivityLocked(double timestamp)
    {
        _lastConnectionActivityAt = _lastConnectionActivityAt is { } existing
            ? Math.Max(existing, timestamp)
            : timestamp;
    }

    private CancellationTokenSource? DetachKvWarmupLocked()
    {
        _kvWarmupGeneration++;
        CancellationTokenSource? cts = _kvWarmupCts;
        _kvWarmupCts = null;
        _kvWarmupTask = null;
        _kvWarmupInFlightPrefix = null;
        _kvWarmupWaiters.Clear();
        return cts;
    }

    private void ClearKvWarmupTaskIfMatching(ulong generation)
    {
        CancellationTokenSource? ctsToDispose = null;
        lock (_turnGate)
        {
            if (_kvWarmupGeneration != generation)
                return;
            ctsToDispose = _kvWarmupCts;
            _kvWarmupCts = null;
            _kvWarmupTask = null;
            _kvWarmupInFlightPrefix = null;
            _kvWarmupWaiters.Clear();
        }
        try { ctsToDispose?.Dispose(); } catch { }
    }

    private void RemoveKvWarmupWaiter(Guid waiterId, ulong generation, bool cancelIfEmpty)
    {
        CancellationTokenSource? toCancel = null;
        lock (_turnGate)
        {
            if (_kvWarmupGeneration != generation)
                return;
            _kvWarmupWaiters.Remove(waiterId);
            if (cancelIfEmpty && _kvWarmupWaiters.Count == 0)
                toCancel = DetachKvWarmupLocked();
        }
        TryCancelAndDispose(toCancel);
    }

    private CancellationTokenSource? DetachPrewarmConnectionLocked()
    {
        _prewarmGeneration++;
        CancellationTokenSource? cts = _prewarmCts;
        _prewarmCts = null;
        _prewarmTask = null;
        _prewarmWaiters.Clear();
        return cts;
    }

    private void ClearPrewarmTaskIfMatching(ulong generation)
    {
        CancellationTokenSource? ctsToDispose = null;
        lock (_turnGate)
        {
            if (_prewarmGeneration != generation)
                return;
            ctsToDispose = _prewarmCts;
            _prewarmCts = null;
            _prewarmTask = null;
            _prewarmWaiters.Clear();
        }
        try { ctsToDispose?.Dispose(); } catch { }
    }

    private void RemovePrewarmWaiter(Guid waiterId, ulong generation, bool cancelIfEmpty)
    {
        CancellationTokenSource? toCancel = null;
        lock (_turnGate)
        {
            if (_prewarmGeneration != generation)
                return;
            _prewarmWaiters.Remove(waiterId);
            if (cancelIfEmpty && _prewarmWaiters.Count == 0)
                toCancel = DetachPrewarmConnectionLocked();
        }
        TryCancelAndDispose(toCancel);
    }

    private void LogKvWarmupSkipped(string reason, double? startedAt = null)
    {
        int elapsedMs = startedAt is { } start
            ? Math.Max(0, (int)Math.Round((_nowProvider() - start) * 1000.0))
            : 0;
        _telemetry.RecordEvent("terra.kv_warmup_done", 0, new Dictionary<string, object?>
        {
            ["status_code"] = 0,
            ["elapsed_ms"] = elapsedMs,
            ["duration_ms"] = elapsedMs,
            ["input_tokens"] = 0,
            ["cached_tokens"] = 0,
            ["output_tokens"] = 0,
            ["skipped_reason"] = reason
        });
    }

    private static ModelTokenUsage? ParseNonStreamingUsage(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            return TerraSseDecoder.ParseUsage(doc.RootElement);
        }
        catch
        {
            return null;
        }
    }

    private static string FormatHttpErrorDetail(string body, int statusCode)
    {
        if (!string.IsNullOrWhiteSpace(body))
        {
            try
            {
                using var doc = JsonDocument.Parse(body);
                if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                    doc.RootElement.TryGetProperty("error", out var err) &&
                    err.ValueKind == JsonValueKind.Object &&
                    err.TryGetProperty("message", out var msg) &&
                    msg.ValueKind == JsonValueKind.String &&
                    !string.IsNullOrWhiteSpace(msg.GetString()))
                {
                    return $"HTTP {statusCode}: {msg.GetString()}";
                }
            }
            catch
            {
                // Fall back to raw trimmed body.
            }
            return $"HTTP {statusCode}: {body.Trim()}";
        }
        return $"HTTP {statusCode}";
    }

    private static string Truncate(string text, int maxLen) =>
        string.IsNullOrEmpty(text) || text.Length <= maxLen ? text : text[..maxLen];

    private static void TryCancel(CancellationTokenSource? cts)
    {
        if (cts is null) return;
        try { cts.Cancel(); } catch { }
    }

    private static void TryCancelAndDispose(CancellationTokenSource? cts)
    {
        if (cts is null) return;
        try { cts.Cancel(); } catch { }
        try { cts.Dispose(); } catch { }
    }

    public void CancelInFlightTurn() => CancelInFlightTurn(maxGenerationToCancel: null);

    public void CancelInFlightTurn(ulong? maxGenerationToCancel)
    {
        CancellationTokenSource? toCancel;
        CancellationTokenSource? specToCancel;
        List<SpeculativeEntry>? promotedToCancel = null;
        TerraConversationWindow.TurnRollbackStats rollbackStats = default;
        List<CancellationTokenSource>? rollbackCancels = null;
        List<(ModelTokenUsage Usage, string? ReasoningEffort, int RetainedImages)>? abortedUsages = null;
        lock (_turnGate)
        {
            // PR #120 Round-3 P1: If a newer turn/step has already claimed an active stream generation
            // strictly greater than maxGenerationToCancel, DO NOT cancel or roll back the newer live stream!
            if (maxGenerationToCancel is { } maxGen && _activeStreamGeneration > maxGen)
                return;

            // PR #111: Restore any unconfirmed awaiting-adoption promoted speculative snapshot atomically
            // BEFORE standard pending-turn rollback so generic CancelInFlightTurn never leaks unconfirmed turns!
            bool restoredAwaiting = RestoreAnyAwaitingPromotedSpeculativeLocked(out rollbackCancels, out abortedUsages);
            // PR #62 (Codex P1 #1): Roll back any pending turn BEFORE advancing _activeStreamGeneration so
            // pre-prune 12->4 state and previous_response_id are immediately restored when cancelling during 429 backoff.
            if (!restoredAwaiting && _window.HasPendingTurn)
                rollbackStats = RollbackPendingTurnLocked();
            _uncommittedZeroActionRollback = null;
            _activeStreamGeneration = NextGeneration();
            _isPreparingResponse = false;
            _activePromotedSpeculativeId = null;
            toCancel = _activeTurnCts;
            _activeTurnCts = null;
            specToCancel = DetachUnpromotedSpeculativeLocked(out var moreCancels, out var moreUsages);
            if (moreCancels is { Count: > 0 })
            {
                rollbackCancels ??= [];
                rollbackCancels.AddRange(moreCancels);
            }
            if (moreUsages is { Count: > 0 })
            {
                abortedUsages ??= [];
                abortedUsages.AddRange(moreUsages);
            }
            if (_promotedEntries.Count > 0)
            {
                promotedToCancel = new List<SpeculativeEntry>(_promotedEntries.Values);
                _promotedEntries.Clear();
            }
        }
        EmitRollbackTelemetry(rollbackStats);
        TryCancel(specToCancel);
        TryCancel(toCancel);
        CancelAll(rollbackCancels);
        EmitAbortedSpeculativeUsages(abortedUsages);
        if (promotedToCancel is not null)
        {
            foreach (var pe in promotedToCancel)
            {
                TryCancel(pe.Cts);
                pe.CompletionTcs.TrySetCanceled();
            }
        }
    }

    private CancellationTokenSource? DetachUnpromotedSpeculativeLocked() =>
        DetachUnpromotedSpeculativeLocked(out _, out _);

    private CancellationTokenSource? DetachUnpromotedSpeculativeLocked(
        out List<CancellationTokenSource>? rollbackCancels,
        out List<(ModelTokenUsage Usage, string? ReasoningEffort, int RetainedImages)>? abortedUsages)
    {
        _ = RestoreAnyAwaitingPromotedSpeculativeLocked(out rollbackCancels, out abortedUsages);
        var entry = _activeSpeculativeEntry;
        if (entry is null)
            return null;
        entry.IsDiscarded = true;
        _ = entry.Attempt.CancelAndQueryDispatched();
        _activeSpeculativeEntry = null;
        return entry.Cts;
    }

    private bool RestorePromotedSpeculativeRollbackLocked(
        PromotedSpeculativeRollbackSnapshot rollback,
        ref List<CancellationTokenSource>? ctsToCancel)
    {
        if (rollback.PostPromoteVersion != _conversationStateVersion ||
            _isPreparingResponse ||
            (_activeTurnCts is not null && _activeStreamGeneration != rollback.PromotedGeneration))
        {
            return false;
        }

        if (_activeStreamGeneration == rollback.PromotedGeneration || _activePromotedSpeculativeId == rollback.Id)
        {
            _activeStreamGeneration = NextGeneration();
            if (_activeTurnCts is { } activeCts)
            {
                ctsToCancel ??= [];
                ctsToCancel.Add(activeCts);
            }
            _activeTurnCts = null;
            _activePromotedSpeculativeId = null;
            if (_promotedEntries.Remove(rollback.Id, out var pe))
            {
                _ = pe.Attempt.CancelAndQueryDispatched();
                ctsToCancel ??= [];
                ctsToCancel.Add(pe.Cts);
                pe.CompletionTcs.TrySetCanceled();
            }
        }

        _window = rollback.WindowSnapshot;
        _uncommittedZeroActionRollback = null;
        _completedRealTurnInConversation = rollback.CompletedRealTurnInConversation;
        _kvWarmupCompletedRealTurnPrefixes.Clear();
        foreach (var k in rollback.CompletedRealTurnPrefixes)
            _kvWarmupCompletedRealTurnPrefixes.Add(k);
        unchecked { _conversationStateVersion++; }
        return true;
    }

    private bool RestoreAnyAwaitingPromotedSpeculativeLocked(
        out List<CancellationTokenSource>? ctsToCancel,
        out List<(ModelTokenUsage Usage, string? ReasoningEffort, int RetainedImages)>? bufferedUsages)
    {
        ctsToCancel = null;
        var latest = _promotedAdoptionGate.AbortAllAwaitingRollbacks(out var usages);
        bufferedUsages = usages.Count > 0 ? usages : null;
        return latest is not null && RestorePromotedSpeculativeRollbackLocked(latest, ref ctsToCancel);
    }

    private static void CancelAll(List<CancellationTokenSource>? list)
    {
        if (list is null)
            return;
        foreach (var cts in list)
            TryCancel(cts);
    }

    private void EmitAbortedSpeculativeUsages(List<(ModelTokenUsage Usage, string? ReasoningEffort, int RetainedImages)>? usages)
    {
        if (usages is null)
            return;
        foreach (var (usage, effort, retained) in usages)
            EmitSpeculativeUsage(usage, effort, retained, promoted: false);
    }

    private void EmitSpeculativeUsage(ModelTokenUsage usage, string? effort, int retainedImages, bool promoted)
    {
        _telemetry.RecordEvent("terra.usage", 0, new Dictionary<string, object?>
        {
            ["model"] = _options.Model,
            ["reasoning_effort"] = effort ?? "none",
            ["input_tokens"] = usage.InputTokens,
            ["cached_tokens"] = usage.CachedTokens,
            ["output_tokens"] = usage.OutputTokens,
            ["reasoning_tokens"] = usage.ReasoningTokens,
            ["active_image_count"] = retainedImages,
            ["speculative"] = true,
            ["promoted"] = promoted
        });
    }

    private TerraConversationWindow.TurnRollbackStats RollbackPendingTurnLocked(ulong? expectedGeneration = null)
    {
        if (expectedGeneration is { } exp && _activeStreamGeneration != exp)
            return default;
        var stats = _window.RollbackIncompleteTurnWithStats();
        if (stats.RolledBack)
            unchecked { _conversationStateVersion++; }
        return stats;
    }

    private void EmitRollbackTelemetry(TerraConversationWindow.TurnRollbackStats stats)
    {
        if (!stats.RolledBack)
            return;
        _telemetry.RecordEvent("terra.aborted_turn_rollback", 0, new Dictionary<string, object?>
        {
            ["rolled_back_items"] = stats.RemovedItems,
            ["rolled_back_images"] = stats.RemovedImages,
            ["retained_items"] = stats.RetainedItems,
            ["preserved_chain"] = stats.PreservedChain
        });
    }

    private void RollbackPendingTurnWithTelemetry(ulong? expectedGeneration = null)
    {
        TerraConversationWindow.TurnRollbackStats stats;
        lock (_turnGate)
            stats = RollbackPendingTurnLocked(expectedGeneration);
        EmitRollbackTelemetry(stats);
    }

    /// <inheritdoc />
    public bool RollbackUncommittedZeroActionGeneration(ulong? expectedGeneration)
    {
        if (expectedGeneration is not { } gen)
            return false;

        TerraConversationWindow.TurnRollbackStats stats;
        lock (_turnGate)
        {
            if (_disposed || _isExplicitlyDisconnected || _isPreparingResponse || _activeTurnCts is not null ||
                _activeStreamGeneration != gen ||
                _uncommittedZeroActionRollback is not { } rec ||
                rec.Generation != gen ||
                rec.StateVersion != _conversationStateVersion)
            {
                return false;
            }

            int removedItems = Math.Max(0, _window.ItemCount - rec.WindowSnapshot.ItemCount);
            int removedImages = Math.Max(0, _window.ImageCount - rec.WindowSnapshot.ImageCount);
            _window = rec.WindowSnapshot;
            _completedRealTurnInConversation = rec.CompletedRealTurnInConversation;
            _kvWarmupCompletedRealTurnPrefixes.Clear();
            foreach (var pk in rec.CompletedRealTurnPrefixes)
                _kvWarmupCompletedRealTurnPrefixes.Add(pk);
            _uncommittedZeroActionRollback = null;
            unchecked { _conversationStateVersion++; }
            stats = new TerraConversationWindow.TurnRollbackStats(
                RolledBack: true,
                RemovedItems: removedItems,
                RemovedImages: removedImages,
                RetainedItems: _window.ItemCount,
                PreservedChain: !string.IsNullOrEmpty(_window.PreviousResponseId) && !_window.ChainInvalidated);
        }

        EmitRollbackTelemetry(stats);
        return true;
    }

    private void CommitTerminalOutcomeLocked(
        ModelTurnOutcome outcome,
        KvWarmupPrefixKey turnPrefixKey,
        out ModelTokenUsage? usageToLog,
        out int retainedImages,
        out TerraConversationWindow.TurnRollbackStats rollbackStats,
        bool storeDisabledForTurn = false,
        Uri? responseUri = null,
        ulong? responseGeneration = null,
        UncommittedZeroActionRollbackRecord? zeroActionSnapshot = null)
    {
        usageToLog = null;
        retainedImages = 0;
        rollbackStats = default;
        _uncommittedZeroActionRollback = null;

        if (outcome.CompletedCleanly && !outcome.IsHardSafetyOrZeroUsageStop)
        {
            _window.CommitAssistantTurn(
                outcome.FullText,
                _options.EnableChaining && !storeDisabledForTurn ? outcome.ResponseId : null,
                responseUri);
            if (storeDisabledForTurn)
                _window.InvalidateChain();
            _completedRealTurnInConversation = true;
            RecordCompletedRealTurnPrefixLocked(turnPrefixKey);
            UpdateLastConnectionActivityLocked(_nowProvider());
            usageToLog = outcome.Usage;
            retainedImages = _window.ImageCount;
        }
        else if (outcome.IsHardSafetyOrZeroUsageStop)
        {
            // #179: Filtered, Refused, or explicit 0/0 incomplete atomically rolls back unsynced [user, assistant]
            // items while preserving the healthy prior PreviousResponseId & PreviousResponseUri!
            rollbackStats = RollbackPendingTurnLocked();
            retainedImages = _window.ImageCount;
        }
        else if (outcome.IsIncomplete)
        {
            // PR #53 + #179 R2 P1: non-hard incomplete commits newline-terminated prefix & breaks server chain,
            // while storing a generation+version-scoped snapshot so zero-action incomplete turns can roll back cleanly!
            string committedIncomplete = TrimIncompleteTrailingLine(outcome.FullText);
            _window.CommitAssistantTurn(committedIncomplete, responseId: null);
            _window.InvalidateChain();
            _completedRealTurnInConversation = true;
            RecordCompletedRealTurnPrefixLocked(turnPrefixKey);
            UpdateLastConnectionActivityLocked(_nowProvider());
            usageToLog = outcome.Usage;
            retainedImages = _window.ImageCount;
            if (zeroActionSnapshot is not null && responseGeneration is { } gen)
            {
                _uncommittedZeroActionRollback = zeroActionSnapshot with
                {
                    Generation = gen,
                    StateVersion = _conversationStateVersion
                };
            }
        }
        else
        {
            // Regular Failed / Cancelled: roll back pending turn cleanly while preserving healthy prior chain!
            rollbackStats = RollbackPendingTurnLocked();
            retainedImages = _window.ImageCount;
        }
    }

    private static string TrimIncompleteTrailingLine(string? text)
    {
        if (string.IsNullOrEmpty(text))
            return string.Empty;
        if (text.EndsWith('\n') || text.EndsWith('\r'))
            return text;
        int lastNewline = text.LastIndexOf('\n');
        return lastNewline >= 0 ? text[..(lastNewline + 1)] : string.Empty;
    }

    public Task CompactAfterCompletedTurnAsync(CancellationToken ct = default)
    {
        if (ct.IsCancellationRequested)
            return Task.CompletedTask;

        int pruned = 0;
        lock (_turnGate)
        {
            if (_disposed || _isPreparingResponse || _activeTurnCts is not null ||
                _activeSpeculativeEntry is not null || _promotedAdoptionGate.HasAwaitingRollback ||
                _window.HasPendingTurn || _window.ImageCount < 6)
            {
                return Task.CompletedTask;
            }

            pruned = _window.PruneScreenshotsToRetain(2);
            if (pruned > 0)
                unchecked { _conversationStateVersion++; }
        }

        if (pruned > 0)
        {
            _telemetry.RecordEvent("terra.image_watermark_pruned", 0, new Dictionary<string, object?>
            {
                ["mode"] = "turn_end",
                ["pruned_count"] = pruned,
                ["retained_count"] = 2
            });
        }
        return Task.CompletedTask;
    }

    // MARK: - Isolated Partial ASR Speculative Responses (TTFT-4, PR #53)

    private void RecordSpeculativeSkipped(string reason, string? utteranceId, SpeculativeAttemptState? attempt)
    {
        var fields = new Dictionary<string, object?>
        {
            ["reason"] = reason,
            ["trigger_source"] = attempt?.TriggerSource ?? "speech_stopped",
            ["request_dispatched"] = false
        };
        if (!string.IsNullOrWhiteSpace(utteranceId))
            fields["utterance_id"] = utteranceId.Trim();
        _telemetry.RecordEvent("speculative.skipped", 0, fields);
    }

    public Task<Guid?> StartSpeculativeResponseAsync(ModelTurnRequest request, CancellationToken ct = default) =>
        StartSpeculativeResponseAsync(request, utteranceId: null, attempt: null, ct);

    public Task<Guid?> StartSpeculativeResponseAsync(
        ModelTurnRequest request,
        string? utteranceId,
        SpeculativeAttemptState? attempt,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (ct.IsCancellationRequested || attempt is { IsCancelled: true })
            return Task.FromResult<Guid?>(null);

        if (SpeculativeSkipReason is { } skipReason)
        {
            RecordSpeculativeSkipped(skipReason, utteranceId, attempt);
            return Task.FromResult<Guid?>(null);
        }

        if (string.IsNullOrWhiteSpace(request.UserText) && (request.Images is null || request.Images.Count == 0))
            return Task.FromResult<Guid?>(null);

        if (request.Images is { Count: > 0 })
        {
            foreach (var img in request.Images)
                ValidateAttachment(img);
        }

        // PR #168: Do NOT cancel an in-flight out-of-band (store: false) visual KV warmup inside
        // StartSpeculativeResponseAsync — preserve it across breath pauses & speculative launches so formal Turn 1 can hit!
        CancelPrewarmTasks(includeVisualWarmup: false);

        SpeculativeEntry entry;
        byte[] requestBody;
        CancellationTokenSource? replacedSpecCts;
        List<CancellationTokenSource>? rollbackCancels;
        List<(ModelTokenUsage Usage, string? ReasoningEffort, int RetainedImages)>? abortedUsages;

        lock (_turnGate)
        {
            if (_disposed || _isExplicitlyDisconnected || _isPreparingResponse || _activeTurnCts is not null)
                return Task.FromResult<Guid?>(null);

            _uncommittedZeroActionRollback = null;
            replacedSpecCts = DetachUnpromotedSpeculativeLocked(out rollbackCancels, out abortedUsages);

            // Strictly immutable snapshot of the formal conversation window — NEVER mutates _window!
            // Freeze speculativeUri at serialization time so RunSpeculativeStreamAsync cannot send A's chain to B!
            Uri speculativeUri = _connection.ResponsesUri;
            TerraConversationWindow snapshotWindow = _window.CloneSnapshot();
            if (snapshotWindow.PreviousResponseId is not null &&
                snapshotWindow.PreviousResponseUri is { } prevSpecUri &&
                !IsSameResponsesTarget(speculativeUri, prevSpecUri))
            {
                snapshotWindow.InvalidateChain();
            }
            snapshotWindow.AppendUserTurn(
                request.UserText ?? string.Empty,
                request.Images,
                request.IsContinuation,
                _options.ImageDetail);

            bool useDeltaChain = _options.EnableChaining &&
                                 !string.IsNullOrEmpty(snapshotWindow.PreviousResponseId) &&
                                 !snapshotWindow.ChainInvalidated;

            string effectiveInstructions = string.IsNullOrEmpty(request.Instructions)
                ? _currentInstructions
                : request.Instructions;
            string? reasoningEffort = NormalizeReasoningEffort(request.ReasoningEffort ?? _reasoningEffort ?? _options.DefaultReasoningEffort);
            KvWarmupPrefixKey turnPrefixKey = BuildPrefixKey(effectiveInstructions, snapshotWindow.PromptCacheKey, reasoningEffort);
            requestBody = BuildRequestBodyForWindow(snapshotWindow, effectiveInstructions, useDeltaChain, reasoningEffort);

            var specCts = new CancellationTokenSource();
            entry = new SpeculativeEntry(
                Guid.NewGuid(),
                request,
                _conversationStateVersion,
                turnPrefixKey,
                reasoningEffort,
                specCts,
                utteranceId,
                attempt ?? new SpeculativeAttemptState())
            {
                TargetUri = speculativeUri,
                UsedPreviousResponseId = useDeltaChain,
                TransmittedImageCount = useDeltaChain ? (request.Images?.Count ?? 0) : snapshotWindow.ImageCount
            };
            _activeSpeculativeEntry = entry;
        }

        TryCancel(replacedSpecCts);
        CancelAll(rollbackCancels);
        EmitAbortedSpeculativeUsages(abortedUsages);
        entry.StreamTask = Task.Run(() => RunSpeculativeStreamAsync(entry, requestBody), CancellationToken.None);
        return Task.FromResult<Guid?>(entry.Id);
    }

    public Task<SpeculativePromotionResult> PromoteSpeculativeResponseAsync(Guid id, CancellationToken ct = default)
    {
        if (ct.IsCancellationRequested)
            return Task.FromResult(SpeculativePromotionResult.Failed("cancelled"));

        CancellationTokenSource? toCancelOnFail = null;
        ModelTokenUsage? completedUsageToLog = null;
        string? completedEffort = null;
        int retainedImagesAfterCommit = 0;
        SpeculativePromotionResult result;

        lock (_turnGate)
        {
            var entry = _activeSpeculativeEntry;
            if (entry is null || entry.Id != id)
                return Task.FromResult(SpeculativePromotionResult.Failed("speculative_failed"));

            if (entry.IsDiscarded || entry.IsPromoted)
            {
                _activeSpeculativeEntry = null;
                return Task.FromResult(SpeculativePromotionResult.Failed("cancelled"));
            }

            if (entry.SawError || entry.IsIncomplete || entry.TerminalMetadata?.IsHardSafetyOrZeroUsageStop == true)
            {
                string failReason = entry.TerminalMetadata?.IsHardSafetyOrZeroUsageStop == true
                    ? entry.TerminalMetadata.TelemetryStatus
                    : (entry.SawError ? "speculative_failed" : "speculative_incomplete");
                ResponseTerminalMetadata? failMeta = entry.TerminalMetadata is { } rawFailMeta
                    ? rawFailMeta with { RetainedImageCount = _window.ImageCount }
                    : null;
                bool logUnadoptedHardStop = failMeta?.IsHardSafetyOrZeroUsageStop == true && !entry.TerminalTelemetryLogged;
                if (logUnadoptedHardStop)
                    entry.TerminalTelemetryLogged = true;
                entry.IsDiscarded = true;
                _activeSpeculativeEntry = null;
                toCancelOnFail = entry.Cts;
                result = SpeculativePromotionResult.Failed(failReason, failMeta);
                if (logUnadoptedHardStop && failMeta is not null)
                    _telemetry.RecordEvent("response.terminal", 0, failMeta.ToTelemetryFields());
            }
            else if (entry.BaseVersion != _conversationStateVersion ||
                     _disposed ||
                     _isExplicitlyDisconnected ||
                     _isPreparingResponse ||
                     _activeTurnCts is not null)
            {
                entry.IsDiscarded = true;
                _activeSpeculativeEntry = null;
                toCancelOnFail = entry.Cts;
                result = SpeculativePromotionResult.Failed("speculative_failed");
            }
            else
            {
                // PR #111: Snapshot pre-promote formal state BEFORE mutating _window so two-phase adoption
                // can either confirm (immediately releasing rollback) or atomically undo all pre-confirm mutations!
                _uncommittedZeroActionRollback = null;
                if (_window.HasPendingTurn)
                    _window.RollbackIncompleteTurnWithStats();
                TerraConversationWindow prePromoteWindow = _window.CloneSnapshot();
                bool prePromoteCompletedReal = _completedRealTurnInConversation;
                var prePromotePrefixes = new HashSet<KvWarmupPrefixKey>(_kvWarmupCompletedRealTurnPrefixes);
                ulong promotedGeneration = NextGeneration();

                _window.AppendUserTurn(
                    entry.Request.UserText ?? string.Empty,
                    entry.Request.Images,
                    entry.Request.IsContinuation,
                    _options.ImageDetail);
                unchecked { _conversationStateVersion++; }
                ulong postPromoteVersion = _conversationStateVersion;

                var snapshot = new SpeculativePromotionSnapshot(
                    Id: entry.Id,
                    ReceivedResponseCreated: entry.ReceivedResponseCreated,
                    BufferedDeltas: entry.BufferedDeltas.ToArray(),
                    FullAssistantTextIfNoDeltas: entry.FullAssistantTextIfNoDeltas,
                    IsCompleted: entry.IsCompleted,
                    IsIncomplete: entry.IsIncomplete,
                    ResponseId: entry.ResponseId,
                    Usage: entry.Usage,
                    ResponseGeneration: promotedGeneration,
                    TerminalMetadata: entry.TerminalMetadata is { } snapMeta
                        ? snapMeta with { RetainedImageCount = _window.ImageCount }
                        : null);
                entry.BufferedDeltas.Clear();
                entry.FullAssistantTextIfNoDeltas = null;

                if (entry.IsCompleted)
                {
                    if (!entry.IsIncomplete && !entry.SawError && entry.TerminalMetadata?.IsHardSafetyOrZeroUsageStop != true)
                    {
                        _window.CommitAssistantTurn(
                            entry.AccumulatedText.ToString(),
                            _options.EnableChaining ? entry.ResponseId : null,
                            entry.TargetUri);
                        _completedRealTurnInConversation = true;
                        RecordCompletedRealTurnPrefixLocked(entry.TurnPrefixKey);
                        completedUsageToLog = entry.Usage;
                        completedEffort = entry.ReasoningEffort;
                        retainedImagesAfterCommit = _window.ImageCount;
                    }
                    else if (entry.IsIncomplete && !entry.SawError && entry.TerminalMetadata?.IsHardSafetyOrZeroUsageStop != true)
                    {
                        // Align with CommitTerminalOutcomeLocked (PR #108 + #179 R2 P1): commit completed
                        // newline-terminated prefix & break chain, while storing zero-action rollback snapshot!
                        string committedPrefix = TrimIncompleteTrailingLine(entry.AccumulatedText.ToString());
                        _window.CommitAssistantTurn(committedPrefix, responseId: null);
                        _window.InvalidateChain();
                        _completedRealTurnInConversation = true;
                        RecordCompletedRealTurnPrefixLocked(entry.TurnPrefixKey);
                        completedUsageToLog = entry.Usage;
                        completedEffort = entry.ReasoningEffort;
                        retainedImagesAfterCommit = _window.ImageCount;
                        _uncommittedZeroActionRollback = new UncommittedZeroActionRollbackRecord(
                            promotedGeneration,
                            _conversationStateVersion,
                            prePromoteWindow.CloneSnapshot(),
                            prePromoteCompletedReal,
                            new HashSet<KvWarmupPrefixKey>(prePromotePrefixes));
                    }
                    else
                    {
                        _window.RollbackIncompleteTurnWithStats();
                        retainedImagesAfterCommit = _window.ImageCount;
                    }

                    if (entry.TerminalMetadata is { } doneMeta)
                    {
                        ResponseTerminalMetadata enrichedDoneMeta = doneMeta with { RetainedImageCount = _window.ImageCount };
                        entry.TerminalMetadata = enrichedDoneMeta;
                        snapshot = snapshot with { TerminalMetadata = enrichedDoneMeta };
                        if (!entry.TerminalTelemetryLogged)
                        {
                            entry.TerminalTelemetryLogged = true;
                            _telemetry.RecordEvent("response.terminal", 0, enrichedDoneMeta.ToTelemetryFields());
                        }
                    }

                    _activeStreamGeneration = promotedGeneration;
                    entry.IsPromoted = true;
                    entry.PromotedGeneration = promotedGeneration;
                    _activeSpeculativeEntry = null;
                }
                else
                {
                    _activeStreamGeneration = promotedGeneration;
                    entry.IsPromoted = true;
                    entry.PromotedGeneration = promotedGeneration;
                    entry.PrePromoteZeroActionSnapshot = new UncommittedZeroActionRollbackRecord(
                        promotedGeneration,
                        postPromoteVersion,
                        prePromoteWindow.CloneSnapshot(),
                        prePromoteCompletedReal,
                        new HashSet<KvWarmupPrefixKey>(prePromotePrefixes));
                    _activePromotedSpeculativeId = entry.Id;
                    _activeTurnCts = entry.Cts;
                    _activeSpeculativeEntry = null;
                    _promotedEntries[entry.Id] = entry;
                }

                var rollbackSnapshot = new PromotedSpeculativeRollbackSnapshot(
                    Id: entry.Id,
                    PromotedGeneration: promotedGeneration,
                    PostPromoteVersion: postPromoteVersion,
                    WindowSnapshot: prePromoteWindow,
                    CompletedRealTurnInConversation: prePromoteCompletedReal,
                    CompletedRealTurnPrefixes: prePromotePrefixes,
                    CompletedUsage: completedUsageToLog,
                    ReasoningEffort: completedEffort,
                    RetainedImagesAfterCommit: retainedImagesAfterCommit);
                _promotedAdoptionGate.MarkAwaitingAdoption(promotedGeneration, rollbackSnapshot);

                result = SpeculativePromotionResult.Success(snapshot);
            }
        }

        TryCancel(toCancelOnFail);
        return Task.FromResult(result);
    }

    /// <summary>
    /// Confirms formal turn adoption of a promoted speculative response, immediately releasing its pre-promote
    /// rollback snapshot and emitting any completed speculative usage telemetry as <c>promoted: true</c> (PR #111).
    /// </summary>
    public bool TryConfirmPromotedSpeculativeAdoption(ulong responseGeneration)
    {
        PromotedSpeculativeRollbackSnapshot? confirmed = null;
        bool adopted;
        lock (_turnGate)
        {
            if (_disposed || _isExplicitlyDisconnected || _activeStreamGeneration != responseGeneration)
                return false;
            adopted = _promotedAdoptionGate.TryConfirmAdoption(responseGeneration, out confirmed);
        }
        if (adopted && confirmed?.CompletedUsage is { } usage)
            EmitSpeculativeUsage(usage, confirmed.ReasoningEffort, confirmed.RetainedImagesAfterCommit, promoted: true);
        return adopted;
    }

    /// <inheritdoc />
    public ResponseTerminalMetadata? TryGetPromotedSpeculativeTerminalMetadata(Guid id, ulong? expectedGeneration = null)
    {
        lock (_turnGate)
        {
            if (_promotedEntries.TryGetValue(id, out var entry) &&
                (!expectedGeneration.HasValue || entry.PromotedGeneration == expectedGeneration.Value))
            {
                return entry.TerminalMetadata;
            }
            return null;
        }
    }

    /// <summary>
    /// Aborts a prepared speculative promotion strictly BEFORE <see cref="ConfirmPromotedSpeculativeAdoption"/>:
    /// cancels any active stream, verifies exact <paramref name="id"/> match, atomically restores pre-promote
    /// conversation &amp; chain state, and logs any completed speculative usage as <c>promoted: false</c> (PR #111).
    /// Once confirmed, this is a strict no-op (never rolls back adopted formal history!).
    /// </summary>
    public Task AbortSpeculativePromotionAsync(Guid id, ulong? responseGeneration = null)
    {
        _ = AbortSpeculativePromotionCore(id, responseGeneration);
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task<ResponseTerminalMetadata?> AbortSpeculativePromotionWithMetadataAsync(Guid id, ulong? responseGeneration = null) =>
        Task.FromResult(AbortSpeculativePromotionCore(id, responseGeneration));

    private ResponseTerminalMetadata? AbortSpeculativePromotionCore(Guid id, ulong? responseGeneration)
    {
        CancellationTokenSource? unpromotedCancel = null;
        List<CancellationTokenSource>? rollbackCancels = null;
        PromotedSpeculativeRollbackSnapshot? aborted = null;
        SpeculativeEntry? leakedPromoted = null;
        ResponseTerminalMetadata? capturedTerminalMeta = null;
        lock (_turnGate)
        {
            if (_activeSpeculativeEntry is { } unpromoted && unpromoted.Id == id)
            {
                capturedTerminalMeta = unpromoted.TerminalMetadata;
                unpromoted.IsDiscarded = true;
                _activeSpeculativeEntry = null;
                unpromotedCancel = unpromoted.Cts;
            }
            if (_promotedEntries.TryGetValue(id, out var livePromoted) &&
                (!responseGeneration.HasValue || livePromoted.PromotedGeneration == responseGeneration.Value))
            {
                capturedTerminalMeta ??= livePromoted.TerminalMetadata;
            }
            aborted = _promotedAdoptionGate.AbortAdoption(responseGeneration, id);
            if (aborted is not null)
            {
                _uncommittedZeroActionRollback = null;
                RestorePromotedSpeculativeRollbackLocked(aborted, ref rollbackCancels);
            }
            // Always clean up _promotedEntries even if a hard-stop during AwaitingAdoption already rolled back _window!
            if (aborted is not null && _promotedEntries.Remove(id, out var residual))
            {
                capturedTerminalMeta ??= residual.TerminalMetadata;
                leakedPromoted = residual;
                _ = residual.Attempt.CancelAndQueryDispatched();
                rollbackCancels ??= [];
                rollbackCancels.Add(residual.Cts);
                if (_activePromotedSpeculativeId == id)
                    _activePromotedSpeculativeId = null;
                if (ReferenceEquals(_activeTurnCts, residual.Cts))
                    _activeTurnCts = null;
            }
        }
        TryCancel(unpromotedCancel);
        CancelAll(rollbackCancels);
        leakedPromoted?.CompletionTcs.TrySetCanceled();
        if (aborted?.CompletedUsage is { } usage)
            EmitSpeculativeUsage(usage, aborted.ReasoningEffort, aborted.RetainedImagesAfterCommit, promoted: false);
        return capturedTerminalMeta;
    }

    public async Task<ModelTurnOutcome> AwaitPromotedSpeculativeResponseAsync(
        Guid id,
        Action<string> onTextDelta,
        ulong? expectedGeneration,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(onTextDelta);

        SpeculativeEntry? entry;

        // Strictly drain PostPromoteDeltas in FIFO order BEFORE installing LiveDeltaCallback inside the same
        // _turnGate acquisition so the SSE thread and caller thread NEVER invoke onTextDelta concurrently or out of order.
        // Re-check hard safety/zero-usage stop before EVERY delta so a mid-replay terminal hard stop halts immediately!
        while (true)
        {
            string[]? queuedBatch = null;
            lock (_turnGate)
            {
                if (!_promotedEntries.TryGetValue(id, out entry))
                    throw new AssistantException("Promoted speculative stream was not found.");

                if (expectedGeneration is { } exp &&
                    (entry.PromotedGeneration != exp || _activeStreamGeneration != exp))
                {
                    throw new OperationCanceledException(ct);
                }

                if (entry.TerminalMetadata?.IsHardSafetyOrZeroUsageStop == true)
                {
                    entry.PostPromoteDeltas.Clear();
                    break;
                }

                if (entry.PostPromoteDeltas.Count > 0)
                {
                    queuedBatch = entry.PostPromoteDeltas.ToArray();
                    entry.PostPromoteDeltas.Clear();
                }
                else
                {
                    SpeculativeEntry liveEntry = entry;
                    entry.LiveDeltaCallback = delta =>
                    {
                        lock (_turnGate)
                        {
                            if (expectedGeneration is { } gen && _activeStreamGeneration != gen)
                                return;
                            if (liveEntry.TerminalMetadata?.IsHardSafetyOrZeroUsageStop == true)
                                return;
                        }
                        onTextDelta(delta);
                    };
                    break;
                }
            }

            bool hardStoppedMidBatch = false;
            foreach (string delta in queuedBatch)
            {
                ct.ThrowIfCancellationRequested();
                lock (_turnGate)
                {
                    if (expectedGeneration is { } gen && _activeStreamGeneration != gen)
                        throw new OperationCanceledException(ct);
                    if (entry.TerminalMetadata?.IsHardSafetyOrZeroUsageStop == true)
                    {
                        entry.PostPromoteDeltas.Clear();
                        hardStoppedMidBatch = true;
                    }
                }
                if (hardStoppedMidBatch)
                    break;
                onTextDelta(delta);
            }
            if (hardStoppedMidBatch)
                break;
        }

        using var reg = ct.Register(() =>
        {
            _ = CancelPromotedSpeculativeResponseAsync(id);
        });

        try
        {
            return await entry.CompletionTcs.Task.WaitAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            lock (_turnGate)
                _promotedEntries.Remove(id);
        }
    }

    public Task DiscardSpeculativeResponseAsync(Guid id)
    {
        CancellationTokenSource? toCancel = null;
        lock (_turnGate)
        {
            if (_activeSpeculativeEntry is { } entry && entry.Id == id)
            {
                entry.IsDiscarded = true;
                _ = entry.Attempt.CancelAndQueryDispatched();
                _activeSpeculativeEntry = null;
                toCancel = entry.Cts;
            }
        }
        TryCancel(toCancel);
        return Task.CompletedTask;
    }

    public Task CancelPromotedSpeculativeResponseAsync(Guid id)
    {
        CancellationTokenSource? toCancel = null;
        List<CancellationTokenSource>? rollbackCancels = null;
        PromotedSpeculativeRollbackSnapshot? abortedAwaiting = null;
        SpeculativeEntry? removedPromoted = null;
        TerraConversationWindow.TurnRollbackStats rollbackStats = default;

        lock (_turnGate)
        {
            if (_activeSpeculativeEntry is { } unpromoted && unpromoted.Id == id)
            {
                unpromoted.IsDiscarded = true;
                _activeSpeculativeEntry = null;
                toCancel = unpromoted.Cts;
            }
            else if (_promotedAdoptionGate.AbortAdoption(generation: null, id) is { } awaitingRb)
            {
                // PR #111 Round-1 P1: If still awaiting formal adoption, atomically restore pre-promote snapshot
                // and clear HasAwaitingRollback so CompactAfterCompletedTurnAsync is never permanently blocked!
                _uncommittedZeroActionRollback = null;
                abortedAwaiting = awaitingRb;
                RestorePromotedSpeculativeRollbackLocked(awaitingRb, ref rollbackCancels);
            }
            else if (_activePromotedSpeculativeId == id)
            {
                _uncommittedZeroActionRollback = null;
                if (_window.HasPendingTurn)
                    rollbackStats = RollbackPendingTurnLocked();
                _activeStreamGeneration = NextGeneration();
                _activePromotedSpeculativeId = null;
                toCancel = _activeTurnCts;
                _activeTurnCts = null;
                if (_promotedEntries.Remove(id, out var pe))
                {
                    removedPromoted = pe;
                    toCancel ??= pe.Cts;
                }
            }
            else if (_promotedEntries.Remove(id, out var orphan))
            {
                if (_uncommittedZeroActionRollback is { } rec && rec.Generation == orphan.PromotedGeneration)
                    _uncommittedZeroActionRollback = null;
                removedPromoted = orphan;
                toCancel = orphan.Cts;
            }
        }
        TryCancel(toCancel);
        CancelAll(rollbackCancels);
        if (abortedAwaiting?.CompletedUsage is { } usage)
            EmitSpeculativeUsage(usage, abortedAwaiting.ReasoningEffort, abortedAwaiting.RetainedImagesAfterCommit, promoted: false);
        removedPromoted?.CompletionTcs.TrySetCanceled();
        EmitRollbackTelemetry(rollbackStats);
        return Task.CompletedTask;
    }

    private async Task RunSpeculativeStreamAsync(SpeculativeEntry entry, byte[] requestBody)
    {
        var token = entry.Cts.Token;
        TimeSpan requestTimeout = _options.RequestTimeout ?? TimeSpan.FromSeconds(60);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(requestTimeout);
        var linkedToken = deadline.Token;

        bool sawRateLimitInAttempt = false;
        double startedAt = _nowProvider();
        try
        {
            Uri turnUri = entry.TargetUri ?? _connection.ResponsesUri;
            entry.TargetUri = turnUri;
            var authHeaders = await _connection.GetWebSocketAuthHeadersForTargetAsync(turnUri, linkedToken).ConfigureAwait(false);
            linkedToken.ThrowIfCancellationRequested();

            int rateLimitRetries = 0;
            double plannedBackoffSeconds = 0.0;
            bool emittedOutput = false;

            while (true)
            {
                sawRateLimitInAttempt = false;
                HttpClient? httpClient = null;
                bool isPromotedNow;
                lock (_turnGate)
                {
                    if (entry.IsDiscarded || _disposed || _isExplicitlyDisconnected)
                        return;
                    isPromotedNow = entry.IsPromoted;
                    if (!isPromotedNow && SpeculativeSkipReason is { } skipReason)
                    {
                        entry.SawError = true;
                        entry.ErrorMessage = skipReason;
                        RecordSpeculativeSkipped(skipReason, entry.UtteranceId, entry.Attempt);
                        return;
                    }
                    if (isPromotedNow && entry.PromotedGeneration is { } gen && _activeStreamGeneration != gen)
                        return;
                    if (_streamExecutorOverride is null)
                        httpClient = EnsureHttpClientLocked();
                }

                // PR #111 (Round-1 P1 fix): Unconditionally enforce Attempt cancellation before HTTP dispatch!
                // Initial send MUST win Pending -> Dispatched CAS; only genuine 429 retries reuse WasDispatched.
                if (rateLimitRetries == 0)
                {
                    if (!entry.Attempt.TryMarkDispatched())
                    {
                        if (entry.Attempt.DispatchGuard is not null)
                            RecordSpeculativeSkipped("decision_revoked", entry.UtteranceId, entry.Attempt);
                        HandleSpeculativeCancelled(entry);
                        return;
                    }
                }
                else if (entry.Attempt.IsCancelled)
                {
                    HandleSpeculativeCancelled(entry);
                    return;
                }

                using var httpRequest = new HttpRequestMessage(HttpMethod.Post, turnUri);
                ApplyAuthHeaders(httpRequest, authHeaders);
                httpRequest.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
                httpRequest.Content = new ByteArrayContent(requestBody);
                httpRequest.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");

                using var response = _streamExecutorOverride is not null
                    ? await _streamExecutorOverride(httpRequest, linkedToken).ConfigureAwait(false)
                    : await httpClient!.SendAsync(httpRequest, HttpCompletionOption.ResponseHeadersRead, linkedToken)
                        .ConfigureAwait(false);

                lock (_turnGate)
                    UpdateLastConnectionActivityLocked(_nowProvider());

                if (response.StatusCode == HttpStatusCode.TooManyRequests)
                {
                    sawRateLimitInAttempt = true;
                    _rateLimitGate.Arm(TerraRateLimitGate.ExtractRetryAfterSeconds(response));
                }

                if (!response.IsSuccessStatusCode)
                {
                    string detail = await ReadBoundedStringAsync(response.Content, 4096, linkedToken).ConfigureAwait(false);
                    if (response.StatusCode == HttpStatusCode.TooManyRequests || TerraRateLimitGate.IsRateLimitMessage(detail))
                    {
                        sawRateLimitInAttempt = true;
                        double? hinted = TerraRateLimitGate.ExtractRetryAfterSeconds(response, detail);
                        _rateLimitGate.Arm(hinted);
                        bool promotedForRetry;
                        lock (_turnGate)
                            promotedForRetry = entry.IsPromoted && entry.PromotedGeneration is { } g && _activeStreamGeneration == g;

                        if (!promotedForRetry)
                        {
                            _telemetry.RecordEvent("terra.rate_limited", 0, new Dictionary<string, object?>
                            {
                                ["source"] = "speculative",
                                ["cooldown_seconds"] = Math.Round(_rateLimitGate.RemainingSeconds, 1),
                                ["retry_delay_ms"] = 0,
                                ["output_started"] = emittedOutput
                            });
                            HandleSpeculativeFailure(entry, ServiceError(HttpStatusCode.TooManyRequests, _options.Model).Message, detail, preserveChainOnRateLimit: true);
                            return;
                        }

                        double delaySec = 0.0;
                        bool canRetry = !emittedOutput && TryComputeRateLimitRetryDelay(
                            hinted,
                            rateLimitRetries,
                            Math.Max(0.0, _nowProvider() - startedAt),
                            plannedBackoffSeconds,
                            requestTimeout.TotalSeconds,
                            out delaySec);
                        _telemetry.RecordEvent("terra.rate_limited", 0, new Dictionary<string, object?>
                        {
                            ["source"] = "http",
                            ["cooldown_seconds"] = Math.Round(_rateLimitGate.RemainingSeconds, 1),
                            ["retry_delay_ms"] = (int)Math.Round(delaySec * 1000.0),
                            ["retry_attempt"] = canRetry ? rateLimitRetries + 1 : rateLimitRetries,
                            ["output_started"] = emittedOutput
                        });
                        if (canRetry)
                        {
                            rateLimitRetries++;
                            plannedBackoffSeconds += delaySec;
                            RateLimitRetryScheduled?.Invoke(rateLimitRetries, MaxRateLimitRetries, delaySec);
                            await _retrySleep(delaySec, linkedToken).ConfigureAwait(false);
                            continue;
                        }

                        HandleSpeculativeFailure(entry, RateLimitExhaustedMessage, detail, preserveChainOnRateLimit: true);
                        return;
                    }

                    if (response.StatusCode == HttpStatusCode.BadRequest &&
                        TryBuildHttpContentFilterOutcome(response, detail, entry.UsedPreviousResponseId, entry.TransmittedImageCount, retainedImages: 0) is { } specFilterOutcome)
                    {
                        HandleSpeculativeTerminalOutcome(entry, specFilterOutcome);
                        return;
                    }

                    HandleSpeculativeFailure(entry, ServiceError(response.StatusCode, _options.Model, AzureConnection.TryExtractBearerToken(httpRequest)).Message, detail);
                    return;
                }

                if (!string.Equals(response.Content.Headers.ContentType?.MediaType, "text/event-stream",
                    StringComparison.OrdinalIgnoreCase))
                {
                    HandleSpeculativeFailure(entry, "Azure Responses did not return a text/event-stream payload.");
                    return;
                }

                string? specRequestId = ExtractRequestId(response);
                int specHttpStatus = (int)response.StatusCode;
                await using var stream = await response.Content.ReadAsStreamAsync(linkedToken).ConfigureAwait(false);
                var decoder = new TerraSseDecoder(delta =>
                {
                    if (!string.IsNullOrEmpty(delta))
                        emittedOutput = true;
                    HandleSpeculativeDelta(entry, delta);
                });
                bool receivedTerminal = false;

                try
                {
                    await foreach (var item in SseParser.Create(stream).EnumerateAsync(linkedToken).ConfigureAwait(false))
                    {
                        linkedToken.ThrowIfCancellationRequested();
                        lock (_turnGate)
                        {
                            if (entry.IsDiscarded)
                                return;
                            if (entry.IsPromoted && entry.PromotedGeneration is { } gen && _activeStreamGeneration != gen)
                                return;
                        }

                        if (item.Data == "[DONE]")
                            break;

                        if (item.Data.Contains("\"response.created\"", StringComparison.Ordinal))
                        {
                            lock (_turnGate)
                                entry.ReceivedResponseCreated = true;
                        }

                        if (decoder.Read(item.Data) is { } outcome)
                        {
                            receivedTerminal = true;
                            ModelTurnOutcome enriched = EnrichTerminalOutcome(
                                outcome,
                                specHttpStatus,
                                specRequestId,
                                entry.UsedPreviousResponseId,
                                entry.TransmittedImageCount,
                                retainedImages: 0);
                            HandleSpeculativeTerminalOutcome(entry, enriched);
                            return;
                        }
                    }
                }
                catch (TerraStreamRateLimitException rateEx)
                {
                    if (receivedTerminal)
                        return;
                    if (decoder.TryBuildEofRefusalFallback() is { } refusalAfterRateLimit)
                    {
                        receivedTerminal = true;
                        ModelTurnOutcome enrichedRefusal = EnrichTerminalOutcome(
                            refusalAfterRateLimit,
                            specHttpStatus,
                            specRequestId,
                            entry.UsedPreviousResponseId,
                            entry.TransmittedImageCount,
                            retainedImages: 0);
                        HandleSpeculativeTerminalOutcome(entry, enrichedRefusal);
                        return;
                    }
                    sawRateLimitInAttempt = true;
                    double? hinted = TerraRateLimitGate.ExtractRetryAfterSeconds(response, rateEx.Message);
                    _rateLimitGate.Arm(hinted);
                    bool promotedForRetry;
                    lock (_turnGate)
                        promotedForRetry = entry.IsPromoted && entry.PromotedGeneration is { } g && _activeStreamGeneration == g;

                    double delaySec = 0.0;
                    bool canRetry = promotedForRetry && !emittedOutput && !decoder.HasRefusalContent && TryComputeRateLimitRetryDelay(
                        hinted,
                        rateLimitRetries,
                        Math.Max(0.0, _nowProvider() - startedAt),
                        plannedBackoffSeconds,
                        requestTimeout.TotalSeconds,
                        out delaySec);
                    _telemetry.RecordEvent("terra.rate_limited", 0, new Dictionary<string, object?>
                    {
                        ["source"] = promotedForRetry ? "sse" : "speculative",
                        ["cooldown_seconds"] = Math.Round(_rateLimitGate.RemainingSeconds, 1),
                        ["retry_delay_ms"] = (int)Math.Round(delaySec * 1000.0),
                        ["retry_attempt"] = canRetry ? rateLimitRetries + 1 : rateLimitRetries,
                        ["output_started"] = emittedOutput
                    });
                    if (canRetry)
                    {
                        rateLimitRetries++;
                        plannedBackoffSeconds += delaySec;
                        RateLimitRetryScheduled?.Invoke(rateLimitRetries, MaxRateLimitRetries, delaySec);
                        await _retrySleep(delaySec, linkedToken).ConfigureAwait(false);
                        continue;
                    }
                    HandleSpeculativeFailure(entry, RateLimitExhaustedMessage, rateEx.Message, preserveChainOnRateLimit: true);
                    return;
                }
                catch (Exception streamDropEx) when (!receivedTerminal && !linkedToken.IsCancellationRequested &&
                    streamDropEx is HttpRequestException or IOException or InvalidDataException or JsonException &&
                    decoder.TryBuildEofRefusalFallback() is { } droppedSpecRefusal)
                {
                    receivedTerminal = true;
                    ModelTurnOutcome enrichedDrop = EnrichTerminalOutcome(
                        droppedSpecRefusal,
                        specHttpStatus,
                        specRequestId,
                        entry.UsedPreviousResponseId,
                        entry.TransmittedImageCount,
                        retainedImages: 0);
                    HandleSpeculativeTerminalOutcome(entry, enrichedDrop);
                    return;
                }

                if (!receivedTerminal)
                {
                    if (decoder.TryBuildEofRefusalFallback() is { } refusalFallback)
                    {
                        ModelTurnOutcome enrichedFallback = EnrichTerminalOutcome(
                            refusalFallback,
                            specHttpStatus,
                            specRequestId,
                            entry.UsedPreviousResponseId,
                            entry.TransmittedImageCount,
                            retainedImages: 0);
                        HandleSpeculativeTerminalOutcome(entry, enrichedFallback);
                        return;
                    }
                    HandleSpeculativeFailure(entry, "Promoted speculative stream ended before completion.");
                }
                return;
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            HandleSpeculativeCancelled(entry);
        }
        catch (OperationCanceledException)
        {
            HandleSpeculativeFailure(entry, "Azure Responses request timed out.", preserveChainOnRateLimit: sawRateLimitInAttempt);
        }
        catch (Exception ex)
        {
            HandleSpeculativeFailure(
                entry,
                ex is AssistantException ? ex.Message : $"Speculative stream error: {ex.Message}",
                preserveChainOnRateLimit: sawRateLimitInAttempt);
        }
        finally
        {
            lock (_turnGate)
            {
                if (entry.IsPromoted && entry.PromotedGeneration is { } gen && _activeStreamGeneration == gen)
                {
                    if (ReferenceEquals(_activeTurnCts, entry.Cts))
                        _activeTurnCts = null;
                    if (_activePromotedSpeculativeId == entry.Id)
                        _activePromotedSpeculativeId = null;
                }
                if (entry.IsDiscarded || (entry.IsPromoted && entry.PromotedGeneration is { } g2 && _activeStreamGeneration != g2))
                    _promotedEntries.Remove(entry.Id);
            }
            // Guarantee any waiter on CompletionTcs can NEVER hang if an early return bypassed Catch/Terminal handlers.
            entry.CompletionTcs.TrySetCanceled();
            try { entry.Cts.Dispose(); } catch { }
        }
    }

    private void HandleSpeculativeDelta(SpeculativeEntry entry, string delta)
    {
        if (string.IsNullOrEmpty(delta))
            return;

        Action<string>? liveCallback = null;
        lock (_turnGate)
        {
            if (entry.IsDiscarded)
                return;
            entry.AccumulatedText.Append(delta);
            if (!entry.IsPromoted)
            {
                entry.BufferedDeltas.Add(delta);
                return;
            }
            if (entry.PromotedGeneration is { } gen && _activeStreamGeneration != gen)
                return;
            if (entry.LiveDeltaCallback is not null)
                liveCallback = entry.LiveDeltaCallback;
            else
                entry.PostPromoteDeltas.Add(delta);
        }

        liveCallback?.Invoke(delta);
    }

    private void HandleSpeculativeTerminalOutcome(SpeculativeEntry entry, ModelTurnOutcome outcome)
    {
        ModelTokenUsage? usageToLog = null;
        int retainedImages = 0;
        bool? immediatePromoted = null;
        TerraConversationWindow.TurnRollbackStats rollbackStats = default;
        ModelTurnOutcome finalOutcome;
        bool didAbortAwaitingFailure = false;
        PromotedSpeculativeRollbackSnapshot? abortedAwaitingFail = null;
        List<CancellationTokenSource>? abortedAwaitingCancels = null;
        ResponseTerminalMetadata? terminalMetaToLog = null;

        lock (_turnGate)
        {
            if (entry.IsDiscarded)
                return;

            entry.ResponseId = outcome.ResponseId;
            entry.Usage = outcome.Usage;
            entry.IsIncomplete = outcome.IsIncomplete;
            entry.TerminalMetadata = outcome.TerminalMetadata;
            entry.IsCompleted = true;
            if (entry.AccumulatedText.Length == 0 && !string.IsNullOrEmpty(outcome.FullText))
            {
                entry.AccumulatedText.Append(outcome.FullText);
                if (!entry.IsPromoted && entry.BufferedDeltas.Count == 0)
                    entry.FullAssistantTextIfNoDeltas = outcome.FullText;
            }

            if (!entry.IsPromoted)
            {
                if (outcome.TerminalMetadata is { } unpromotedMeta)
                    entry.TerminalMetadata = unpromotedMeta with { RetainedImageCount = _window.ImageCount };
                if ((!outcome.CompletedCleanly && !outcome.IsIncomplete) || outcome.IsHardSafetyOrZeroUsageStop)
                {
                    entry.SawError = true;
                    entry.ErrorMessage = $"Speculative response ended with status '{outcome.Status}'.";
                }
                return;
            }

            if (entry.PromotedGeneration is { } gen && _activeStreamGeneration != gen)
            {
                entry.CompletionTcs.TrySetCanceled();
                return;
            }

            // PR #111 Round-2 P1 #3 + #179: Non-rate-limit regular Failed/Cancelled SSE outcomes arriving
            // while still Phase.AwaitingAdoption MUST atomically abort & restore pre-promote state.
            // Hard safety/zero-usage stops instead flow through CommitTerminalOutcomeLocked below so _window
            // rolls back cleanly (preserving healthy prior chain) AND CompletionTcs delivers typed TerminalMetadata!
            if (!outcome.CompletedCleanly && !outcome.IsIncomplete && !outcome.IsHardSafetyOrZeroUsageStop &&
                entry.PromotedGeneration is { } failGen &&
                _promotedAdoptionGate.AbortAdoption(failGen, entry.Id) is { } awaitingFailRb)
            {
                List<CancellationTokenSource>? failCancels = null;
                RestorePromotedSpeculativeRollbackLocked(awaitingFailRb, ref failCancels);
                // Release lock via local cleanup after exiting lock below:
                _ = entry.Attempt.CancelAndQueryDispatched();
                entry.SawError = true;
                entry.ErrorMessage = $"Speculative response ended with status '{outcome.Status}'.";
                abortedAwaitingFail = awaitingFailRb;
                abortedAwaitingCancels = failCancels;
                ResponseTerminalMetadata? updatedFailMeta = outcome.TerminalMetadata is { } fm
                    ? fm with { RetainedImageCount = _window.ImageCount }
                    : null;
                if (updatedFailMeta is not null && !entry.TerminalTelemetryLogged)
                {
                    entry.TerminalTelemetryLogged = true;
                    terminalMetaToLog = updatedFailMeta;
                }
                finalOutcome = outcome with { ResponseGeneration = entry.PromotedGeneration, TerminalMetadata = updatedFailMeta };
                didAbortAwaitingFailure = true;
            }
            else
            {
                CommitTerminalOutcomeLocked(
                    outcome,
                    entry.TurnPrefixKey,
                    out usageToLog,
                    out retainedImages,
                    out rollbackStats,
                    responseUri: entry.TargetUri,
                    responseGeneration: entry.PromotedGeneration,
                    zeroActionSnapshot: entry.PrePromoteZeroActionSnapshot);
                if (usageToLog is { } u)
                {
                    immediatePromoted = entry.PromotedGeneration is { } pGen
                        ? _promotedAdoptionGate.TryRecordOrBufferUsage(pGen, u, entry.ReasoningEffort, retainedImages)
                        : true;
                }

                if (ReferenceEquals(_activeTurnCts, entry.Cts))
                    _activeTurnCts = null;
                if (_activePromotedSpeculativeId == entry.Id)
                    _activePromotedSpeculativeId = null;

                ResponseTerminalMetadata? updatedMeta = outcome.TerminalMetadata is { } tm
                    ? tm with { RetainedImageCount = retainedImages }
                    : null;
                if (updatedMeta is not null && !entry.TerminalTelemetryLogged)
                {
                    entry.TerminalTelemetryLogged = true;
                    terminalMetaToLog = updatedMeta;
                }
                finalOutcome = outcome with { ResponseGeneration = entry.PromotedGeneration, TerminalMetadata = updatedMeta };
            }
        }

        if (terminalMetaToLog is not null)
            _telemetry.RecordEvent("response.terminal", 0, terminalMetaToLog.ToTelemetryFields());

        if (didAbortAwaitingFailure)
        {
            CancelAll(abortedAwaitingCancels);
            if (abortedAwaitingFail?.CompletedUsage is { } failUsage)
                EmitSpeculativeUsage(failUsage, abortedAwaitingFail.ReasoningEffort, abortedAwaitingFail.RetainedImagesAfterCommit, promoted: false);
            entry.CompletionTcs.TrySetResult(finalOutcome);
            return;
        }

        EmitRollbackTelemetry(rollbackStats);
        if (usageToLog is { } usage && immediatePromoted is { } promotedFlag)
            EmitSpeculativeUsage(usage, entry.ReasoningEffort, retainedImages, promotedFlag);

        entry.CompletionTcs.TrySetResult(finalOutcome);
    }

    private void HandleSpeculativeFailure(
        SpeculativeEntry entry,
        string message,
        string? detail = null,
        bool preserveChainOnRateLimit = false)
    {
        _ = detail;
        bool wasPromoted = false;
        List<CancellationTokenSource>? rollbackCancels = null;
        PromotedSpeculativeRollbackSnapshot? abortedAwaiting = null;
        TerraConversationWindow.TurnRollbackStats rollbackStats = default;
        lock (_turnGate)
        {
            if (entry.IsDiscarded)
                return;
            if (!entry.IsPromoted)
            {
                entry.SawError = true;
                entry.ErrorMessage = message;
                entry.IsCompleted = true;
                return;
            }
            wasPromoted = true;
            if (entry.PromotedGeneration is { } gen && _activeStreamGeneration == gen)
            {
                // PR #111 Round-1 P1 fix: If still awaiting formal adoption, atomically restore pre-promote snapshot
                // (preserving pre-promote PreviousResponseId & clearing HasAwaitingRollback) instead of corrupting chain!
                if (_promotedAdoptionGate.AbortAdoption(gen, entry.Id) is { } awaitingRb)
                {
                    abortedAwaiting = awaitingRb;
                    RestorePromotedSpeculativeRollbackLocked(awaitingRb, ref rollbackCancels);
                }
                else
                {
                    if (_window.HasPendingTurn)
                        rollbackStats = RollbackPendingTurnLocked(gen);
                    if (!preserveChainOnRateLimit)
                        _window.InvalidateChain();
                    if (ReferenceEquals(_activeTurnCts, entry.Cts))
                        _activeTurnCts = null;
                    if (_activePromotedSpeculativeId == entry.Id)
                        _activePromotedSpeculativeId = null;
                }
            }
        }

        EmitRollbackTelemetry(rollbackStats);
        CancelAll(rollbackCancels);
        if (abortedAwaiting?.CompletedUsage is { } usage)
            EmitSpeculativeUsage(usage, abortedAwaiting.ReasoningEffort, abortedAwaiting.RetainedImagesAfterCommit, promoted: false);
        if (wasPromoted)
            entry.CompletionTcs.TrySetException(new AssistantException(message));
    }

    private void HandleSpeculativeCancelled(SpeculativeEntry entry)
    {
        List<CancellationTokenSource>? rollbackCancels = null;
        PromotedSpeculativeRollbackSnapshot? abortedAwaiting = null;
        TerraConversationWindow.TurnRollbackStats rollbackStats = default;
        lock (_turnGate)
        {
            if (entry.IsPromoted && entry.PromotedGeneration is { } gen && _activeStreamGeneration == gen)
            {
                if (_promotedAdoptionGate.AbortAdoption(gen, entry.Id) is { } awaitingRb)
                {
                    abortedAwaiting = awaitingRb;
                    RestorePromotedSpeculativeRollbackLocked(awaitingRb, ref rollbackCancels);
                }
                else
                {
                    if (_window.HasPendingTurn)
                        rollbackStats = RollbackPendingTurnLocked(gen);
                    if (ReferenceEquals(_activeTurnCts, entry.Cts))
                        _activeTurnCts = null;
                    if (_activePromotedSpeculativeId == entry.Id)
                        _activePromotedSpeculativeId = null;
                }
            }
        }
        EmitRollbackTelemetry(rollbackStats);
        CancelAll(rollbackCancels);
        if (abortedAwaiting?.CompletedUsage is { } usage)
            EmitSpeculativeUsage(usage, abortedAwaiting.ReasoningEffort, abortedAwaiting.RetainedImagesAfterCommit, promoted: false);
        entry.CompletionTcs.TrySetCanceled();
    }

    public Task<ModelTurnOutcome> StreamTurnAsync(
        ModelTurnRequest request,
        Action<string> onTextDelta,
        CancellationToken ct) =>
        StreamTurnAsync(request, onTextDelta, responseGeneration: null, ct);

    public async Task<ModelTurnOutcome> StreamTurnAsync(
        ModelTurnRequest request,
        Action<string> onTextDelta,
        ulong? responseGeneration,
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

        string? reasoningEffort;
        lock (_turnGate)
            reasoningEffort = NormalizeReasoningEffort(request.ReasoningEffort ?? _reasoningEffort ?? _options.DefaultReasoningEffort);

        // PR #49 + #53: cancel any in-flight KV warmup, HEAD prewarm, unpromoted speculative turn, and prior formal turn.
        CancelPrewarmTasks();
        CancelInFlightTurn();
        if (_window.HasPendingTurn)
            RollbackPendingTurnWithTelemetry();

        using var linkedTurnCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        ulong streamGeneration;
        lock (_turnGate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _isExplicitlyDisconnected = false;
            streamGeneration = responseGeneration ?? NextGeneration();
            _activeStreamGeneration = streamGeneration;
            _isPreparingResponse = true;
            _activeTurnCts = linkedTurnCts;
        }

        TimeSpan requestTimeout = _options.RequestTimeout ?? TimeSpan.FromSeconds(90);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(linkedTurnCts.Token);
        deadline.CancelAfter(requestTimeout);
        var token = deadline.Token;
        double startedAt = _nowProvider();

        bool receivedFirstSseEvent = false;
        bool retriedTransport = false;
        bool retriedStaleChain = false;
        bool retriedImageLimit = false;
        int rateLimitRetries = 0;
        double plannedBackoffSeconds = 0.0;
        bool emittedOutput = false;
        bool appendedCurrentTurn = false;
        bool sawTerminalEvent = false;
        UncommittedZeroActionRollbackRecord? preTurnZeroActionSnapshot = null;

        try
        {
            // PR #49 P1 fix: _isPreparingResponse stays true across auth resolution so concurrent
            // PrewarmKvCacheAsync() / PreWarmConnectionAsync() calls never slip through during auth await.
            Uri formalUri = _connection.ResponsesUri;
            var authHeaders = await _connection.GetWebSocketAuthHeadersForTargetAsync(formalUri, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();

            CancelPrewarmTasks();

            lock (_turnGate)
            {
                if (_activeStreamGeneration != streamGeneration)
                    throw new OperationCanceledException(token);
                _uncommittedZeroActionRollback = null;
                if (_window.HasPendingTurn)
                    _window.RollbackIncompleteTurnWithStats();
                preTurnZeroActionSnapshot = new UncommittedZeroActionRollbackRecord(
                    streamGeneration,
                    _conversationStateVersion,
                    _window.CloneSnapshot(),
                    _completedRealTurnInConversation,
                    new HashSet<KvWarmupPrefixKey>(_kvWarmupCompletedRealTurnPrefixes));
                _window.AppendUserTurn(request.UserText ?? string.Empty, request.Images, request.IsContinuation, _options.ImageDetail);
                unchecked { _conversationStateVersion++; }
                appendedCurrentTurn = true;
                _isPreparingResponse = false;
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

                bool useDeltaChain;
                bool sentWithEphemeralContext = false;
                byte[] body;
                KvWarmupPrefixKey turnPrefixKey;
                HttpClient? httpClient = null;
                string? ephemeralContext = request.EphemeralUserContextProvider?.Invoke();
                lock (_turnGate)
                {
                    if (_window.PreviousResponseId is not null &&
                        _window.PreviousResponseUri is { } prevUri &&
                        !IsSameResponsesTarget(formalUri, prevUri))
                    {
                        _window.InvalidateChain();
                    }
                    useDeltaChain = _options.EnableChaining &&
                                    !string.IsNullOrEmpty(_window.PreviousResponseId) &&
                                    !_window.ChainInvalidated;

                    // PR #49 P1 fix: capture turnPrefixKey synchronously alongside the serialized payload
                    // AFTER auth resolution so prefix accounting matches the exact instructions sent over the wire.
                    string effectiveInstructions = string.IsNullOrEmpty(request.Instructions)
                        ? _currentInstructions
                        : request.Instructions;
                    turnPrefixKey = BuildPrefixKey(effectiveInstructions, _window.PromptCacheKey, reasoningEffort);
                    if (!string.IsNullOrWhiteSpace(ephemeralContext))
                    {
                        // PR #139 privacy isolation: send volatile 15s [Recent ambient] ONLY on the wire via a
                        // cloned snapshot with store=false so ambient non-owner chatter never persists in
                        // _window replay history or Azure server-side previous_response_id state.
                        sentWithEphemeralContext = true;
                        TerraConversationWindow ephemeralWindow = _window.CloneSnapshot();
                        ephemeralWindow.AppendEphemeralContextToLatestUserTurn(ephemeralContext);
                        body = BuildRequestBodyForWindow(
                            ephemeralWindow,
                            effectiveInstructions,
                            useDeltaChain,
                            reasoningEffort,
                            storeOverride: false);
                    }
                    else
                    {
                        body = BuildRequestBodyLocked(effectiveInstructions, useDeltaChain, reasoningEffort);
                    }
                    if (_streamExecutorOverride is null)
                        httpClient = EnsureHttpClientLocked();
                }

                using var httpRequest = new HttpRequestMessage(HttpMethod.Post, formalUri);
                ApplyAuthHeaders(httpRequest, authHeaders);
                httpRequest.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
                httpRequest.Content = new ByteArrayContent(body);
                httpRequest.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");

                try
                {
                    using var response = _streamExecutorOverride is not null
                        ? await _streamExecutorOverride(httpRequest, token).ConfigureAwait(false)
                        : await httpClient!.SendAsync(httpRequest, HttpCompletionOption.ResponseHeadersRead, token)
                            .ConfigureAwait(false);

                    if (response.StatusCode == HttpStatusCode.TooManyRequests)
                        _rateLimitGate.Arm(TerraRateLimitGate.ExtractRetryAfterSeconds(response));

                    if (!response.IsSuccessStatusCode)
                    {
                        string errorBody = await ReadBoundedStringAsync(response.Content, 4096, token).ConfigureAwait(false);

                        if (response.StatusCode == HttpStatusCode.TooManyRequests ||
                            TerraRateLimitGate.IsRateLimitMessage(errorBody))
                        {
                            double? hinted = TerraRateLimitGate.ExtractRetryAfterSeconds(response, errorBody);
                            _rateLimitGate.Arm(hinted);
                            double delaySec = 0.0;
                            bool canRetry = !emittedOutput && TryComputeRateLimitRetryDelay(
                                hinted,
                                rateLimitRetries,
                                Math.Max(0.0, _nowProvider() - startedAt),
                                plannedBackoffSeconds,
                                requestTimeout.TotalSeconds,
                                out delaySec);
                            _telemetry.RecordEvent("terra.rate_limited", 0, new Dictionary<string, object?>
                            {
                                ["source"] = "http",
                                ["cooldown_seconds"] = Math.Round(_rateLimitGate.RemainingSeconds, 1),
                                ["retry_delay_ms"] = (int)Math.Round(delaySec * 1000.0),
                                ["retry_attempt"] = canRetry ? rateLimitRetries + 1 : rateLimitRetries,
                                ["output_started"] = emittedOutput
                            });
                            if (canRetry)
                            {
                                rateLimitRetries++;
                                plannedBackoffSeconds += delaySec;
                                RateLimitRetryScheduled?.Invoke(rateLimitRetries, MaxRateLimitRetries, delaySec);
                                await _retrySleep(delaySec, token).ConfigureAwait(false);
                                continue;
                            }
                            throw new AssistantException(RateLimitExhaustedMessage);
                        }

                        int errTransmittedImages;
                        lock (_turnGate)
                            errTransmittedImages = useDeltaChain ? (request.Images?.Count ?? 0) : _window.ImageCount;

                        if (response.StatusCode == HttpStatusCode.BadRequest &&
                            TryBuildHttpContentFilterOutcome(
                                response,
                                errorBody,
                                useDeltaChain,
                                transmittedImageCount: errTransmittedImages,
                                retainedImages: 0) is { } httpFilterOutcome)
                        {
                            sawTerminalEvent = true;
                            TerraConversationWindow.TurnRollbackStats filterRb;
                            int retainedAfterFilter;
                            lock (_turnGate)
                            {
                                if (_activeStreamGeneration != streamGeneration)
                                    throw new OperationCanceledException(token);
                                CommitTerminalOutcomeLocked(
                                    httpFilterOutcome,
                                    turnPrefixKey,
                                    out _,
                                    out retainedAfterFilter,
                                    out filterRb,
                                    storeDisabledForTurn: sentWithEphemeralContext,
                                    responseUri: formalUri,
                                    responseGeneration: streamGeneration);
                            }
                            EmitRollbackTelemetry(filterRb);
                            ResponseTerminalMetadata finalFilterMeta = httpFilterOutcome.TerminalMetadata! with
                            {
                                RetainedImageCount = retainedAfterFilter
                            };
                            _telemetry.RecordEvent("response.terminal", 0, finalFilterMeta.ToTelemetryFields());
                            return httpFilterOutcome with
                            {
                                ResponseGeneration = streamGeneration,
                                TerminalMetadata = finalFilterMeta
                            };
                        }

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

                        throw ServiceError(response.StatusCode, _options.Model, AzureConnection.TryExtractBearerToken(httpRequest));
                    }

                    if (!string.Equals(response.Content.Headers.ContentType?.MediaType, "text/event-stream",
                        StringComparison.OrdinalIgnoreCase))
                    {
                        throw new AssistantException("Azure Responses did not return a text/event-stream payload.");
                    }

                    string? formalRequestId = ExtractRequestId(response);
                    int formalHttpStatus = (int)response.StatusCode;
                    int formalTransmittedImages;
                    lock (_turnGate)
                        formalTransmittedImages = useDeltaChain ? (request.Images?.Count ?? 0) : _window.ImageCount;

                    await using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
                    var decoder = new TerraSseDecoder(delta =>
                    {
                        lock (_turnGate)
                        {
                            if (_activeStreamGeneration != streamGeneration)
                                return;
                        }
                        if (!string.IsNullOrEmpty(delta))
                            emittedOutput = true;
                        onTextDelta(delta);
                    });

                    ModelTurnOutcome? CommitAndFinalizeFormalOutcome(ModelTurnOutcome rawOutcome)
                    {
                        token.ThrowIfCancellationRequested();
                        ModelTokenUsage? usageToLog = null;
                        int retainedImages = 0;
                        TerraConversationWindow.TurnRollbackStats rollbackStats = default;
                        lock (_turnGate)
                        {
                            if (_activeStreamGeneration != streamGeneration)
                                throw new OperationCanceledException(token);
                            CommitTerminalOutcomeLocked(
                                rawOutcome,
                                turnPrefixKey,
                                out usageToLog,
                                out retainedImages,
                                out rollbackStats,
                                storeDisabledForTurn: sentWithEphemeralContext,
                                responseUri: formalUri,
                                responseGeneration: streamGeneration,
                                zeroActionSnapshot: preTurnZeroActionSnapshot);
                        }

                        EmitRollbackTelemetry(rollbackStats);
                        ModelTurnOutcome enriched = EnrichTerminalOutcome(
                            rawOutcome,
                            formalHttpStatus,
                            formalRequestId,
                            useDeltaChain,
                            formalTransmittedImages,
                            retainedImages);
                        if (enriched.TerminalMetadata is { } tm)
                            _telemetry.RecordEvent("response.terminal", 0, tm.ToTelemetryFields());

                        if (usageToLog is { } usage)
                        {
                            _telemetry.RecordEvent("terra.usage", 0, new Dictionary<string, object?>
                            {
                                ["model"] = _options.Model,
                                ["reasoning_effort"] = reasoningEffort ?? "none",
                                ["input_tokens"] = usage.InputTokens,
                                ["cached_tokens"] = usage.CachedTokens,
                                ["output_tokens"] = usage.OutputTokens,
                                ["reasoning_tokens"] = usage.ReasoningTokens,
                                ["active_image_count"] = retainedImages
                            });
                        }
                        return enriched with { ResponseGeneration = streamGeneration };
                    }

                    try
                    {
                        await foreach (var item in SseParser.Create(stream).EnumerateAsync(token).ConfigureAwait(false))
                        {
                            token.ThrowIfCancellationRequested();
                            receivedFirstSseEvent = true;

                            if (item.Data == "[DONE]")
                                break;

                            if (decoder.Read(item.Data) is { } outcome)
                            {
                                sawTerminalEvent = true;
                                return CommitAndFinalizeFormalOutcome(outcome)!;
                            }
                        }
                    }
                    catch (TerraStreamRateLimitException rateEx)
                    {
                        if (sawTerminalEvent)
                            throw;
                        if (decoder.TryBuildEofRefusalFallback() is { } refusalAfterRateLimit)
                        {
                            sawTerminalEvent = true;
                            return CommitAndFinalizeFormalOutcome(refusalAfterRateLimit)!;
                        }
                        double? hinted = TerraRateLimitGate.ExtractRetryAfterSeconds(response, rateEx.Message);
                        _rateLimitGate.Arm(hinted);
                        double delaySec = 0.0;
                        bool canRetry = !emittedOutput && !decoder.HasRefusalContent && TryComputeRateLimitRetryDelay(
                            hinted,
                            rateLimitRetries,
                            Math.Max(0.0, _nowProvider() - startedAt),
                            plannedBackoffSeconds,
                            requestTimeout.TotalSeconds,
                            out delaySec);
                        _telemetry.RecordEvent("terra.rate_limited", 0, new Dictionary<string, object?>
                        {
                            ["source"] = "sse",
                            ["cooldown_seconds"] = Math.Round(_rateLimitGate.RemainingSeconds, 1),
                            ["retry_delay_ms"] = (int)Math.Round(delaySec * 1000.0),
                            ["retry_attempt"] = canRetry ? rateLimitRetries + 1 : rateLimitRetries,
                            ["output_started"] = emittedOutput,
                            ["detail"] = Truncate(rateEx.Message, 200)
                        });
                        if (canRetry)
                        {
                            rateLimitRetries++;
                            plannedBackoffSeconds += delaySec;
                            RateLimitRetryScheduled?.Invoke(rateLimitRetries, MaxRateLimitRetries, delaySec);
                            await _retrySleep(delaySec, token).ConfigureAwait(false);
                            continue;
                        }
                        throw new AssistantException(RateLimitExhaustedMessage);
                    }
                    catch (Exception streamDropEx) when (!sawTerminalEvent && !token.IsCancellationRequested &&
                        streamDropEx is HttpRequestException or IOException or InvalidDataException or JsonException &&
                        decoder.TryBuildEofRefusalFallback() is { } droppedFormalRefusal)
                    {
                        sawTerminalEvent = true;
                        return CommitAndFinalizeFormalOutcome(droppedFormalRefusal)!;
                    }

                    if (!sawTerminalEvent && decoder.TryBuildEofRefusalFallback() is { } eofRefusal)
                    {
                        sawTerminalEvent = true;
                        return CommitAndFinalizeFormalOutcome(eofRefusal)!;
                    }

                    throw new AssistantException("Azure Responses stream ended before a terminal event was received.");
                }
                catch (HttpRequestException ex) when (!sawTerminalEvent && !retriedTransport && !receivedFirstSseEvent &&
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
                RollbackPendingTurnWithTelemetry(streamGeneration);
            throw;
        }
        catch (OperationCanceledException)
        {
            if (appendedCurrentTurn)
                RollbackPendingTurnWithTelemetry(streamGeneration);
            throw new AssistantException("Azure Responses request timed out.");
        }
        catch (AssistantException)
        {
            if (appendedCurrentTurn)
                RollbackPendingTurnWithTelemetry(streamGeneration);
            throw;
        }
        catch (JsonException)
        {
            if (appendedCurrentTurn)
                RollbackPendingTurnWithTelemetry(streamGeneration);
            throw new AssistantException("Failed to decode an event from Azure Responses.");
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidDataException)
        {
            if (appendedCurrentTurn)
                RollbackPendingTurnWithTelemetry(streamGeneration);
            throw new AssistantException("Unable to complete Azure Responses request. Check network connectivity and retry.");
        }
        finally
        {
            lock (_turnGate)
            {
                if (_activeStreamGeneration == streamGeneration)
                    _isPreparingResponse = false;
                if (ReferenceEquals(_activeTurnCts, linkedTurnCts))
                    _activeTurnCts = null;
            }
        }
    }

    private static void ApplyAuthHeaders(HttpRequestMessage request, IReadOnlyDictionary<string, string> headers)
    {
        foreach (var (key, value) in headers)
        {
            if (key.Equals("Authorization", StringComparison.OrdinalIgnoreCase) &&
                AuthenticationHeaderValue.TryParse(value, out var auth))
            {
                request.Headers.Authorization = auth;
            }
            else
            {
                request.Headers.Remove(key);
                request.Headers.TryAddWithoutValidation(key, value);
            }
        }
    }

    private byte[] BuildRequestBodyLocked(string instructions, bool useDeltaChain, string? reasoningEffort) =>
        BuildRequestBodyForWindow(_window, instructions, useDeltaChain, reasoningEffort);

    private byte[] BuildRequestBodyForWindow(
        TerraConversationWindow window,
        string instructions,
        bool useDeltaChain,
        string? reasoningEffort,
        bool? streamOverride = null,
        bool? storeOverride = null,
        int? maxOutputTokensOverride = null)
    {
        var payload = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            ["model"] = _options.Model,
            ["instructions"] = instructions,
            ["input"] = window.BuildPayloadInput(deltaOnly: useDeltaChain),
            ["stream"] = streamOverride ?? true,
            ["store"] = storeOverride ?? _options.EnableChaining,
            ["max_output_tokens"] = maxOutputTokensOverride ?? _options.MaxOutputTokens,
            ["prompt_cache_key"] = window.PromptCacheKey
        };

        if (useDeltaChain && !string.IsNullOrEmpty(window.PreviousResponseId))
            payload["previous_response_id"] = window.PreviousResponseId;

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

    private static bool TryComputeRateLimitRetryDelay(
        double? hintedSeconds,
        int retriesUsed,
        double elapsedSeconds,
        double plannedBackoffSeconds,
        double requestTimeoutSeconds,
        out double delaySeconds)
    {
        delaySeconds = 0.0;
        if (retriesUsed >= MaxRateLimitRetries)
            return false;

        double baseDelay;
        if (hintedSeconds is { } hinted)
        {
            if (!double.IsFinite(hinted) || hinted < 0.0 || hinted > MaxSingleRateLimitWaitSeconds)
                return false;
            baseDelay = Math.Max(0.5, hinted);
        }
        else
        {
            baseDelay = DefaultRateLimitBackoffSeconds[Math.Min(retriesUsed, DefaultRateLimitBackoffSeconds.Length - 1)];
        }

        double candidate = baseDelay + (Random.Shared.NextDouble() * 0.30 + 0.05);
        double budget = Math.Max(0.0, requestTimeoutSeconds - MinRateLimitResponseReserveSeconds);
        double consumed = Math.Max(elapsedSeconds, plannedBackoffSeconds);
        if (consumed + candidate > budget)
            return false;

        delaySeconds = candidate;
        return true;
    }

    private AssistantException ServiceError(HttpStatusCode status, string model, string? rejectedBearerToken = null)
    {
        if (status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            _connection.NotifyAuthRejected(rejectedBearerToken);
        return new AssistantException(status switch
        {
            HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => AzureConnection.AccessDenied,
            HttpStatusCode.NotFound => $"Model deployment '{model}' was not found on the configured Azure resource.",
            HttpStatusCode.TooManyRequests => "Azure Responses quota or rate limit exceeded. Please try again later.",
            HttpStatusCode.BadRequest => "Azure Responses rejected the request.",
            _ => $"Azure Responses request failed (HTTP {(int)status})."
        });
    }

    private static string? ExtractRequestId(HttpResponseMessage response)
    {
        foreach (string header in new[] { "apim-request-id", "x-request-id", "x-ms-request-id" })
        {
            if (response.Headers.TryGetValues(header, out var values))
            {
                string? first = values.FirstOrDefault(static v => !string.IsNullOrWhiteSpace(v));
                if (!string.IsNullOrWhiteSpace(first))
                    return ResponseSafetyHelper.SanitizeTelemetryString(first);
            }
        }
        return null;
    }

    private static ModelTurnOutcome EnrichTerminalOutcome(
        ModelTurnOutcome rawOutcome,
        int httpStatusCode,
        string? requestId,
        bool usedPreviousResponseId,
        int transmittedImageCount,
        int retainedImages)
    {
        ResponseTerminalMetadata baseMeta = rawOutcome.TerminalMetadata ?? new ResponseTerminalMetadata(
            Outcome: rawOutcome.CompletedCleanly
                ? ResponseOutcomeKind.Completed
                : (rawOutcome.IsIncomplete ? ResponseOutcomeKind.IncompleteUnknown : ResponseOutcomeKind.Failed),
            ResponseId: rawOutcome.ResponseId,
            ResponseStatus: rawOutcome.Status);

        ResponseTerminalMetadata enriched = baseMeta with
        {
            HttpStatusCode = baseMeta.HttpStatusCode ?? httpStatusCode,
            RequestId = baseMeta.RequestId ?? requestId,
            UsedPreviousResponseId = usedPreviousResponseId,
            TransmittedImageCount = transmittedImageCount,
            RetainedImageCount = retainedImages
        };
        return rawOutcome with { TerminalMetadata = enriched };
    }

    internal static ModelTurnOutcome? TryBuildHttpContentFilterOutcome(
        HttpResponseMessage response,
        string errorBody,
        bool usedPreviousResponseId,
        int transmittedImageCount,
        int retainedImages)
    {
        if (string.IsNullOrWhiteSpace(errorBody))
            return null;
        try
        {
            using var doc = JsonDocument.Parse(errorBody);
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return null;
            var filters = TerraSseDecoder.ParseContentFilters(root, default);
            string? filterReason = TerraSseDecoder.ExtractContentFilterErrorReason(root, default, null, filters);
            if (string.IsNullOrWhiteSpace(filterReason))
                return null;

            var meta = new ResponseTerminalMetadata(
                Outcome: ResponseOutcomeKind.Filtered,
                ReasonDetail: filterReason,
                ResponseStatus: "filtered",
                IncompleteReason: filterReason,
                HttpStatusCode: (int)response.StatusCode,
                RequestId: ExtractRequestId(response),
                ContentFilters: filters,
                UsedPreviousResponseId: usedPreviousResponseId,
                TransmittedImageCount: transmittedImageCount,
                RetainedImageCount: retainedImages);
            return new ModelTurnOutcome(
                FullText: string.Empty,
                ResponseId: null,
                Status: "filtered",
                CompletedCleanly: false,
                Usage: null,
                ResponseGeneration: null,
                TerminalMetadata: meta);
        }
        catch (JsonException)
        {
            if (errorBody.Contains("ResponsibleAIPolicyViolation", StringComparison.OrdinalIgnoreCase) ||
                errorBody.Contains("content_filter", StringComparison.OrdinalIgnoreCase))
            {
                var meta = new ResponseTerminalMetadata(
                    Outcome: ResponseOutcomeKind.Filtered,
                    ReasonDetail: "content_filter",
                    ResponseStatus: "filtered",
                    IncompleteReason: "content_filter",
                    HttpStatusCode: (int)response.StatusCode,
                    RequestId: ExtractRequestId(response),
                    UsedPreviousResponseId: usedPreviousResponseId,
                    TransmittedImageCount: transmittedImageCount,
                    RetainedImageCount: retainedImages);
                return new ModelTurnOutcome(string.Empty, null, "filtered", CompletedCleanly: false, TerminalMetadata: meta);
            }
            return null;
        }
    }

    private sealed class TerraSseDecoder(Action<string> onTextDelta)
    {
        private sealed class PartState
        {
            public StringBuilder Streamed { get; } = new();
            public bool Done { get; set; }
        }

        private readonly record struct ParsedUsageInfo(
            ModelTokenUsage? Usage,
            bool UsagePresent,
            bool InputTokensPresent,
            bool OutputTokensPresent,
            int? InputTokens,
            int? OutputTokens,
            int? CachedTokens,
            int? ReasoningTokens);

        private readonly StringBuilder _text = new();
        private readonly Dictionary<string, PartState> _parts = new(StringComparer.Ordinal);
        private string? _activePartKey;
        private string? _responseId;
        private int _events;
        private int _firstDeltaChars;
        private int _deltaCount;
        private int _refusalChars;
        private bool _hasRefusalContent;
        private bool _sawTerminal;

        public bool HasRefusalContent => _hasRefusalContent;

        public ModelTurnOutcome? TryBuildEofRefusalFallback()
        {
            if (_sawTerminal || !_hasRefusalContent)
                return null;
            _sawTerminal = true;
            var meta = new ResponseTerminalMetadata(
                Outcome: ResponseOutcomeKind.Refused,
                ReasonDetail: "refusal",
                ResponseId: _responseId,
                ResponseStatus: "refused",
                HasRefusalContent: true,
                FirstDeltaChars: _firstDeltaChars,
                DeltaCount: _deltaCount,
                TotalTextChars: _text.Length,
                RefusalChars: _refusalChars);
            return new ModelTurnOutcome(string.Empty, _responseId, "refused", CompletedCleanly: false, TerminalMetadata: meta);
        }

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

                case "response.refusal.delta":
                {
                    string refusalDelta = Field(root, "delta") ?? string.Empty;
                    _hasRefusalContent = true;
                    _refusalChars += refusalDelta.Length;
                    return null;
                }

                case "response.refusal.done":
                {
                    string refusalText = Field(root, "refusal") ?? Field(root, "text") ?? string.Empty;
                    _hasRefusalContent = true;
                    if (_refusalChars == 0 && refusalText.Length > 0)
                        _refusalChars = refusalText.Length;
                    return null;
                }

                case "response.completed":
                {
                    string? status = Field(response, "status");
                    if (status is not null && !string.Equals(status, "completed", StringComparison.Ordinal))
                        throw InvalidEvent($"response.completed carried unexpected status '{status}'.");

                    var outputContentTypes = new List<string>();
                    InspectOutputContent(response, outputContentTypes, out string? fallbackOutputText, out bool outputHasRefusal, out int outputRefusalChars);
                    if (outputHasRefusal)
                    {
                        _hasRefusalContent = true;
                        _refusalChars = Math.Max(_refusalChars, outputRefusalChars);
                    }

                    var contentFilters = ParseContentFilters(root, response);
                    string? incompleteReason = ExtractIncompleteReason(root, response);
                    string? filterReason = ExtractContentFilterErrorReason(root, response, incompleteReason, contentFilters);
                    ParsedUsageInfo usageInfo = ParseUsageInfo(root, response);

                    var (kind, reasonDetail) = ClassifyOutcome(
                        isIncomplete: false,
                        isFailed: false,
                        isCancelled: false,
                        incompleteReason: incompleteReason,
                        filterReason: filterReason,
                        contentFilters: contentFilters,
                        hasRefusalContent: _hasRefusalContent,
                        failedMessage: null);

                    bool isHardStop = kind is ResponseOutcomeKind.Filtered or ResponseOutcomeKind.Refused;
                    if (!isHardStop && !string.IsNullOrEmpty(fallbackOutputText) && _text.Length == 0)
                        AppendDelta(fallbackOutputText);

                    string finalText = isHardStop ? string.Empty : _text.ToString();
                    if (kind == ResponseOutcomeKind.Completed && string.IsNullOrWhiteSpace(finalText))
                        throw InvalidEvent("response.completed contained empty output text.");

                    _sawTerminal = true;
                    var meta = BuildMetadata(
                        kind,
                        reasonDetail,
                        responseStatus: status ?? "completed",
                        incompleteReason: incompleteReason,
                        contentFilters: contentFilters,
                        outputContentTypes: outputContentTypes,
                        usageInfo: usageInfo,
                        totalTextChars: _text.Length);

                    string wireStatus = kind switch
                    {
                        ResponseOutcomeKind.Filtered => "filtered",
                        ResponseOutcomeKind.Refused => "refused",
                        _ => "completed"
                    };
                    return new ModelTurnOutcome(
                        finalText,
                        _responseId,
                        wireStatus,
                        CompletedCleanly: kind == ResponseOutcomeKind.Completed,
                        Usage: usageInfo.Usage,
                        TerminalMetadata: meta);
                }

                case "response.incomplete":
                {
                    var outputContentTypes = new List<string>();
                    InspectOutputContent(response, outputContentTypes, out string? fallbackOutputText, out bool outputHasRefusal, out int outputRefusalChars);
                    if (outputHasRefusal)
                    {
                        _hasRefusalContent = true;
                        _refusalChars = Math.Max(_refusalChars, outputRefusalChars);
                    }

                    var contentFilters = ParseContentFilters(root, response);
                    string? incompleteReason = ExtractIncompleteReason(root, response);
                    string? filterReason = ExtractContentFilterErrorReason(root, response, incompleteReason, contentFilters);
                    ParsedUsageInfo usageInfo = ParseUsageInfo(root, response);

                    var (kind, reasonDetail) = ClassifyOutcome(
                        isIncomplete: true,
                        isFailed: false,
                        isCancelled: false,
                        incompleteReason: incompleteReason,
                        filterReason: filterReason,
                        contentFilters: contentFilters,
                        hasRefusalContent: _hasRefusalContent,
                        failedMessage: null);

                    bool isZeroUsageHardStop =
                        kind is ResponseOutcomeKind.OutputLimit or ResponseOutcomeKind.IncompleteUnknown &&
                        usageInfo.UsagePresent &&
                        usageInfo.InputTokensPresent &&
                        usageInfo.OutputTokensPresent &&
                        usageInfo.InputTokens == 0 &&
                        usageInfo.OutputTokens == 0;
                    bool isHardStop = kind is ResponseOutcomeKind.Filtered or ResponseOutcomeKind.Refused || isZeroUsageHardStop;
                    if (!isHardStop && !string.IsNullOrEmpty(fallbackOutputText) && _text.Length == 0)
                        AppendDelta(fallbackOutputText);

                    _sawTerminal = true;
                    string finalText = isHardStop ? string.Empty : _text.ToString();
                    var meta = BuildMetadata(
                        kind,
                        reasonDetail,
                        responseStatus: Field(response, "status") ?? "incomplete",
                        incompleteReason: incompleteReason,
                        contentFilters: contentFilters,
                        outputContentTypes: outputContentTypes,
                        usageInfo: usageInfo,
                        totalTextChars: _text.Length);

                    string wireStatus = kind switch
                    {
                        ResponseOutcomeKind.Filtered => "filtered",
                        ResponseOutcomeKind.Refused => "refused",
                        _ => "incomplete"
                    };
                    return new ModelTurnOutcome(
                        finalText,
                        _responseId,
                        wireStatus,
                        CompletedCleanly: false,
                        Usage: usageInfo.Usage,
                        TerminalMetadata: meta);
                }

                case "response.failed":
                {
                    string? failedDetail = ExtractSseErrorMessage(root, response);
                    if (!_hasRefusalContent && TerraRateLimitGate.IsRateLimitMessage(failedDetail))
                        throw new TerraStreamRateLimitException(failedDetail!);

                    var contentFilters = ParseContentFilters(root, response);
                    string? incompleteReason = ExtractIncompleteReason(root, response);
                    string? filterReason = ExtractContentFilterErrorReason(root, response, incompleteReason, contentFilters);
                    ParsedUsageInfo usageInfo = ParseUsageInfo(root, response);
                    var (kind, reasonDetail) = ClassifyOutcome(
                        isIncomplete: false,
                        isFailed: true,
                        isCancelled: false,
                        incompleteReason: incompleteReason,
                        filterReason: filterReason,
                        contentFilters: contentFilters,
                        hasRefusalContent: _hasRefusalContent,
                        failedMessage: failedDetail);

                    _sawTerminal = true;
                    string finalText = kind is ResponseOutcomeKind.Filtered or ResponseOutcomeKind.Refused ? string.Empty : _text.ToString();
                    var meta = BuildMetadata(
                        kind,
                        reasonDetail,
                        responseStatus: Field(response, "status") ?? "failed",
                        incompleteReason: incompleteReason ?? filterReason,
                        contentFilters: contentFilters,
                        outputContentTypes: Array.Empty<string>(),
                        usageInfo: usageInfo,
                        totalTextChars: _text.Length);

                    string wireStatus = kind switch
                    {
                        ResponseOutcomeKind.Filtered => "filtered",
                        ResponseOutcomeKind.Refused => "refused",
                        _ => "failed"
                    };
                    return new ModelTurnOutcome(
                        finalText,
                        _responseId,
                        wireStatus,
                        CompletedCleanly: false,
                        Usage: usageInfo.Usage,
                        TerminalMetadata: meta);
                }

                case "response.cancelled":
                {
                    var contentFilters = ParseContentFilters(root, response);
                    string? incompleteReason = ExtractIncompleteReason(root, response);
                    string? filterReason = ExtractContentFilterErrorReason(root, response, incompleteReason, contentFilters);
                    ParsedUsageInfo usageInfo = ParseUsageInfo(root, response);
                    var (kind, reasonDetail) = ClassifyOutcome(
                        isIncomplete: false,
                        isFailed: false,
                        isCancelled: true,
                        incompleteReason: incompleteReason,
                        filterReason: filterReason,
                        contentFilters: contentFilters,
                        hasRefusalContent: _hasRefusalContent,
                        failedMessage: null);

                    _sawTerminal = true;
                    string finalText = kind is ResponseOutcomeKind.Filtered or ResponseOutcomeKind.Refused ? string.Empty : _text.ToString();
                    var meta = BuildMetadata(
                        kind,
                        reasonDetail,
                        responseStatus: Field(response, "status") ?? "cancelled",
                        incompleteReason: incompleteReason ?? filterReason,
                        contentFilters: contentFilters,
                        outputContentTypes: Array.Empty<string>(),
                        usageInfo: usageInfo,
                        totalTextChars: _text.Length);
                    string wireStatus = kind switch
                    {
                        ResponseOutcomeKind.Filtered => "filtered",
                        ResponseOutcomeKind.Refused => "refused",
                        _ => "cancelled"
                    };
                    return new ModelTurnOutcome(finalText, _responseId, wireStatus, CompletedCleanly: false, Usage: usageInfo.Usage, TerminalMetadata: meta);
                }

                case "error":
                {
                    string? errDetail = ExtractSseErrorMessage(root, response);
                    if (!_hasRefusalContent && TerraRateLimitGate.IsRateLimitMessage(errDetail))
                        throw new TerraStreamRateLimitException(errDetail!);

                    var contentFilters = ParseContentFilters(root, response);
                    string? filterReason = ExtractContentFilterErrorReason(root, response, null, contentFilters);
                    if (!string.IsNullOrWhiteSpace(filterReason))
                    {
                        _sawTerminal = true;
                        var meta = BuildMetadata(
                            ResponseOutcomeKind.Filtered,
                            reasonDetail: filterReason,
                            responseStatus: "filtered",
                            incompleteReason: filterReason,
                            contentFilters: contentFilters,
                            outputContentTypes: Array.Empty<string>(),
                            usageInfo: ParseUsageInfo(root, response),
                            totalTextChars: _text.Length);
                        return new ModelTurnOutcome(string.Empty, _responseId, "filtered", CompletedCleanly: false, TerminalMetadata: meta);
                    }
                    if (_hasRefusalContent)
                    {
                        _sawTerminal = true;
                        var meta = BuildMetadata(
                            ResponseOutcomeKind.Refused,
                            reasonDetail: "refusal",
                            responseStatus: "refused",
                            incompleteReason: null,
                            contentFilters: contentFilters,
                            outputContentTypes: Array.Empty<string>(),
                            usageInfo: ParseUsageInfo(root, response),
                            totalTextChars: _text.Length);
                        return new ModelTurnOutcome(string.Empty, _responseId, "refused", CompletedCleanly: false, TerminalMetadata: meta);
                    }
                    throw new AssistantException("Azure Responses stream returned an error event.");
                }

                default:
                    return null;
            }
        }

        private ResponseTerminalMetadata BuildMetadata(
            ResponseOutcomeKind outcome,
            string? reasonDetail,
            string? responseStatus,
            string? incompleteReason,
            IReadOnlyList<ResponseContentFilterSummary> contentFilters,
            IReadOnlyList<string> outputContentTypes,
            ParsedUsageInfo usageInfo,
            int totalTextChars) =>
            new(
                Outcome: outcome,
                ReasonDetail: reasonDetail,
                ResponseId: _responseId,
                ResponseStatus: responseStatus,
                IncompleteReason: incompleteReason,
                ContentFilters: contentFilters,
                OutputContentTypes: outputContentTypes,
                HasRefusalContent: _hasRefusalContent,
                UsagePresent: usageInfo.UsagePresent,
                InputTokensPresent: usageInfo.InputTokensPresent,
                OutputTokensPresent: usageInfo.OutputTokensPresent,
                InputTokens: usageInfo.InputTokens,
                OutputTokens: usageInfo.OutputTokens,
                CachedTokens: usageInfo.CachedTokens,
                ReasoningTokens: usageInfo.ReasoningTokens,
                FirstDeltaChars: _firstDeltaChars,
                DeltaCount: _deltaCount,
                TotalTextChars: totalTextChars,
                RefusalChars: _refusalChars);

        private static (ResponseOutcomeKind Kind, string? Reason) ClassifyOutcome(
            bool isIncomplete,
            bool isFailed,
            bool isCancelled,
            string? incompleteReason,
            string? filterReason,
            IReadOnlyList<ResponseContentFilterSummary> contentFilters,
            bool hasRefusalContent,
            string? failedMessage)
        {
            if (!string.IsNullOrWhiteSpace(filterReason))
                return (ResponseOutcomeKind.Filtered, filterReason);
            foreach (var cf in contentFilters)
            {
                if (cf.IsFilteredOrBlocked)
                    return (ResponseOutcomeKind.Filtered, cf.EffectiveFilteredCategories.FirstOrDefault() ?? cf.SourceType ?? "content_filter");
            }
            if (hasRefusalContent)
                return (ResponseOutcomeKind.Refused, "refusal");
            if (isIncomplete)
            {
                if (string.Equals(incompleteReason, "max_output_tokens", StringComparison.OrdinalIgnoreCase))
                    return (ResponseOutcomeKind.OutputLimit, "max_output_tokens");
                return (ResponseOutcomeKind.IncompleteUnknown, incompleteReason);
            }
            if (isFailed)
                return (ResponseOutcomeKind.Failed, ResponseSafetyHelper.SanitizeTelemetryString(failedMessage));
            if (isCancelled)
                return (ResponseOutcomeKind.Cancelled, null);
            return (ResponseOutcomeKind.Completed, null);
        }

        private static void InspectOutputContent(
            JsonElement response,
            List<string> contentTypes,
            out string? fallbackOutputText,
            out bool hasRefusal,
            out int refusalChars)
        {
            fallbackOutputText = null;
            hasRefusal = false;
            refusalChars = 0;
            if (response.ValueKind != JsonValueKind.Object ||
                !response.TryGetProperty("output", out var output) ||
                output.ValueKind != JsonValueKind.Array)
            {
                return;
            }

            var combined = new StringBuilder();
            var seenTypes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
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
                    if (!string.IsNullOrWhiteSpace(partType) && seenTypes.Add(partType))
                        contentTypes.Add(partType);

                    if (string.Equals(partType, "refusal", StringComparison.OrdinalIgnoreCase))
                    {
                        hasRefusal = true;
                        string rText = Field(part, "refusal") ?? Field(part, "text") ?? string.Empty;
                        refusalChars = Math.Max(refusalChars, rText.Length);
                        continue;
                    }
                    if (!string.Equals(partType, "output_text", StringComparison.OrdinalIgnoreCase))
                        continue;
                    string partText = Field(part, "text") ?? string.Empty;
                    if (combined.Length > 0 && partText.Length > 0 &&
                        combined[^1] != '\n' && partText[0] != '\n')
                    {
                        combined.Append('\n');
                    }
                    combined.Append(partText);
                }
            }

            if (combined.Length > 0)
                fallbackOutputText = combined.ToString();
        }

        private static string? ExtractIncompleteReason(JsonElement root, JsonElement response)
        {
            static string? FromContainer(JsonElement obj)
            {
                if (obj.ValueKind == JsonValueKind.Object &&
                    obj.TryGetProperty("incomplete_details", out var details) &&
                    details.ValueKind == JsonValueKind.Object)
                {
                    string? r = Field(details, "reason");
                    if (!string.IsNullOrWhiteSpace(r))
                        return r.Trim().ToLowerInvariant();
                }
                return null;
            }
            return FromContainer(response) ?? FromContainer(root);
        }

        internal static List<ResponseContentFilterSummary> ParseContentFilters(JsonElement root, JsonElement response)
        {
            var summaries = new List<ResponseContentFilterSummary>();

            void AppendElement(JsonElement raw)
            {
                if (raw.ValueKind == JsonValueKind.Array)
                {
                    foreach (var entry in raw.EnumerateArray())
                    {
                        if (ParseSingleContentFilter(entry) is { } s)
                            summaries.Add(s);
                    }
                }
                else if (raw.ValueKind == JsonValueKind.Object)
                {
                    if (ParseSingleContentFilter(raw) is { } s)
                        summaries.Add(s);
                }
            }

            void AppendProp(JsonElement container, string name)
            {
                if (container.ValueKind == JsonValueKind.Object && container.TryGetProperty(name, out var prop))
                    AppendElement(prop);
            }

            AppendProp(response, "content_filters");
            AppendProp(root, "content_filters");
            if (response.ValueKind == JsonValueKind.Object &&
                response.TryGetProperty("output", out var output) &&
                output.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in output.EnumerateArray())
                    AppendProp(item, "content_filters");
            }
            foreach (var errHost in new[] { response, root })
            {
                if (errHost.ValueKind == JsonValueKind.Object &&
                    errHost.TryGetProperty("error", out var errObj) &&
                    errObj.ValueKind == JsonValueKind.Object)
                {
                    AppendProp(errObj, "content_filters");
                    AppendProp(errObj, "content_filter_result");
                    AppendProp(errObj, "content_filter_results");
                    AppendProp(errObj, "results");
                    if (errObj.TryGetProperty("innererror", out var inner) && inner.ValueKind == JsonValueKind.Object)
                    {
                        AppendProp(inner, "content_filters");
                        AppendProp(inner, "content_filter_result");
                        AppendProp(inner, "content_filter_results");
                        AppendProp(inner, "results");
                    }
                }
            }
            return summaries;
        }

        private static ResponseContentFilterSummary? ParseSingleContentFilter(JsonElement entry)
        {
            if (entry.ValueKind != JsonValueKind.Object)
                return null;

            bool? blocked = entry.TryGetProperty("blocked", out var blockedProp) &&
                            blockedProp.ValueKind is JsonValueKind.True or JsonValueKind.False
                ? blockedProp.GetBoolean()
                : null;
            string? sourceType = Field(entry, "source_type");
            var filtered = new List<string>();
            var detected = new List<string>();

            var filteredSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var detectedSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            void ParseCategoryMap(JsonElement map, bool skipKnownWrappers)
            {
                if (map.ValueKind != JsonValueKind.Object)
                    return;
                foreach (var prop in map.EnumerateObject())
                {
                    if (skipKnownWrappers &&
                        prop.Name is "content_filter_results" or "content_filter_result" or "results")
                    {
                        continue;
                    }
                    if (prop.Value.ValueKind != JsonValueKind.Object)
                        continue;
                    bool isFiltered = (prop.Value.TryGetProperty("filtered", out var fProp) && fProp.ValueKind == JsonValueKind.True) ||
                                      (prop.Value.TryGetProperty("blocked", out var bProp) && bProp.ValueKind == JsonValueKind.True);
                    bool isDetected = prop.Value.TryGetProperty("detected", out var dProp) && dProp.ValueKind == JsonValueKind.True;
                    if (isFiltered && filteredSet.Add(prop.Name))
                        filtered.Add(prop.Name);
                    if (isDetected && detectedSet.Add(prop.Name))
                        detected.Add(prop.Name);
                }
            }

            if (entry.TryGetProperty("content_filter_results", out var cfr))
                ParseCategoryMap(cfr, skipKnownWrappers: false);
            if (entry.TryGetProperty("content_filter_result", out var cfrSingle))
                ParseCategoryMap(cfrSingle, skipKnownWrappers: false);
            if (entry.TryGetProperty("results", out var cfrResults))
                ParseCategoryMap(cfrResults, skipKnownWrappers: false);
            ParseCategoryMap(entry, skipKnownWrappers: true);

            if (!blocked.HasValue && string.IsNullOrWhiteSpace(sourceType) && filtered.Count == 0 && detected.Count == 0)
                return null;
            return new ResponseContentFilterSummary(blocked, sourceType, filtered, detected);
        }

        internal static string? ExtractContentFilterErrorReason(
            JsonElement root,
            JsonElement response,
            string? incompleteReason,
            IReadOnlyList<ResponseContentFilterSummary> contentFilters)
        {
            if (!string.IsNullOrWhiteSpace(incompleteReason) &&
                incompleteReason.Contains("content_filter", StringComparison.OrdinalIgnoreCase))
            {
                return incompleteReason;
            }
            foreach (var cf in contentFilters)
            {
                if (cf.IsFilteredOrBlocked)
                    return cf.EffectiveFilteredCategories.FirstOrDefault() ?? cf.SourceType ?? "content_filter";
            }

            static string? CheckErrorCode(JsonElement obj)
            {
                if (obj.ValueKind != JsonValueKind.Object)
                    return null;
                string? code = Field(obj, "code");
                if (!string.IsNullOrWhiteSpace(code))
                {
                    string lower = code.Trim().ToLowerInvariant();
                    if (lower == "responsibleaipolicyviolation" || lower.Contains("content_filter", StringComparison.Ordinal))
                        return lower == "responsibleaipolicyviolation" ? "content_filter" : lower;
                }
                if (obj.TryGetProperty("innererror", out var inner) && inner.ValueKind == JsonValueKind.Object)
                {
                    string? innerCode = Field(inner, "code");
                    if (!string.IsNullOrWhiteSpace(innerCode))
                    {
                        string lower = innerCode.Trim().ToLowerInvariant();
                        if (lower == "responsibleaipolicyviolation" || lower.Contains("content_filter", StringComparison.Ordinal))
                            return "content_filter";
                    }
                }
                return null;
            }

            if (response.ValueKind == JsonValueKind.Object && response.TryGetProperty("error", out var respErr) &&
                CheckErrorCode(respErr) is { } rCode)
                return rCode;
            if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("error", out var rootErr) &&
                CheckErrorCode(rootErr) is { } eCode)
                return eCode;
            return CheckErrorCode(root);
        }

        private static ParsedUsageInfo ParseUsageInfo(JsonElement root, JsonElement response)
        {
            JsonElement usage = default;
            if (response.ValueKind == JsonValueKind.Object &&
                response.TryGetProperty("usage", out var ru) &&
                ru.ValueKind == JsonValueKind.Object)
            {
                usage = ru;
            }
            else if (root.ValueKind == JsonValueKind.Object &&
                     root.TryGetProperty("usage", out var topU) &&
                     topU.ValueKind == JsonValueKind.Object)
            {
                usage = topU;
            }
            if (usage.ValueKind != JsonValueKind.Object)
                return new ParsedUsageInfo(null, false, false, false, null, null, null, null);

            bool hasIn = TryIntField(usage, "input_tokens", out int inputTokens);
            bool hasOut = TryIntField(usage, "output_tokens", out int outputTokens);
            int? cachedTokens = usage.TryGetProperty("input_tokens_details", out var inDetails) &&
                                TryIntField(inDetails, "cached_tokens", out int c) ? c : null;
            int? reasoningTokens = usage.TryGetProperty("output_tokens_details", out var outDetails) &&
                                   TryIntField(outDetails, "reasoning_tokens", out int rt) ? rt : null;
            var modelUsage = new ModelTokenUsage(
                hasIn ? inputTokens : 0,
                cachedTokens ?? 0,
                hasOut ? outputTokens : 0,
                reasoningTokens ?? 0);
            return new ParsedUsageInfo(
                modelUsage,
                UsagePresent: true,
                InputTokensPresent: hasIn,
                OutputTokensPresent: hasOut,
                InputTokens: hasIn ? inputTokens : null,
                OutputTokens: hasOut ? outputTokens : null,
                CachedTokens: cachedTokens,
                ReasoningTokens: reasoningTokens);
        }

        private static bool TryIntField(JsonElement obj, string name, out int value)
        {
            if (obj.ValueKind == JsonValueKind.Object &&
                obj.TryGetProperty(name, out var f) &&
                f.ValueKind == JsonValueKind.Number &&
                f.TryGetInt32(out value))
            {
                return true;
            }
            value = 0;
            return false;
        }

        private static string? ExtractSseErrorMessage(JsonElement root, JsonElement response)
        {
            static string? FromObject(JsonElement obj)
            {
                if (obj.ValueKind != JsonValueKind.Object)
                    return null;
                string? code = Field(obj, "code");
                string? msg = Field(obj, "message");
                if (!string.IsNullOrWhiteSpace(msg))
                    return string.IsNullOrWhiteSpace(code) ? msg : $"[{code}] {msg}";
                if (!string.IsNullOrWhiteSpace(code) && TerraRateLimitGate.IsRateLimitMessage(code))
                    return $"[{code}] Too many requests";
                return null;
            }

            if (response.ValueKind == JsonValueKind.Object &&
                response.TryGetProperty("error", out var respErr) &&
                FromObject(respErr) is { } rMsg)
            {
                return rMsg;
            }
            if (root.ValueKind == JsonValueKind.Object &&
                root.TryGetProperty("error", out var rootErr) &&
                FromObject(rootErr) is { } eMsg)
            {
                return eMsg;
            }
            return FromObject(root);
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
            if (_deltaCount == 0)
                _firstDeltaChars = delta.Length;
            _deltaCount++;
            _text.Append(delta);
            onTextDelta(delta);
        }

        internal static ModelTokenUsage? ParseUsage(JsonElement response) =>
            ParseUsageInfo(default, response).Usage;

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
