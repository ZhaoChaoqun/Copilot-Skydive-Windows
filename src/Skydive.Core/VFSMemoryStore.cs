using System.Text;
using System.Text.RegularExpressions;

namespace Skydive.Core;

public enum VfsVirtualFile
{
    Notes,
    Memory,
    Preferences
}

public static class VfsVirtualFileExtensions
{
    public static readonly VfsVirtualFile[] All = [VfsVirtualFile.Notes, VfsVirtualFile.Memory, VfsVirtualFile.Preferences];

    public static string ToFileName(this VfsVirtualFile file) => file switch
    {
        VfsVirtualFile.Notes => "notes.md",
        VfsVirtualFile.Memory => "memory.md",
        VfsVirtualFile.Preferences => "preferences.md",
        _ => throw new ArgumentOutOfRangeException(nameof(file), file, null)
    };

    public static bool TryParse(string? rawPath, out VfsVirtualFile file)
    {
        file = default;
        if (string.IsNullOrWhiteSpace(rawPath))
            return false;

        string trimmed = rawPath.Trim(' ', '\t');
        if (trimmed.Contains('/') || trimmed.Contains('\\') || trimmed.Contains("..", StringComparison.Ordinal) ||
            trimmed.Contains('\0') || trimmed.Contains('\n') || trimmed.Contains('\r'))
        {
            return false;
        }

        switch (trimmed)
        {
            case "notes.md":
                file = VfsVirtualFile.Notes;
                return true;
            case "memory.md":
                file = VfsVirtualFile.Memory;
                return true;
            case "preferences.md":
                file = VfsVirtualFile.Preferences;
                return true;
            default:
                return false;
        }
    }

    public static VfsVirtualFile Resolve(string rawPath)
    {
        if (TryParse(rawPath, out var file))
            return file;
        throw new ArgumentException(
            $"Disallowed VFS path '{rawPath}'; only notes.md, memory.md, and preferences.md are permitted.",
            nameof(rawPath));
    }
}

public sealed record VfsFileMetadata(
    VfsVirtualFile File,
    int SizeBytes,
    int LineCount,
    DateTimeOffset? UpdatedAt,
    bool Exists)
{
    public string FileName => File.ToFileName();
}

public sealed record VfsTransformResult(
    bool Applied,
    string Before,
    string After,
    ulong Generation);

public sealed record VfsConsolidationApplyResult(
    bool Applied,
    IReadOnlyList<string> AddedMemory,
    IReadOnlyList<string> RemovedMemory,
    IReadOnlyList<string> AddedPreferences,
    IReadOnlyList<string> RemovedPreferences,
    ulong Generation);

/// <summary>
/// Thread-safe virtual filesystem store for `notes.md`, `memory.md`, `preferences.md`, and sandboxed Markdown notes.
/// Enforces path isolation, atomic temp-file rename writes, monotonic `MutationGeneration` fencing,
/// bounded 1800-char long-term snapshot rendering (excluding `notes.md`), structured bullet helpers, and
/// transparent read fallback from the legacy Windows `memory` directory (aligned 1:1 with macOS PR #45).
/// </summary>
public sealed class VFSMemoryStore : IMemoryStore
{
    public const int DefaultMaxLongTermSnapshotChars = 1800;
    public const int DefaultMaxEntriesPerFile = 60;

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private static readonly string[] BulletPrefixes = ["- ", "* ", "• ", "· ", "+ "];
    private static readonly HashSet<string> AllowedExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".md",
        ".txt"
    };
    private static readonly HashSet<string> ReservedDeviceNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
    };

    public static string DefaultRootDirectory => Path.GetFullPath(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "CopilotSkydive",
        "vfs"));

    public static string LegacyRootDirectory => Path.GetFullPath(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "CopilotSkydive",
        "memory"));

    public static string LegacyDotCopilotRootDirectory => Path.GetFullPath(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        ".copilot-skydive",
        "vfs"));

    private readonly object _gate = new();
    private readonly string _rootDirectory;
    private readonly string _rootPrefix;
    private readonly string? _legacyFallbackDirectory;
    private ulong _mutationGeneration;
    private ulong _longTermGeneration;
    private readonly Dictionary<VfsVirtualFile, ulong> _fileGenerations = new()
    {
        [VfsVirtualFile.Memory] = 0,
        [VfsVirtualFile.Preferences] = 0,
        [VfsVirtualFile.Notes] = 0
    };

    private static readonly Regex PromptFenceTagRegex = new(
        @"</?\s*(?:user_memory|user_instructions)\b[^>]*>",
        RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant);

    public static string SanitizePromptFence(string? text)
    {
        if (string.IsNullOrEmpty(text))
            return string.Empty;
        return PromptFenceTagRegex.Replace(text, string.Empty);
    }

    public VFSMemoryStore(
        string? rootDirectory = null,
        int maxFileBytes = 64 * 1024,
        string? legacyFallbackDirectory = null)
    {
        if (maxFileBytes <= 0)
            throw new ArgumentOutOfRangeException(nameof(maxFileBytes), "Maximum file size must be positive.");

        bool usingDefault = string.IsNullOrWhiteSpace(rootDirectory);
        string resolvedRoot = usingDefault ? DefaultRootDirectory : rootDirectory!;

        _rootDirectory = Path.GetFullPath(resolvedRoot);
        _rootPrefix = _rootDirectory.EndsWith(Path.DirectorySeparatorChar)
            ? _rootDirectory
            : _rootDirectory + Path.DirectorySeparatorChar;
        if (!string.IsNullOrWhiteSpace(legacyFallbackDirectory))
            _legacyFallbackDirectory = Path.GetFullPath(legacyFallbackDirectory);
        else if (usingDefault)
            _legacyFallbackDirectory = LegacyRootDirectory;
        else
            _legacyFallbackDirectory = null;

        MaxFileBytes = maxFileBytes;
    }

    public string RootDirectory => _rootDirectory;
    public string? LegacyFallbackDirectory => _legacyFallbackDirectory;
    public int MaxFileBytes { get; }

    public ulong CurrentGeneration()
    {
        lock (_gate)
            return _mutationGeneration;
    }

    public ulong CurrentLongTermGeneration()
    {
        lock (_gate)
            return _longTermGeneration;
    }

    public ulong CurrentFileGeneration(VfsVirtualFile file)
    {
        lock (_gate)
            return _fileGenerations.TryGetValue(file, out ulong g) ? g : _mutationGeneration;
    }

    public (string Content, ulong FileGeneration) ReadWithFileGeneration(VfsVirtualFile file)
    {
        lock (_gate)
        {
            ulong g = _fileGenerations.TryGetValue(file, out ulong fg) ? fg : _mutationGeneration;
            return (ReadLocked(file), g);
        }
    }

    public (string Memory, string Preferences, ulong Generation) SnapshotForConsolidation()
    {
        lock (_gate)
        {
            return (ReadLocked(VfsVirtualFile.Memory), ReadLocked(VfsVirtualFile.Preferences), _longTermGeneration);
        }
    }

    public VfsTransformResult Transform(
        VfsVirtualFile file,
        Func<string, string> body,
        ulong? expectedGeneration = null)
    {
        ArgumentNullException.ThrowIfNull(body);
        lock (_gate)
        {
            string before = ReadLocked(file);
            if (expectedGeneration.HasValue && expectedGeneration.Value != _mutationGeneration)
                return new VfsTransformResult(false, before, before, _mutationGeneration);

            string after = body(before);
            if (!string.Equals(after, before, StringComparison.Ordinal))
                WriteLocked(file, after);

            return new VfsTransformResult(true, before, after, _mutationGeneration);
        }
    }

    public VfsTransformResult TransformFileIfGenerationMatches(
        VfsVirtualFile file,
        ulong expectedFileGeneration,
        Func<string, string> body)
    {
        ArgumentNullException.ThrowIfNull(body);
        lock (_gate)
        {
            string before = ReadLocked(file);
            ulong currentFileGen = _fileGenerations.TryGetValue(file, out ulong fg) ? fg : _mutationGeneration;
            if (currentFileGen != expectedFileGeneration)
                return new VfsTransformResult(false, before, before, currentFileGen);

            string after = body(before);
            if (!string.Equals(after, before, StringComparison.Ordinal))
                WriteLocked(file, after);

            ulong updatedGen = _fileGenerations.TryGetValue(file, out ulong fg2) ? fg2 : _mutationGeneration;
            return new VfsTransformResult(true, before, after, updatedGen);
        }
    }

    public bool TryCommitAtomicVfsBatch(
        IReadOnlyList<(VfsVirtualFile File, string Content)> writes,
        ulong? expectedLongTermGeneration = null)
    {
        ArgumentNullException.ThrowIfNull(writes);
        lock (_gate)
        {
            if (expectedLongTermGeneration.HasValue && _longTermGeneration != expectedLongTermGeneration.Value)
                return false;

            // Validate ALL byte limits before writing any file to disk so no partial commit occurs.
            foreach (var (file, content) in writes)
            {
                int byteCount = Utf8NoBom.GetByteCount(content ?? string.Empty);
                if (byteCount > MaxFileBytes)
                {
                    throw new InvalidOperationException(
                        $"Memory file '{file.ToFileName()}' would be {byteCount} bytes, exceeding the {MaxFileBytes}-byte limit.");
                }
            }

            foreach (var (file, content) in writes)
                WriteLocked(file, content ?? string.Empty);

            return true;
        }
    }

    public (bool HadMemory, bool HadPreferences) ClearLongTermMemory()
    {
        lock (_gate)
        {
            bool hadMemory = ParseEntries(ReadLocked(VfsVirtualFile.Memory)).Count > 0 ||
                             !string.IsNullOrWhiteSpace(ReadLocked(VfsVirtualFile.Memory));
            bool hadPrefs = ParseEntries(ReadLocked(VfsVirtualFile.Preferences)).Count > 0 ||
                            !string.IsNullOrWhiteSpace(ReadLocked(VfsVirtualFile.Preferences));
            WriteLocked(VfsVirtualFile.Memory, string.Empty);
            WriteLocked(VfsVirtualFile.Preferences, string.Empty);
            // Always advance _longTermGeneration on explicit Clear-All even if files were already empty
            // so any racing background consolidator queued before Clear-All is deterministically rejected.
            unchecked { _longTermGeneration++; }
            return (hadMemory, hadPrefs);
        }
    }

    public VfsConsolidationApplyResult ApplyConsolidationIfGenerationMatches(
        ulong expectedGeneration,
        IReadOnlyList<string> memoryRemove,
        IReadOnlyList<string> memoryAdd,
        IReadOnlyList<string> preferencesRemove,
        IReadOnlyList<string> preferencesAdd,
        int maxEntriesPerFile = DefaultMaxEntriesPerFile)
    {
        lock (_gate)
        {
            if (_longTermGeneration != expectedGeneration)
            {
                return new VfsConsolidationApplyResult(
                    Applied: false,
                    AddedMemory: [],
                    RemovedMemory: [],
                    AddedPreferences: [],
                    RemovedPreferences: [],
                    Generation: _longTermGeneration);
            }

            var removedMemory = RemoveEntriesLocked(memoryRemove, VfsVirtualFile.Memory);
            var removedPrefs = RemoveEntriesLocked(preferencesRemove, VfsVirtualFile.Preferences);
            var addedMemory = UpsertEntriesLocked(memoryAdd, VfsVirtualFile.Memory, maxEntriesPerFile);
            var addedPrefs = UpsertEntriesLocked(preferencesAdd, VfsVirtualFile.Preferences, maxEntriesPerFile);
            return new VfsConsolidationApplyResult(
                Applied: true,
                AddedMemory: addedMemory,
                RemovedMemory: removedMemory,
                AddedPreferences: addedPrefs,
                RemovedPreferences: removedPrefs,
                Generation: _longTermGeneration);
        }
    }

    // MARK: - Typed VFS File Read/Write/Delete

    public string Read(VfsVirtualFile file)
    {
        lock (_gate)
            return ReadLocked(file);
    }

    public string Read(string path) => Read(VfsVirtualFileExtensions.Resolve(path));

    public void Write(VfsVirtualFile file, string content)
    {
        if (content is null)
            throw new ArgumentNullException(nameof(content));
        lock (_gate)
            WriteLocked(file, content);
    }

    public void Write(string path, string content) => Write(VfsVirtualFileExtensions.Resolve(path), content);

    public void Append(VfsVirtualFile file, string content)
    {
        if (content is null)
            throw new ArgumentNullException(nameof(content));
        lock (_gate)
        {
            string existing = ReadLocked(file);
            string updated;
            if (string.IsNullOrWhiteSpace(existing))
                updated = content;
            else if (existing.EndsWith('\n'))
                updated = existing + content;
            else
                updated = existing + "\n" + content;
            WriteLocked(file, updated);
        }
    }

    public void Delete(VfsVirtualFile file)
    {
        lock (_gate)
            WriteLocked(file, string.Empty);
    }

    public void Delete(string path) => Delete(VfsVirtualFileExtensions.Resolve(path));

    // MARK: - Structured Bullet-Line Helpers

    public static string NormalizeBulletEntry(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return string.Empty;

        string text = raw.Trim();
        foreach (string prefix in BulletPrefixes)
        {
            if (text.StartsWith(prefix, StringComparison.Ordinal))
            {
                text = text[prefix.Length..].Trim();
                break;
            }
        }

        string singleLine = text
            .Replace("\r\n", " ", StringComparison.Ordinal)
            .Replace("\n", " ", StringComparison.Ordinal)
            .Replace("\r", " ", StringComparison.Ordinal);

        string[] parts = singleLine.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        return string.Join(' ', parts);
    }

    public static string NormalizedComparisonKey(string? raw) =>
        NormalizeBulletEntry(raw).ToLowerInvariant();

    public static List<string> ParseEntries(string? content)
    {
        var entries = new List<string>();
        if (string.IsNullOrWhiteSpace(content))
            return entries;

        string normalized = content.Replace("\r\n", "\n", StringComparison.Ordinal);
        foreach (string rawLine in normalized.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            string trimmed = rawLine.Trim();
            if (trimmed.Length == 0 || trimmed.StartsWith('#'))
                continue;
            string entry = NormalizeBulletEntry(trimmed);
            if (entry.Length > 0)
                entries.Add(entry);
        }
        return entries;
    }

    public static string FormatEntries(IEnumerable<string> entries, string preservingHeadingsFrom = "")
    {
        var cleaned = entries
            .Select(NormalizeBulletEntry)
            .Where(static s => s.Length > 0)
            .ToList();
        if (cleaned.Count == 0)
            return string.Empty;

        var headings = new List<string>();
        if (!string.IsNullOrEmpty(preservingHeadingsFrom))
        {
            foreach (string rawLine in preservingHeadingsFrom.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n'))
            {
                string trimmed = rawLine.Trim();
                if (trimmed.StartsWith('#'))
                    headings.Add(trimmed);
                else if (trimmed.Length > 0)
                    break;
            }
        }

        var lines = new List<string>(headings.Count + cleaned.Count);
        lines.AddRange(headings);
        foreach (string item in cleaned)
            lines.Add("- " + item);
        return string.Join('\n', lines) + "\n";
    }

    public IReadOnlyList<string> ReadEntries(VfsVirtualFile file)
    {
        lock (_gate)
            return ParseEntries(ReadLocked(file));
    }

    public string? DeleteEntryAt(int index, VfsVirtualFile file)
    {
        lock (_gate)
        {
            string existingRaw = ReadLocked(file);
            var entries = ParseEntries(existingRaw);
            if (index < 0 || index >= entries.Count)
                return null;
            string removed = entries[index];
            entries.RemoveAt(index);
            WriteLocked(file, FormatEntries(entries, existingRaw));
            return removed;
        }
    }

    public string? DeleteEntryMatching(string entry, VfsVirtualFile file)
    {
        string targetKey = NormalizedComparisonKey(entry);
        if (targetKey.Length == 0)
            return null;

        lock (_gate)
        {
            string existingRaw = ReadLocked(file);
            var entries = ParseEntries(existingRaw);
            int idx = entries.FindIndex(e => string.Equals(NormalizedComparisonKey(e), targetKey, StringComparison.Ordinal));
            if (idx < 0)
                return null;
            string removed = entries[idx];
            entries.RemoveAt(idx);
            WriteLocked(file, FormatEntries(entries, existingRaw));
            return removed;
        }
    }

    public IReadOnlyList<string> RemoveEntries(IEnumerable<string> queries, VfsVirtualFile file)
    {
        lock (_gate)
            return RemoveEntriesLocked(queries, file);
    }

    private List<string> RemoveEntriesLocked(IEnumerable<string> queries, VfsVirtualFile file)
    {
        var normalizedQueries = queries
            .Select(NormalizedComparisonKey)
            .Where(static q => q.Length > 0)
            .ToList();
        if (normalizedQueries.Count == 0)
            return [];

        string existingRaw = ReadLocked(file);
        var entries = ParseEntries(existingRaw);
        if (entries.Count == 0)
            return [];

        var entryKeys = entries.Select(NormalizedComparisonKey).ToList();
        var indicesToRemove = new HashSet<int>();

        foreach (string query in normalizedQueries)
        {
            var exactIndices = new List<int>();
            for (int i = 0; i < entryKeys.Count; i++)
            {
                if (string.Equals(entryKeys[i], query, StringComparison.Ordinal))
                    exactIndices.Add(i);
            }
            if (exactIndices.Count > 0)
            {
                foreach (int idx in exactIndices)
                    indicesToRemove.Add(idx);
                continue;
            }

            if (query.Length < 8)
                continue;

            var fallbackIndices = new List<int>();
            for (int i = 0; i < entryKeys.Count; i++)
            {
                string key = entryKeys[i];
                if (key.Length < 8)
                    continue;
                if (!key.Contains(query, StringComparison.Ordinal) && !query.Contains(key, StringComparison.Ordinal))
                    continue;
                int shorter = Math.Min(query.Length, key.Length);
                int longer = Math.Max(query.Length, key.Length);
                if (shorter * 2 >= longer)
                    fallbackIndices.Add(i);
            }

            // Restrict conservative substring fallback strictly to a single unique candidate!
            if (fallbackIndices.Count == 1)
                indicesToRemove.Add(fallbackIndices[0]);
        }

        if (indicesToRemove.Count == 0)
            return [];

        var remaining = new List<string>(entries.Count);
        var removed = new List<string>(indicesToRemove.Count);
        for (int i = 0; i < entries.Count; i++)
        {
            if (indicesToRemove.Contains(i))
                removed.Add(entries[i]);
            else
                remaining.Add(entries[i]);
        }

        WriteLocked(file, FormatEntries(remaining, existingRaw));
        return removed;
    }

    public IReadOnlyList<string> UpsertEntries(
        IEnumerable<string> newEntries,
        VfsVirtualFile file,
        int maxEntries = DefaultMaxEntriesPerFile)
    {
        lock (_gate)
            return UpsertEntriesLocked(newEntries, file, maxEntries);
    }

    private List<string> UpsertEntriesLocked(
        IEnumerable<string> newEntries,
        VfsVirtualFile file,
        int maxEntries)
    {
        int cap = Math.Max(1, maxEntries);
        string existingRaw = ReadLocked(file);
        var entries = ParseEntries(existingRaw);
        var seenKeys = new HashSet<string>(entries.Select(NormalizedComparisonKey), StringComparer.Ordinal);
        var added = new List<string>();

        foreach (string raw in newEntries)
        {
            string cleaned = NormalizeBulletEntry(raw);
            string key = NormalizedComparisonKey(cleaned);
            if (cleaned.Length == 0 || key.Length == 0 || !seenKeys.Add(key))
                continue;
            entries.Add(cleaned);
            added.Add(cleaned);
        }

        bool trimmedToCap = entries.Count > cap;
        if (trimmedToCap)
            entries = entries.Skip(entries.Count - cap).ToList();

        if (added.Count == 0 && !trimmedToCap)
            return [];

        WriteLocked(file, FormatEntries(entries, existingRaw));
        return added;
    }

    // MARK: - Prompt & Long-Term Memory Snapshot Renderers

    public string RenderPromptSnapshot(int maxCharsPerFile = 1200)
    {
        int limit = Math.Max(64, maxCharsPerFile);
        var sections = new List<string>();
        lock (_gate)
        {
            foreach (var file in VfsVirtualFileExtensions.All)
            {
                string raw = ReadLocked(file).Trim();
                if (raw.Length == 0)
                    continue;
                string body = raw.Length > limit ? raw[..limit] + "\n...(truncated)" : raw;
                sections.Add($"## {file.ToFileName()}\n{body}");
            }
        }
        return sections.Count == 0
            ? string.Empty
            : "<vfs_memory>\n" + string.Join("\n\n", sections) + "\n</vfs_memory>";
    }

    /// <summary>
    /// Renders ONLY non-empty `memory.md` and `preferences.md` (excluding bulky `notes.md` scratchpads),
    /// bounded strictly within <paramref name="maxTotalChars"/> (default 1800 chars). Returns <c>""</c> when empty.
    /// </summary>
    public string RenderLongTermMemorySnapshot(int maxTotalChars = DefaultMaxLongTermSnapshotChars)
    {
        lock (_gate)
        {
            return FormatLongTermMemorySnapshot(
                ReadLocked(VfsVirtualFile.Memory),
                ReadLocked(VfsVirtualFile.Preferences),
                maxTotalChars);
        }
    }

    public string ReadLongTermMemorySnapshotSync(int maxTotalChars = DefaultMaxLongTermSnapshotChars) =>
        ReadLongTermMemorySnapshotSync(_rootDirectory, _legacyFallbackDirectory, maxTotalChars);

    public static string ReadLongTermMemorySnapshotSync(
        string? rootDirectory = null,
        string? legacyFallbackDirectory = null,
        int maxTotalChars = DefaultMaxLongTermSnapshotChars)
    {
        string resolvedRoot = Path.GetFullPath(string.IsNullOrWhiteSpace(rootDirectory) ? DefaultRootDirectory : rootDirectory);
        string? effectiveFallback;
        if (!string.IsNullOrWhiteSpace(legacyFallbackDirectory))
            effectiveFallback = Path.GetFullPath(legacyFallbackDirectory);
        else if (string.Equals(resolvedRoot.TrimEnd(Path.DirectorySeparatorChar), DefaultRootDirectory.TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase))
            effectiveFallback = LegacyRootDirectory;
        else
            effectiveFallback = null;

        string memoryText = ReadSyncCore(VfsVirtualFile.Memory, resolvedRoot, effectiveFallback);
        string prefsText = ReadSyncCore(VfsVirtualFile.Preferences, resolvedRoot, effectiveFallback);
        return FormatLongTermMemorySnapshot(memoryText, prefsText, maxTotalChars);
    }

    public static string FormatLongTermMemorySnapshot(
        string? memoryContent,
        string? preferencesContent,
        int maxTotalChars = DefaultMaxLongTermSnapshotChars)
    {
        int limit = Math.Max(64, maxTotalChars);
        string memoryTrimmed = SanitizePromptFence(memoryContent).Trim();
        string prefsTrimmed = SanitizePromptFence(preferencesContent).Trim();
        if (memoryTrimmed.Length == 0 && prefsTrimmed.Length == 0)
            return string.Empty;

        const string memoryHeader = "### General Memory (memory.md)\n";
        const string prefsHeader = "### User Preferences (preferences.md)\n";
        const string separator = "\n\n";

        if (memoryTrimmed.Length > 0 && prefsTrimmed.Length == 0)
        {
            int budget = Math.Max(0, limit - memoryHeader.Length);
            return EnforceHardCharLimit(memoryHeader + TruncateAtLineBoundary(memoryTrimmed, budget), limit);
        }

        if (memoryTrimmed.Length == 0 && prefsTrimmed.Length > 0)
        {
            int budget = Math.Max(0, limit - prefsHeader.Length);
            return EnforceHardCharLimit(prefsHeader + TruncateAtLineBoundary(prefsTrimmed, budget), limit);
        }

        int overhead = memoryHeader.Length + separator.Length + prefsHeader.Length;
        int availableBody = Math.Max(0, limit - overhead);
        int half = availableBody / 2;

        int memoryBudget;
        int prefsBudget;
        if (memoryTrimmed.Length <= half && prefsTrimmed.Length <= availableBody - memoryTrimmed.Length)
        {
            memoryBudget = memoryTrimmed.Length;
            prefsBudget = prefsTrimmed.Length;
        }
        else if (prefsTrimmed.Length <= half)
        {
            prefsBudget = prefsTrimmed.Length;
            memoryBudget = Math.Max(0, availableBody - prefsBudget);
        }
        else if (memoryTrimmed.Length <= half)
        {
            memoryBudget = memoryTrimmed.Length;
            prefsBudget = Math.Max(0, availableBody - memoryBudget);
        }
        else
        {
            memoryBudget = half;
            prefsBudget = Math.Max(0, availableBody - half);
        }

        string rendered = memoryHeader
            + TruncateAtLineBoundary(memoryTrimmed, memoryBudget)
            + separator
            + prefsHeader
            + TruncateAtLineBoundary(prefsTrimmed, prefsBudget);
        return EnforceHardCharLimit(rendered, limit);
    }

    private static string TruncateAtLineBoundary(string text, int maxChars)
    {
        if (maxChars <= 0)
            return string.Empty;
        if (text.Length <= maxChars)
            return text;

        const string suffix = "\n...(truncated)";
        if (maxChars <= suffix.Length)
            return text[..maxChars];

        int bodyBudget = maxChars - suffix.Length;
        string[] lines = text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        var kept = new List<string>(lines.Length);
        int used = 0;
        foreach (string line in lines)
        {
            int cost = kept.Count == 0 ? line.Length : 1 + line.Length;
            if (used + cost > bodyBudget)
                break;
            kept.Add(line);
            used += cost;
        }

        if (kept.Count == 0)
            return text[..bodyBudget] + suffix;

        return string.Join('\n', kept) + suffix;
    }

    private static string EnforceHardCharLimit(string text, int limit) =>
        text.Length > limit ? text[..limit] : text;

    public IReadOnlyList<VfsFileMetadata> ListVirtualFiles()
    {
        lock (_gate)
        {
            var result = new List<VfsFileMetadata>(VfsVirtualFileExtensions.All.Length);
            foreach (var file in VfsVirtualFileExtensions.All)
            {
                string? path = ResolveExistingReadablePath(file, _rootDirectory, _legacyFallbackDirectory);
                if (path is null || !File.Exists(path))
                {
                    result.Add(new VfsFileMetadata(file, 0, 0, null, false));
                    continue;
                }
                string content = ReadLocked(file);
                var fi = new FileInfo(path);
                int lineCount = content.Length == 0
                    ? 0
                    : content.Split('\n').Length - (content.EndsWith('\n') ? 1 : 0);
                result.Add(new VfsFileMetadata(file, (int)fi.Length, Math.Max(0, lineCount), fi.LastWriteTimeUtc, true));
            }
            return result;
        }
    }

    // MARK: - IMemoryStore Backwards-Compatible Surface

    public string ReadMemory(string? fileName = null)
    {
        lock (_gate)
        {
            if (string.IsNullOrWhiteSpace(fileName))
                return ListFilesLocked();

            (string safeName, string fullPath) = ValidateAndResolvePath(fileName);
            if (File.Exists(fullPath))
                return File.ReadAllText(fullPath, Utf8NoBom);

            if (_legacyFallbackDirectory is not null)
            {
                string legacyCandidate = Path.GetFullPath(Path.Combine(_legacyFallbackDirectory, safeName));
                if (File.Exists(legacyCandidate))
                    return File.ReadAllText(legacyCandidate, Utf8NoBom);
            }

            return $"(memory file '{safeName}' does not exist)";
        }
    }

    public string PatchMemory(string fileName, string content, string mode)
    {
        if (content is null)
            throw new ArgumentNullException(nameof(content));

        string normalizedMode = string.IsNullOrWhiteSpace(mode)
            ? "append"
            : mode.Trim().ToLowerInvariant();

        if (normalizedMode is not ("append" or "replace"))
            throw new ArgumentException($"Unsupported memory patch mode '{mode}'. Use 'append' or 'replace'.", nameof(mode));

        lock (_gate)
        {
            (string safeName, string fullPath) = ValidateAndResolvePath(fileName);

            string nextContent;
            if (normalizedMode == "replace")
            {
                nextContent = content;
            }
            else
            {
                string existing = string.Empty;
                if (File.Exists(fullPath))
                    existing = File.ReadAllText(fullPath, Utf8NoBom);
                else if (_legacyFallbackDirectory is not null)
                {
                    string legacyCandidate = Path.GetFullPath(Path.Combine(_legacyFallbackDirectory, safeName));
                    if (File.Exists(legacyCandidate))
                        existing = File.ReadAllText(legacyCandidate, Utf8NoBom);
                }

                if (existing.Length == 0 || content.Length == 0)
                    nextContent = existing + content;
                else if (existing.EndsWith('\n') || content.StartsWith('\n'))
                    nextContent = existing + content;
                else
                    nextContent = existing + "\n" + content;
            }

            int byteCount = AtomicWriteLocked(safeName, fullPath, nextContent);
            return $"Updated '{safeName}' ({normalizedMode}, {byteCount} bytes).";
        }
    }

    private string ReadLocked(VfsVirtualFile file) =>
        ReadSyncCore(file, _rootDirectory, _legacyFallbackDirectory);

    private void WriteLocked(VfsVirtualFile file, string content)
    {
        string safeName = file.ToFileName();
        string fullPath = Path.GetFullPath(Path.Combine(_rootDirectory, safeName));
        if (!fullPath.StartsWith(_rootPrefix, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException($"Memory file '{safeName}' escapes the memory sandbox.");
        _ = AtomicWriteLocked(safeName, fullPath, content);
    }

    private int AtomicWriteLocked(string safeName, string fullPath, string content)
    {
        int byteCount = Utf8NoBom.GetByteCount(content);
        if (byteCount > MaxFileBytes)
        {
            throw new InvalidOperationException(
                $"Memory file '{safeName}' would be {byteCount} bytes, exceeding the {MaxFileBytes}-byte limit.");
        }

        Directory.CreateDirectory(_rootDirectory);
        string tempPath = Path.Combine(_rootDirectory, $".{safeName}.{Guid.NewGuid():N}.tmp");
        try
        {
            File.WriteAllText(tempPath, content, Utf8NoBom);
            File.Move(tempPath, fullPath, overwrite: true);
            unchecked { _mutationGeneration++; }
            if (VfsVirtualFileExtensions.TryParse(safeName, out var vfsFile))
            {
                unchecked
                {
                    _fileGenerations[vfsFile] = (_fileGenerations.TryGetValue(vfsFile, out ulong fg) ? fg : 0) + 1;
                    if (vfsFile is VfsVirtualFile.Memory or VfsVirtualFile.Preferences)
                        _longTermGeneration++;
                }
            }
            return byteCount;
        }
        catch
        {
            try
            {
                if (File.Exists(tempPath))
                    File.Delete(tempPath);
            }
            catch
            {
                // Best-effort cleanup of temp file.
            }

            throw;
        }
    }

    private static string? ResolveExistingReadablePath(
        VfsVirtualFile file,
        string rootDirectory,
        string? legacyFallbackDirectory)
    {
        string name = file.ToFileName();
        string primary = Path.GetFullPath(Path.Combine(rootDirectory, name));
        if (File.Exists(primary))
            return primary;

        if (!string.IsNullOrWhiteSpace(legacyFallbackDirectory))
        {
            string legacy = Path.GetFullPath(Path.Combine(legacyFallbackDirectory, name));
            if (File.Exists(legacy))
                return legacy;
        }

        return null;
    }

    private static string ReadSyncCore(
        VfsVirtualFile file,
        string rootDirectory,
        string? legacyFallbackDirectory)
    {
        string? path = ResolveExistingReadablePath(file, rootDirectory, legacyFallbackDirectory);
        if (path is null)
            return string.Empty;

        try
        {
            return File.ReadAllText(path, Utf8NoBom);
        }
        catch
        {
            return string.Empty;
        }
    }

    private string ListFilesLocked()
    {
        if (!Directory.Exists(_rootDirectory))
            return "(no memory files)";

        var entries = new DirectoryInfo(_rootDirectory)
            .EnumerateFiles("*", SearchOption.TopDirectoryOnly)
            .Where(f => !f.Name.StartsWith('.') && AllowedExtensions.Contains(f.Extension))
            .OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        if (entries.Length == 0)
            return "(no memory files)";

        return string.Join('\n', entries.Select(f => $"- {f.Name} ({f.Length} bytes)"));
    }

    private (string SafeName, string FullPath) ValidateAndResolvePath(string fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName))
            throw new ArgumentException("Memory file name cannot be empty.", nameof(fileName));

        string trimmed = fileName.Trim();
        if (trimmed.Contains("..", StringComparison.Ordinal) ||
            trimmed.Contains('/') ||
            trimmed.Contains('\\') ||
            trimmed.Contains(':') ||
            trimmed.Contains('\0') ||
            Path.IsPathRooted(trimmed))
        {
            throw new ArgumentException($"Invalid memory file path '{fileName}': path traversal and directories are not allowed.", nameof(fileName));
        }

        char[] invalidChars = Path.GetInvalidFileNameChars();
        if (trimmed.IndexOfAny(invalidChars) >= 0)
            throw new ArgumentException($"Memory file name '{fileName}' contains invalid characters.", nameof(fileName));

        if (trimmed.StartsWith('.'))
            throw new ArgumentException($"Memory file name '{fileName}' cannot start with a dot.", nameof(fileName));

        string extension = Path.GetExtension(trimmed);
        if (!AllowedExtensions.Contains(extension))
            throw new ArgumentException($"Memory file '{fileName}' must use a .md or .txt extension.", nameof(fileName));

        string baseName = Path.GetFileNameWithoutExtension(trimmed);
        if (string.IsNullOrWhiteSpace(baseName) || ReservedDeviceNames.Contains(baseName))
            throw new ArgumentException($"Memory file name '{fileName}' is reserved or invalid.", nameof(fileName));

        string candidate = Path.GetFullPath(Path.Combine(_rootDirectory, trimmed));
        if (!candidate.StartsWith(_rootPrefix, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException($"Memory file '{fileName}' escapes the memory sandbox.", nameof(fileName));

        return (trimmed, candidate);
    }
}
