
using System.IO;
using System.Text.Json;
using Kestrel.Config;

namespace Kestrel.Memory;

public sealed class SandboxFileSystem
{
    private static readonly HashSet<string> BinaryExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".jpg", ".jpeg", ".png", ".webp", ".gif", ".bmp", ".ico",
        ".bin", ".exe", ".dll", ".zip", ".gz", ".7z", ".pdf",
        ".mp3", ".wav", ".mp4", ".avi", ".mov"
    };

    private static readonly HashSet<string> WindowsReservedDeviceNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
    };

    private readonly object _fsGate = new();

    public string RootPath { get; }

    public SandboxFileSystem(LoadedConfig config)
    {
        RootPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(config.SandboxRootPath));
        Directory.CreateDirectory(RootPath);
        Directory.CreateDirectory(Path.Combine(RootPath, "system"));
        Directory.CreateDirectory(Path.Combine(RootPath, "captures"));
        Directory.CreateDirectory(Path.Combine(RootPath, "inbox_attachments"));
    }

    public bool IsAllowed(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return false;

        // Block control characters, null bytes, NTFS Alternate Data Streams (':'), and wildcards/invalid path chars.
        if (path.Any(char.IsControl) ||
            path.IndexOfAny(['\0', ':', '*', '?', '"', '<', '>', '|']) >= 0)
        {
            return false;
        }

        // Block rooted, drive-relative, and UNC paths (e.g. \Windows, /etc, \\server\share, \\?\C:\, C:\...).
        if (Path.IsPathRooted(path) || path.StartsWith('/') || path.StartsWith('\\'))
            return false;

        // Trim at most one trailing directory separator for directory paths like "captures/".
        var trimmed = path.TrimEnd('/', '\\');
        if (string.IsNullOrEmpty(trimmed))
            return false;

        var segments = trimmed.Split(['/', '\\'], StringSplitOptions.None);
        foreach (var segment in segments)
        {
            if (string.IsNullOrEmpty(segment))
                return false;

            // Block "." , "..", and multi-dot segments like "...".
            if (segment == "." || segment == ".." || segment.All(c => c == '.'))
                return false;

            // Block trailing dots/spaces that Windows silently normalizes.
            if (segment.EndsWith('.') || segment.EndsWith(' '))
                return false;

            // Block Windows reserved device names (e.g. CON, NUL, COM1, LPT1.txt).
            var stem = Path.GetFileNameWithoutExtension(segment);
            if (WindowsReservedDeviceNames.Contains(segment) || WindowsReservedDeviceNames.Contains(stem))
                return false;
        }

        try
        {
            var candidate = Path.GetFullPath(Path.Combine(RootPath, trimmed));
            var rootPrefix = Path.EndsInDirectorySeparator(RootPath)
                ? RootPath
                : RootPath + Path.DirectorySeparatorChar;
            if (!candidate.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase))
                return false;

            // Block symlinks / NTFS junctions inside the sandbox that could point outside RootPath.
            if (ContainsReparsePoint(segments))
                return false;

            return true;
        }
        catch
        {
            return false;
        }
    }

    public string ResolveSafePath(string relativePath)
    {
        if (!IsAllowed(relativePath))
            throw new UnauthorizedAccessException($"Path is not allowed inside sandbox: {relativePath}");

        var trimmed = relativePath.TrimEnd('/', '\\');
        return Path.GetFullPath(Path.Combine(RootPath, trimmed));
    }

    public string WriteFile(string relativePath, string content)
    {
        lock (_fsGate)
        {
            var target = ResolveSafePath(relativePath);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.WriteAllText(target, content);
        }
        return $"FS_WRITTEN: {relativePath} ({content.Length} chars)";
    }

    public string ReadFile(string relativePath)
    {
        lock (_fsGate)
        {
            return File.ReadAllText(ResolveSafePath(relativePath));
        }
    }

    public string ListFiles(string relativeDir = "")
    {
        lock (_fsGate)
        {
            var dir = string.IsNullOrEmpty(relativeDir)
                ? RootPath
                : ResolveSafePath(relativeDir);

            if (!Directory.Exists(dir))
                return "[]";

            var files = Directory.GetFiles(dir, "*", SearchOption.AllDirectories)
                .Select(f => Path.GetRelativePath(RootPath, f).Replace('\\', '/'));
            return JsonSerializer.Serialize(files);
        }
    }

    public string DeleteFile(string relativePath)
    {
        lock (_fsGate)
        {
            var target = ResolveSafePath(relativePath);
            if (IsProtectedSystemPath(target))
                return $"ERR_PROTECTED_SYSTEM_PATH: {relativePath}";

            if (!File.Exists(target))
                return $"ERR_FILE_NOT_FOUND: {relativePath}";

            File.Delete(target);
        }

        return $"FS_DELETED: {relativePath}";
    }

    public string EditFile(string relativePath, string oldText, string newText, bool replaceAll = false)
    {
        if (string.IsNullOrEmpty(oldText))
            return "ERR_OLD_TEXT_EMPTY: oldText cannot be empty.";

        lock (_fsGate)
        {
            var target = ResolveSafePath(relativePath);
            if (IsProtectedSystemPath(target))
                return $"ERR_PROTECTED_SYSTEM_PATH: {relativePath}";

            if (!File.Exists(target))
                return $"ERR_FILE_NOT_FOUND: {relativePath}";

            var original = File.ReadAllText(target);
            var usesCrlf = original.Contains("\r\n", StringComparison.Ordinal);

            var normalizedContent = original.Replace("\r\n", "\n");
            var normalizedOld = oldText.Replace("\r\n", "\n");
            var normalizedNew = (newText ?? string.Empty).Replace("\r\n", "\n");

            int matchCount = CountOccurrences(normalizedContent, normalizedOld);
            if (matchCount == 0)
                return $"ERR_TARGET_NOT_FOUND: oldText was not found in {relativePath}.";

            if (matchCount > 1 && !replaceAll)
                return $"ERR_TARGET_NOT_UNIQUE: oldText matched {matchCount} times in {relativePath}. Include more surrounding context or set replaceAll=true.";

            string updated;
            int replacedCount;
            if (replaceAll)
            {
                updated = normalizedContent.Replace(normalizedOld, normalizedNew, StringComparison.Ordinal);
                replacedCount = matchCount;
            }
            else
            {
                var idx = normalizedContent.IndexOf(normalizedOld, StringComparison.Ordinal);
                updated = string.Concat(
                    normalizedContent.AsSpan(0, idx),
                    normalizedNew,
                    normalizedContent.AsSpan(idx + normalizedOld.Length));
                replacedCount = 1;
            }

            var finalContent = usesCrlf ? updated.Replace("\n", "\r\n") : updated;
            File.WriteAllText(target, finalContent);

            return $"FS_EDITED: {relativePath} (replacements={replacedCount}, length={finalContent.Length} chars)";
        }
    }

    public string SearchFiles(string query, string relativePath = "", bool caseSensitive = false, int maxMatches = 25)
    {
        if (string.IsNullOrWhiteSpace(query))
            return "ERR_QUERY_EMPTY: Provide non-empty search text.";

        var safeLimit = Math.Clamp(maxMatches, 1, 100);
        var comparison = caseSensitive ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        var matches = new List<object>();
        var truncated = false;

        lock (_fsGate)
        {
            var target = string.IsNullOrEmpty(relativePath)
                ? RootPath
                : ResolveSafePath(relativePath);

            IEnumerable<string> candidateFiles;
            if (File.Exists(target))
            {
                candidateFiles = [target];
            }
            else if (Directory.Exists(target))
            {
                candidateFiles = Directory
                    .GetFiles(target, "*", SearchOption.AllDirectories)
                    .OrderBy(p => p, StringComparer.OrdinalIgnoreCase);
            }
            else
            {
                return $"ERR_PATH_NOT_FOUND: {relativePath}";
            }

            foreach (var file in candidateFiles)
            {
                if (!IsSearchableTextFile(file))
                    continue;

                var relFile = Path.GetRelativePath(RootPath, file).Replace('\\', '/');
                int lineNumber = 0;

                foreach (var line in File.ReadLines(file))
                {
                    lineNumber++;
                    if (line.Contains(query, comparison))
                    {
                        var clipped = line.Trim();
                        if (clipped.Length > 240)
                            clipped = clipped[..240] + "...";

                        matches.Add(new
                        {
                            file = relFile,
                            line = lineNumber,
                            text = clipped
                        });

                        if (matches.Count >= safeLimit)
                        {
                            truncated = true;
                            break;
                        }
                    }
                }

                if (truncated)
                    break;
            }
        }

        return JsonSerializer.Serialize(new
        {
            query,
            matchCount = matches.Count,
            truncated,
            matches
        }, new JsonSerializerOptions { WriteIndented = true });
    }

    private static bool IsSearchableTextFile(string fullPath)
    {
        var ext = Path.GetExtension(fullPath);
        if (BinaryExtensions.Contains(ext))
            return false;

        var info = new FileInfo(fullPath);
        if (info.Length == 0 || info.Length > 2 * 1024 * 1024)
            return false;

        Span<byte> header = stackalloc byte[256];
        using var fs = File.OpenRead(fullPath);
        int read = fs.Read(header);
        for (int i = 0; i < read; i++)
        {
            if (header[i] == 0)
                return false;
        }

        return true;
    }

    public bool IsSystemPath(string? relativePath)
    {
        if (!IsAllowed(relativePath))
            return false;

        return IsProtectedSystemPath(ResolveSafePath(relativePath!));
    }

    private bool IsProtectedSystemPath(string fullPath)
    {
        var normalizedRel = Path.GetRelativePath(RootPath, fullPath).Replace('\\', '/');
        return normalizedRel.StartsWith("system/", StringComparison.OrdinalIgnoreCase) ||
               normalizedRel.Equals("system", StringComparison.OrdinalIgnoreCase);
    }

    private static int CountOccurrences(string text, string pattern)
    {
        int count = 0;
        int index = 0;
        while ((index = text.IndexOf(pattern, index, StringComparison.Ordinal)) >= 0)
        {
            count++;
            index += pattern.Length;
        }
        return count;
    }

    public void AppendLine(string relativePath, string line)
    {
        lock (_fsGate)
        {
            var target = ResolveSafePath(relativePath);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.AppendAllText(target, line + Environment.NewLine);
        }
    }

    private bool ContainsReparsePoint(string[] segments)
    {
        var current = RootPath;
        foreach (var segment in segments)
        {
            current = Path.Combine(current, segment);
            if (!Path.Exists(current))
                break;

            var attrs = File.GetAttributes(current);
            if ((attrs & FileAttributes.ReparsePoint) != 0)
                return true;
        }

        return false;
    }
}