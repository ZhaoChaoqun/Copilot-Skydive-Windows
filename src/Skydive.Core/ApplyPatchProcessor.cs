using System.Text;

namespace Skydive.Core;

/// <summary>
/// Parses and applies standard `*** Begin Patch` / `*** End Patch` VFS patches against <see cref="VFSMemoryStore"/>.
/// Supports `notes.md`, `memory.md`, `preferences.md`, and `taskN/notes.md` strictly inside the VFS sandbox,
/// performing additive merges, candidate sanitization, and entry-cap enforcement on long-term memory files
/// (aligned 1:1 with macOS PR #45 `ApplyPatchProcessor`).
/// </summary>
public static class ApplyPatchProcessor
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    public sealed class PatchException(string message) : Exception(message);

    public sealed record PatchSummary(
        IReadOnlyList<string> Added,
        IReadOnlyList<string> Updated,
        IReadOnlyList<string> Deleted,
        IReadOnlyList<string>? MemoryNotices = null)
    {
        public IReadOnlyList<string> EffectiveMemoryNotices => MemoryNotices ?? [];

        public bool MutatedLongTermMemory =>
            Added.Any(IsLongTermMemoryPath) ||
            Updated.Any(IsLongTermMemoryPath) ||
            Deleted.Any(IsLongTermMemoryPath);

        public string Description
        {
            get
            {
                var parts = new List<string>(3);
                if (Added.Count > 0) parts.Add("added: " + string.Join(", ", Added));
                if (Updated.Count > 0) parts.Add("updated: " + string.Join(", ", Updated));
                if (Deleted.Count > 0) parts.Add("deleted: " + string.Join(", ", Deleted));
                return parts.Count == 0
                    ? "No files changed."
                    : $"Applied patch ({string.Join("; ", parts)}).";
            }
        }
    }

    public abstract record Operation;
    public sealed record AddFileOperation(string Path, string Content) : Operation;
    public sealed record UpdateFileOperation(string Path, IReadOnlyList<Hunk> Hunks) : Operation;
    public sealed record DeleteFileOperation(string Path) : Operation;

    public sealed record Hunk(IReadOnlyList<HunkLine> Lines);

    public enum HunkLineKind { Context, Remove, Add }
    public sealed record HunkLine(HunkLineKind Kind, string Text);

    public static string ValidateVfsPath(string rawPath)
    {
        string trimmed = (rawPath ?? string.Empty).Trim();
        if (trimmed.Length == 0 ||
            trimmed.StartsWith('/') ||
            trimmed.StartsWith('~') ||
            trimmed.Contains("..", StringComparison.Ordinal) ||
            trimmed.Contains('\\') ||
            trimmed.Contains('\0'))
        {
            throw new PatchException($"Disallowed VFS patch path: {rawPath}");
        }

        if (VfsVirtualFileExtensions.TryParse(trimmed, out _))
            return trimmed;

        // Allow `task<digits>/notes.md`
        string[] parts = trimmed.Split('/');
        if (parts.Length == 2 &&
            parts[0].StartsWith("task", StringComparison.Ordinal) &&
            parts[0].Length > 4 &&
            parts[0].AsSpan(4).ToString().All(char.IsAsciiDigit) &&
            string.Equals(parts[1], "notes.md", StringComparison.Ordinal))
        {
            return trimmed;
        }

        throw new PatchException($"Disallowed VFS patch path: {rawPath}");
    }

    public static IReadOnlyList<Operation> Parse(string patchText)
    {
        if (string.IsNullOrWhiteSpace(patchText))
            throw new PatchException("Patch must start with '*** Begin Patch' and end with '*** End Patch'.");

        string[] rawLines = patchText.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        int startIdx = Array.FindIndex(rawLines, static l => l.Trim() == "*** Begin Patch");
        int endIdx = Array.FindLastIndex(rawLines, static l => l.Trim() == "*** End Patch");
        if (startIdx < 0 || endIdx <= startIdx)
            throw new PatchException("Patch must start with '*** Begin Patch' and end with '*** End Patch'.");

        var ops = new List<Operation>();
        int i = startIdx + 1;
        while (i < endIdx)
        {
            string line = rawLines[i];
            if (line.StartsWith("*** Add File:", StringComparison.Ordinal))
            {
                string path = ValidateVfsPath(line["*** Add File:".Length..]);
                i++;
                var contentLines = new List<string>();
                while (i < endIdx && !rawLines[i].StartsWith("*** ", StringComparison.Ordinal))
                {
                    string l = rawLines[i];
                    contentLines.Add(l.StartsWith('+') ? l[1..] : l);
                    i++;
                }
                ops.Add(new AddFileOperation(path, string.Join('\n', contentLines)));
            }
            else if (line.StartsWith("*** Delete File:", StringComparison.Ordinal))
            {
                string path = ValidateVfsPath(line["*** Delete File:".Length..]);
                ops.Add(new DeleteFileOperation(path));
                i++;
            }
            else if (line.StartsWith("*** Update File:", StringComparison.Ordinal))
            {
                string path = ValidateVfsPath(line["*** Update File:".Length..]);
                i++;
                var hunks = new List<Hunk>();
                var currentHunkLines = new List<HunkLine>();

                while (i < endIdx && !rawLines[i].StartsWith("*** ", StringComparison.Ordinal))
                {
                    string l = rawLines[i];
                    if (l.StartsWith("@@", StringComparison.Ordinal))
                    {
                        if (currentHunkLines.Count > 0)
                        {
                            hunks.Add(new Hunk(currentHunkLines));
                            currentHunkLines = [];
                        }
                    }
                    else if (l.StartsWith('+'))
                    {
                        currentHunkLines.Add(new HunkLine(HunkLineKind.Add, l[1..]));
                    }
                    else if (l.StartsWith('-'))
                    {
                        currentHunkLines.Add(new HunkLine(HunkLineKind.Remove, l[1..]));
                    }
                    else if (l.StartsWith(' '))
                    {
                        currentHunkLines.Add(new HunkLine(HunkLineKind.Context, l[1..]));
                    }
                    else
                    {
                        currentHunkLines.Add(new HunkLine(HunkLineKind.Context, l));
                    }
                    i++;
                }

                if (currentHunkLines.Count > 0)
                    hunks.Add(new Hunk(currentHunkLines));

                ops.Add(new UpdateFileOperation(path, hunks));
            }
            else if (string.IsNullOrWhiteSpace(line))
            {
                i++;
            }
            else
            {
                throw new PatchException($"Unsupported patch directive: {line}");
            }
        }

        return ops;
    }

    public static string ApplyHunks(IReadOnlyList<Hunk> hunks, string original, string fileName)
    {
        var lines = string.IsNullOrEmpty(original)
            ? new List<string>()
            : original.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n').ToList();

        foreach (var hunk in hunks)
        {
            var expectedOld = new List<string>();
            var replacement = new List<string>();
            foreach (var hl in hunk.Lines)
            {
                switch (hl.Kind)
                {
                    case HunkLineKind.Context:
                        expectedOld.Add(hl.Text);
                        replacement.Add(hl.Text);
                        break;
                    case HunkLineKind.Remove:
                        expectedOld.Add(hl.Text);
                        break;
                    case HunkLineKind.Add:
                        replacement.Add(hl.Text);
                        break;
                }
            }

            if (expectedOld.Count == 0)
            {
                lines.AddRange(replacement);
                continue;
            }

            int matchIndex = FindSubsequence(expectedOld, lines);
            if (matchIndex < 0)
                throw new PatchException($"Failed to match update hunk context in {fileName}.");

            lines.RemoveRange(matchIndex, expectedOld.Count);
            lines.InsertRange(matchIndex, replacement);
        }

        return string.Join('\n', lines);
    }

    public static Task<PatchSummary> ApplyAsync(
        string patchText,
        VFSMemoryStore store,
        CancellationToken ct = default,
        ulong? expectedLongTermGeneration = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        return Task.Run(() => Apply(patchText, store, ct, expectedLongTermGeneration), ct);
    }

    public static PatchSummary Apply(
        string patchText,
        VFSMemoryStore store,
        CancellationToken ct = default,
        ulong? expectedLongTermGeneration = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        var ops = Parse(patchText);
        var added = new List<string>();
        var updated = new List<string>();
        var deleted = new List<string>();
        var memoryNotices = new List<string>();

        // Stage ALL file operations in memory first so a later hunk/context/size failure NEVER leaves
        // earlier operations partially committed on disk.
        var stagedVfs = new Dictionary<VfsVirtualFile, (string Before, string Current, string Path)>();
        var stagedOther = new Dictionary<string, (bool Delete, string Content)>(StringComparer.OrdinalIgnoreCase);

        string GetStagedVfsCurrent(VfsVirtualFile file, string rawPath)
        {
            if (stagedVfs.TryGetValue(file, out var entry))
                return entry.Current;
            string initial = store.Read(file);
            stagedVfs[file] = (initial, initial, rawPath);
            return initial;
        }

        string GetStagedOtherCurrent(string rawPath)
        {
            if (stagedOther.TryGetValue(rawPath, out var entry))
                return entry.Delete ? string.Empty : entry.Content;
            return ReadFile(rawPath, store);
        }

        foreach (var op in ops)
        {
            ct.ThrowIfCancellationRequested();
            switch (op)
            {
                case AddFileOperation addOp:
                {
                    if (TryGetLongTermMemoryFile(addOp.Path, out var vfsFile))
                    {
                        string existing = GetStagedVfsCurrent(vfsFile, addOp.Path);
                        string sanitizedIncoming = SanitizeLongTermMemoryText(addOp.Content);
                        string next = !string.IsNullOrWhiteSpace(existing)
                            ? CapLongTermMemoryEntries(MergeAdditiveLines(existing, sanitizedIncoming))
                            : CapLongTermMemoryEntries(sanitizedIncoming);
                        stagedVfs[vfsFile] = (stagedVfs[vfsFile].Before, next, addOp.Path);
                        if (!string.IsNullOrWhiteSpace(existing))
                            updated.Add(addOp.Path);
                        else
                            added.Add(addOp.Path);
                    }
                    else if (VfsVirtualFileExtensions.TryParse(addOp.Path, out var otherVfs))
                    {
                        _ = GetStagedVfsCurrent(otherVfs, addOp.Path);
                        stagedVfs[otherVfs] = (stagedVfs[otherVfs].Before, addOp.Content, addOp.Path);
                        added.Add(addOp.Path);
                    }
                    else
                    {
                        _ = ResolveSubPath(addOp.Path, store.RootDirectory);
                        stagedOther[addOp.Path] = (Delete: false, addOp.Content);
                        added.Add(addOp.Path);
                    }
                    break;
                }

                case UpdateFileOperation updateOp:
                {
                    if (TryGetLongTermMemoryFile(updateOp.Path, out var vfsFile))
                    {
                        string current = GetStagedVfsCurrent(vfsFile, updateOp.Path);
                        string patched = ApplyHunks(updateOp.Hunks, current, updateOp.Path);
                        string sanitized = SanitizeNewlyAddedLines(current, patched);
                        string next = CapLongTermMemoryEntries(sanitized);
                        stagedVfs[vfsFile] = (stagedVfs[vfsFile].Before, next, updateOp.Path);
                        updated.Add(updateOp.Path);
                    }
                    else if (VfsVirtualFileExtensions.TryParse(updateOp.Path, out var otherVfs))
                    {
                        string current = GetStagedVfsCurrent(otherVfs, updateOp.Path);
                        string patched = ApplyHunks(updateOp.Hunks, current, updateOp.Path);
                        stagedVfs[otherVfs] = (stagedVfs[otherVfs].Before, patched, updateOp.Path);
                        updated.Add(updateOp.Path);
                    }
                    else
                    {
                        string current = GetStagedOtherCurrent(updateOp.Path);
                        string patched = ApplyHunks(updateOp.Hunks, current, updateOp.Path);
                        stagedOther[updateOp.Path] = (Delete: false, patched);
                        updated.Add(updateOp.Path);
                    }
                    break;
                }

                case DeleteFileOperation deleteOp:
                {
                    if (TryGetLongTermMemoryFile(deleteOp.Path, out var vfsFile))
                    {
                        _ = GetStagedVfsCurrent(vfsFile, deleteOp.Path);
                        stagedVfs[vfsFile] = (stagedVfs[vfsFile].Before, string.Empty, deleteOp.Path);
                        deleted.Add(deleteOp.Path);
                    }
                    else if (VfsVirtualFileExtensions.TryParse(deleteOp.Path, out var otherVfs))
                    {
                        _ = GetStagedVfsCurrent(otherVfs, deleteOp.Path);
                        stagedVfs[otherVfs] = (stagedVfs[otherVfs].Before, string.Empty, deleteOp.Path);
                        deleted.Add(deleteOp.Path);
                    }
                    else
                    {
                        _ = ResolveSubPath(deleteOp.Path, store.RootDirectory);
                        stagedOther[deleteOp.Path] = (Delete: true, string.Empty);
                        deleted.Add(deleteOp.Path);
                    }
                    break;
                }
            }
        }

        ct.ThrowIfCancellationRequested();

        // Commit VFS files atomically under VFSMemoryStore._gate with optional long-term generation fence.
        if (stagedVfs.Count > 0)
        {
            var vfsWrites = stagedVfs
                .Select(kv => (kv.Key, kv.Value.Current))
                .ToList();
            bool committed = store.TryCommitAtomicVfsBatch(vfsWrites, expectedLongTermGeneration);
            if (!committed)
                throw new OperationCanceledException("Long-term memory generation changed before patch commit.");

            foreach (var kv in stagedVfs)
            {
                if (kv.Key is VfsVirtualFile.Memory or VfsVirtualFile.Preferences)
                {
                    if (string.IsNullOrWhiteSpace(kv.Value.Current) && !string.IsNullOrWhiteSpace(kv.Value.Before))
                        memoryNotices.Add($"Cleared {kv.Value.Path}");
                    else
                        memoryNotices.AddRange(DiffMemoryNotices(kv.Value.Path, kv.Value.Before, kv.Value.Current));
                }
            }
        }

        foreach (var kv in stagedOther)
        {
            if (kv.Value.Delete)
                DeleteFile(kv.Key, store);
            else
                WriteFile(kv.Key, kv.Value.Content, store);
        }

        return new PatchSummary(added, updated, deleted, memoryNotices);
    }

    /// <summary>
    /// Merges incoming lines into an already-non-empty `memory.md` / `preferences.md` without overwriting
    /// existing memories or duplicating normalized lines/headings.
    /// </summary>
    public static string MergeAdditiveLines(string existing, string incoming)
    {
        string normalizedExisting = (existing ?? string.Empty).Replace("\r\n", "\n", StringComparison.Ordinal);
        string normalizedIncoming = (incoming ?? string.Empty).Replace("\r\n", "\n", StringComparison.Ordinal);

        var existingLines = normalizedExisting.Split('\n').ToList();
        while (existingLines.Count > 0 && string.IsNullOrWhiteSpace(existingLines[^1]))
            existingLines.RemoveAt(existingLines.Count - 1);

        var existingHeadings = new HashSet<string>(StringComparer.Ordinal);
        var existingKeys = new HashSet<string>(StringComparer.Ordinal);
        foreach (string line in existingLines)
        {
            string trimmed = line.Trim();
            if (trimmed.Length == 0)
                continue;
            if (trimmed.StartsWith('#'))
                existingHeadings.Add(trimmed.ToLowerInvariant());
            else
            {
                string key = VFSMemoryStore.NormalizedComparisonKey(trimmed);
                if (key.Length > 0)
                    existingKeys.Add(key);
            }
        }

        var appended = new List<string>();
        foreach (string rawLine in normalizedIncoming.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            string trimmed = rawLine.Trim();
            if (trimmed.Length == 0)
                continue;
            if (trimmed.StartsWith('#'))
            {
                string headingKey = trimmed.ToLowerInvariant();
                if (existingHeadings.Add(headingKey))
                    appended.Add(trimmed);
                continue;
            }
            string key = VFSMemoryStore.NormalizedComparisonKey(trimmed);
            if (key.Length == 0 || !existingKeys.Add(key))
                continue;
            appended.Add(rawLine);
        }

        var merged = new List<string>(existingLines.Count + appended.Count);
        merged.AddRange(existingLines);
        merged.AddRange(appended);
        return merged.Count == 0 ? string.Empty : string.Join('\n', merged) + "\n";
    }

    public static IReadOnlyList<string> DiffMemoryNotices(string path, string before, string after)
    {
        var beforeEntries = VFSMemoryStore.ParseEntries(before);
        var afterEntries = VFSMemoryStore.ParseEntries(after);
        var beforeKeys = new HashSet<string>(beforeEntries.Select(VFSMemoryStore.NormalizedComparisonKey), StringComparer.Ordinal);
        var afterKeys = new HashSet<string>(afterEntries.Select(VFSMemoryStore.NormalizedComparisonKey), StringComparer.Ordinal);

        if (afterEntries.Count == 0 && beforeEntries.Count > 0)
            return [$"Cleared {path}"];

        var notices = new List<string>();
        foreach (string entry in afterEntries)
        {
            if (!beforeKeys.Contains(VFSMemoryStore.NormalizedComparisonKey(entry)))
                notices.Add($"+ Added to {path}: {entry}");
        }
        foreach (string entry in beforeEntries)
        {
            if (!afterKeys.Contains(VFSMemoryStore.NormalizedComparisonKey(entry)))
                notices.Add($"- Removed from {path}: {entry}");
        }
        return notices;
    }

    private static bool IsLongTermMemoryPath(string path) =>
        string.Equals(path, "memory.md", StringComparison.Ordinal) ||
        string.Equals(path, "preferences.md", StringComparison.Ordinal);

    private static bool TryGetLongTermMemoryFile(string path, out VfsVirtualFile file)
    {
        if (string.Equals(path, "memory.md", StringComparison.Ordinal))
        {
            file = VfsVirtualFile.Memory;
            return true;
        }
        if (string.Equals(path, "preferences.md", StringComparison.Ordinal))
        {
            file = VfsVirtualFile.Preferences;
            return true;
        }
        file = default;
        return false;
    }

    private static readonly HashSet<string> AllowedCanonicalMemoryHeadings = new(StringComparer.OrdinalIgnoreCase)
    {
        "# Memory",
        "# User Memory",
        "# General Memory",
        "# Preferences",
        "# User Preferences",
        "## Memory",
        "## User Memory",
        "## Preferences",
        "## User Preferences"
    };

    private static bool IsAllowedCanonicalHeading(string trimmedLine) =>
        AllowedCanonicalMemoryHeadings.Contains(trimmedLine);

    internal static string SanitizeLongTermMemoryText(string content)
    {
        string[] lines = (content ?? string.Empty).Replace("\r\n", "\n", StringComparison.Ordinal)
            .Split('\n', StringSplitOptions.RemoveEmptyEntries);
        var kept = new List<string>();
        foreach (string line in lines)
        {
            string trimmed = line.Trim();
            if (trimmed.Length == 0)
                continue;
            if (IsAllowedCanonicalHeading(trimmed))
                kept.Add(trimmed);
            else if (MemoryConsolidator.SanitizeCandidate(trimmed.TrimStart('#').Trim()) is { } sanitized)
                kept.Add("- " + sanitized);
        }
        return kept.Count == 0 ? string.Empty : string.Join('\n', kept) + "\n";
    }

    private static string SanitizeNewlyAddedLines(string before, string after)
    {
        var existingKeys = new HashSet<string>(
            VFSMemoryStore.ParseEntries(before).Select(VFSMemoryStore.NormalizedComparisonKey),
            StringComparer.Ordinal);
        string[] lines = (after ?? string.Empty).Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        var kept = new List<string>(lines.Length);
        foreach (string line in lines)
        {
            string trimmed = line.Trim();
            if (trimmed.Length == 0)
            {
                kept.Add(line);
                continue;
            }
            if (IsAllowedCanonicalHeading(trimmed))
            {
                kept.Add(trimmed);
                continue;
            }
            string candidateRaw = trimmed.StartsWith('#') ? trimmed.TrimStart('#').Trim() : trimmed;
            string key = VFSMemoryStore.NormalizedComparisonKey(candidateRaw);
            if (existingKeys.Contains(key))
                kept.Add(line);
            else if (MemoryConsolidator.SanitizeCandidate(candidateRaw) is { } sanitized)
                kept.Add("- " + sanitized);
        }
        var nonEmpty = kept.Where(static l => !string.IsNullOrWhiteSpace(l)).ToList();
        return nonEmpty.Count == 0 ? string.Empty : string.Join('\n', nonEmpty) + "\n";
    }

    internal static string CapLongTermMemoryEntries(string content, int maxEntries = VFSMemoryStore.DefaultMaxEntriesPerFile)
    {
        int cap = Math.Max(1, maxEntries);
        var entries = VFSMemoryStore.ParseEntries(content);
        if (entries.Count <= cap)
            return content;
        var capped = entries.Skip(entries.Count - cap).ToList();
        return VFSMemoryStore.FormatEntries(capped, content);
    }

    private static string ReadFile(string path, VFSMemoryStore store)
    {
        if (VfsVirtualFileExtensions.TryParse(path, out var vfsFile))
            return store.Read(vfsFile);
        string full = ResolveSubPath(path, store.RootDirectory);
        return File.Exists(full) ? File.ReadAllText(full, Utf8NoBom) : string.Empty;
    }

    private static void WriteFile(string path, string content, VFSMemoryStore store)
    {
        if (VfsVirtualFileExtensions.TryParse(path, out var vfsFile))
        {
            store.Write(vfsFile, content);
            return;
        }
        string full = ResolveSubPath(path, store.RootDirectory);
        string? dir = Path.GetDirectoryName(full);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);
        string tmp = full + $".{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllText(tmp, content, Utf8NoBom);
            File.Move(tmp, full, overwrite: true);
        }
        catch
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
            throw;
        }
    }

    private static void DeleteFile(string path, VFSMemoryStore store)
    {
        if (VfsVirtualFileExtensions.TryParse(path, out var vfsFile))
        {
            store.Delete(vfsFile);
            return;
        }
        string full = ResolveSubPath(path, store.RootDirectory);
        if (File.Exists(full))
            File.Delete(full);
    }

    private static string ResolveSubPath(string relativePath, string rootDirectory)
    {
        string normalized = relativePath.Replace('/', Path.DirectorySeparatorChar);
        string root = Path.GetFullPath(rootDirectory);
        string prefix = root.EndsWith(Path.DirectorySeparatorChar) ? root : root + Path.DirectorySeparatorChar;
        string full = Path.GetFullPath(Path.Combine(root, normalized));
        if (!full.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            throw new PatchException($"Disallowed VFS patch path: {relativePath}");
        return full;
    }

    private static int FindSubsequence(List<string> needle, List<string> haystack)
    {
        if (needle.Count == 0 || needle.Count > haystack.Count)
            return -1;
        int limit = haystack.Count - needle.Count;
        for (int start = 0; start <= limit; start++)
        {
            bool matched = true;
            for (int offset = 0; offset < needle.Count; offset++)
            {
                if (!string.Equals(haystack[start + offset], needle[offset], StringComparison.Ordinal))
                {
                    matched = false;
                    break;
                }
            }
            if (matched)
                return start;
        }
        return -1;
    }
}
