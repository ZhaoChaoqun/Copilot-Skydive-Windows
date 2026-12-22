using System.Text;

namespace Skydive.Core;

public sealed class VFSMemoryStore : IMemoryStore
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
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

    private readonly object _gate = new();
    private readonly string _rootDirectory;
    private readonly string _rootPrefix;

    public VFSMemoryStore(string? rootDirectory = null, int maxFileBytes = 64 * 1024)
    {
        if (maxFileBytes <= 0)
            throw new ArgumentOutOfRangeException(nameof(maxFileBytes), "Maximum file size must be positive.");

        string resolvedRoot = string.IsNullOrWhiteSpace(rootDirectory)
            ? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "CopilotSkydive",
                "memory")
            : rootDirectory;

        _rootDirectory = Path.GetFullPath(resolvedRoot);
        _rootPrefix = _rootDirectory.EndsWith(Path.DirectorySeparatorChar)
            ? _rootDirectory
            : _rootDirectory + Path.DirectorySeparatorChar;
        MaxFileBytes = maxFileBytes;
    }

    public string RootDirectory => _rootDirectory;

    public int MaxFileBytes { get; }

    public string ReadMemory(string? fileName = null)
    {
        lock (_gate)
        {
            if (string.IsNullOrWhiteSpace(fileName))
                return ListFilesLocked();

            (string safeName, string fullPath) = ValidateAndResolvePath(fileName);
            if (!File.Exists(fullPath))
                return $"(memory file '{safeName}' does not exist)";

            return File.ReadAllText(fullPath, Utf8NoBom);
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
            if (normalizedMode == "replace" || !File.Exists(fullPath))
            {
                nextContent = content;
            }
            else
            {
                string existing = File.ReadAllText(fullPath, Utf8NoBom);
                if (existing.Length == 0 || content.Length == 0)
                {
                    nextContent = existing + content;
                }
                else if (existing.EndsWith('\n') || content.StartsWith('\n'))
                {
                    nextContent = existing + content;
                }
                else
                {
                    nextContent = existing + "\n" + content;
                }
            }

            int byteCount = Utf8NoBom.GetByteCount(nextContent);
            if (byteCount > MaxFileBytes)
            {
                throw new InvalidOperationException(
                    $"Memory file '{safeName}' would be {byteCount} bytes, exceeding the {MaxFileBytes}-byte limit.");
            }

            Directory.CreateDirectory(_rootDirectory);
            string tempPath = Path.Combine(_rootDirectory, $".{safeName}.{Guid.NewGuid():N}.tmp");
            try
            {
                File.WriteAllText(tempPath, nextContent, Utf8NoBom);
                File.Move(tempPath, fullPath, overwrite: true);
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

            return $"Updated '{safeName}' ({normalizedMode}, {byteCount} bytes).";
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
