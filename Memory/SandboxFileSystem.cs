using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Kestrel.Config;

namespace Kestrel.Memory;

public sealed class SandboxFileSystem
{
    public const string KestrelConfigRelativePath = "system/kestrel.toml";
    public const string LlmCredentialsRelativePath = "system/llmcredentials.toml";
    public const string MailCredentialsRelativePath = "system/mail_credentials.toml";
    public const string McpConfigRelativePath = "system/mcp.json";
    public const string HelpersConfigRelativePath = "system/helpers.toml";
    private const int MaxReadFileChars = 16_000;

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

    public string AppendFile(string relativePath, string content, bool ensureLeadingNewline = true)
    {
        lock (_fsGate)
        {
            var target = ResolveSafePath(relativePath);
            if (IsProtectedSystemPath(target))
                return $"ERR_PROTECTED_SYSTEM_PATH: {relativePath}";

            Directory.CreateDirectory(Path.GetDirectoryName(target)!);

            var payload = content ?? string.Empty;
            if (ensureLeadingNewline &&
                payload.Length > 0 &&
                payload[0] != '\n' &&
                payload[0] != '\r' &&
                File.Exists(target))
            {
                var info = new FileInfo(target);
                if (info.Length > 0)
                {
                    using var fs = new FileStream(target, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                    fs.Seek(-1, SeekOrigin.End);
                    int lastByte = fs.ReadByte();
                    if (lastByte != '\n')
                        payload = "\n" + payload;
                }
            }

            File.AppendAllText(target, payload, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            var finalLen = new FileInfo(target).Length;
            return $"FS_APPENDED: {relativePath} (+{payload.Length} chars, total={finalLen} bytes)";
        }
    }

    public string ReadFile(string relativePath)
    {
        lock (_fsGate)
        {
            var target = ResolveSafePath(relativePath);
            if (IsRestrictedSecretFullPath(target))
                return $"ERR_RESTRICTED_SECRET_FILE: {relativePath} contains credentials and cannot be read by agent tools.";

            return File.ReadAllText(target);
        }
    }

    public string ReadFileWindow(string relativePath, int startLine = 0, int maxLines = 0, int tailLines = 0)
    {
        lock (_fsGate)
        {
            var target = ResolveSafePath(relativePath);
            if (IsRestrictedSecretFullPath(target))
                return $"ERR_RESTRICTED_SECRET_FILE: {relativePath} contains credentials and cannot be read by agent tools.";

            if (!File.Exists(target))
                return $"ERR_FILE_NOT_FOUND: {relativePath}";

            var fullText = File.ReadAllText(target);
            bool explicitWindow = startLine > 0 || maxLines > 0 || tailLines > 0;
            if (!explicitWindow && fullText.Length <= MaxReadFileChars)
                return fullText;

            var normalized = fullText.Replace("\r\n", "\n").Replace('\r', '\n');
            var lines = normalized.Split('\n');
            int totalLines = lines.Length;
            int totalChars = fullText.Length;

            if (totalLines == 0)
                return string.Empty;

            if (tailLines > 0)
            {
                int requested = Math.Min(tailLines, totalLines);
                int minStartIdx = totalLines - requested;
                var picked = new List<string>();
                int usedChars = 0;
                int actualStartIdx = totalLines;
                bool clippedByChars = false;

                for (int i = totalLines - 1; i >= minStartIdx; i--)
                {
                    var line = lines[i];
                    int added = line.Length + (picked.Count > 0 ? 1 : 0);
                    if (usedChars + added > MaxReadFileChars)
                    {
                        if (picked.Count == 0)
                        {
                            // Single line exceeds cap: keep its trailing portion.
                            var tailSlice = line.Length > MaxReadFileChars
                                ? "..." + line[^(MaxReadFileChars - 3)..]
                                : line;
                            picked.Add(tailSlice);
                            actualStartIdx = i;
                        }
                        clippedByChars = true;
                        break;
                    }

                    picked.Add(line);
                    usedChars += added;
                    actualStartIdx = i;
                }

                picked.Reverse();
                var body = string.Join("\n", picked);
                var header = $"[File: {relativePath} | tail lines {actualStartIdx + 1}-{totalLines} of {totalLines} | {totalChars:N0} total chars]";
                if (clippedByChars)
                    return $"{header}\n{body}\n...[CLIPPED tail at {MaxReadFileChars:N0} chars; use ReadFile(..., startLine, maxLines) for older lines or AppendFile(...) to add to the end.]";
                return $"{header}\n{body}";
            }

            int fromIdx = Math.Max(0, (startLine <= 0 ? 1 : startLine) - 1);
            if (fromIdx >= totalLines)
                return $"[File: {relativePath} | requested startLine {startLine} exceeds file length ({totalLines} lines, {totalChars:N0} total chars). Use tailLines to inspect the end.]";

            int maxIdxExclusive = maxLines > 0
                ? Math.Min(totalLines, fromIdx + maxLines)
                : totalLines;

            var sb = new StringBuilder();
            int lastIdxIncluded = fromIdx - 1;
            bool truncatedByChars = false;

            for (int i = fromIdx; i < maxIdxExclusive; i++)
            {
                var line = lines[i];
                int added = line.Length + (sb.Length > 0 ? 1 : 0);
                if (sb.Length + added > MaxReadFileChars)
                {
                    if (sb.Length == 0)
                    {
                        sb.Append(line.AsSpan(0, Math.Min(line.Length, MaxReadFileChars)));
                        lastIdxIncluded = i;
                    }
                    truncatedByChars = true;
                    break;
                }

                if (sb.Length > 0)
                    sb.Append('\n');
                sb.Append(line);
                lastIdxIncluded = i;
            }

            int firstLine1 = fromIdx + 1;
            int lastLine1 = Math.Max(firstLine1, lastIdxIncluded + 1);
            bool moreLinesRemain = lastLine1 < totalLines;

            var rangeHeader = $"[File: {relativePath} | lines {firstLine1}-{lastLine1} of {totalLines} | {totalChars:N0} total chars]";
            if (truncatedByChars || moreLinesRemain)
            {
                var reason = truncatedByChars
                    ? $"TRUNCATED at {MaxReadFileChars:N0} chars"
                    : $"{totalLines - lastLine1} more line(s) follow";
                return $"{rangeHeader}\n{sb}\n...[{reason}. Use ReadFile(\"{relativePath}\", startLine={lastLine1 + 1}, maxLines=150) to continue, ReadFile(\"{relativePath}\", tailLines=60) for recent entries, SearchFiles(...) to locate a section, or AppendFile(...) to add to the end without reading the whole file.]";
            }

            return $"{rangeHeader}\n{sb}";
        }
    }

    public string ListFiles(string relativeDir = "", string pattern = "*", int maxResults = 200)
    {
        var safePattern = string.IsNullOrWhiteSpace(pattern) ? "*" : pattern.Trim();
        if (safePattern.IndexOfAny(['/', '\\', '\0']) >= 0)
            return "ERR_INVALID_PATTERN: Pattern must be a filename wildcard (e.g. '*.pdf' or '*notes*'), without path separators. Use relativeDir to scope by directory.";

        var limit = Math.Clamp(maxResults, 1, 500);

        lock (_fsGate)
        {
            var dir = string.IsNullOrEmpty(relativeDir)
                ? RootPath
                : ResolveSafePath(relativeDir);

            if (IsProtectedSystemPath(dir) || !Directory.Exists(dir))
            {
                return JsonSerializer.Serialize(new
                {
                    matchingCount = 0,
                    truncated = false,
                    files = Array.Empty<string>()
                });
            }

            try
            {
                var allMatching = Directory.GetFiles(dir, safePattern, SearchOption.AllDirectories)
                    .Where(f => !IsProtectedSystemPath(f))
                    .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
                    .Select(f => Path.GetRelativePath(RootPath, f).Replace('\\', '/'))
                    .ToList();

                var truncated = allMatching.Count > limit;
                var sliced = truncated ? allMatching.Take(limit).ToList() : allMatching;

                return JsonSerializer.Serialize(new
                {
                    matchingCount = allMatching.Count,
                    truncated,
                    files = sliced
                });
            }
            catch (ArgumentException ex)
            {
                return $"ERR_INVALID_PATTERN: {ex.Message}";
            }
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

    public string CreateDirectory(string relativePath)
    {
        lock (_fsGate)
        {
            var target = ResolveSafePath(relativePath);
            if (IsProtectedSystemPath(target))
                return $"ERR_PROTECTED_SYSTEM_PATH: {relativePath}";

            if (File.Exists(target))
                return $"ERR_PATH_IS_FILE: A file already exists at '{relativePath}'.";

            var normalized = Path.GetRelativePath(RootPath, target).Replace('\\', '/');
            if (Directory.Exists(target))
                return $"FS_DIR_EXISTS: {normalized}";

            Directory.CreateDirectory(target);
            return $"FS_DIR_CREATED: {normalized}";
        }
    }

    public string DeleteDirectory(string relativePath)
    {
        lock (_fsGate)
        {
            var target = ResolveSafePath(relativePath);
            if (IsProtectedSystemPath(target))
                return $"ERR_PROTECTED_SYSTEM_PATH: {relativePath}";

            if (File.Exists(target))
                return $"ERR_NOT_A_DIRECTORY: '{relativePath}' is a file; use DeleteFile instead.";

            if (!Directory.Exists(target))
                return $"ERR_DIR_NOT_FOUND: {relativePath}";

            if (Directory.EnumerateFileSystemEntries(target).Any())
                return $"ERR_DIR_NOT_EMPTY: Directory '{relativePath}' is not empty. Move or delete its contents first.";

            var normalized = Path.GetRelativePath(RootPath, target).Replace('\\', '/');
            Directory.Delete(target, recursive: false);
            return $"FS_DIR_DELETED: {normalized}";
        }
    }

    public string MoveFile(string sourcePath, string destinationPath, bool overwrite = false)
    {
        lock (_fsGate)
        {
            var srcFull = ResolveSafePath(sourcePath);
            var dstFull = ResolveSafePath(destinationPath);

            if (IsProtectedSystemPath(srcFull))
                return $"ERR_PROTECTED_SYSTEM_PATH: {sourcePath}";

            if (IsProtectedSystemPath(dstFull))
                return $"ERR_PROTECTED_SYSTEM_PATH: {destinationPath}";

            if (Directory.Exists(srcFull))
                return $"ERR_SOURCE_IS_DIRECTORY: '{sourcePath}' is a directory; MoveFile only moves files.";

            if (!File.Exists(srcFull))
                return $"ERR_FILE_NOT_FOUND: {sourcePath}";

            var srcRel = Path.GetRelativePath(RootPath, srcFull).Replace('\\', '/');
            var dstRel = Path.GetRelativePath(RootPath, dstFull).Replace('\\', '/');

            if (string.Equals(srcFull, dstFull, StringComparison.Ordinal))
                return $"FS_MOVED_NOOP: '{srcRel}' is already at that path.";

            bool isCaseOnlyRename = string.Equals(srcFull, dstFull, StringComparison.OrdinalIgnoreCase);

            if (Directory.Exists(dstFull))
                return $"ERR_DESTINATION_IS_DIRECTORY: '{destinationPath}' is an existing directory; specify the full target file path (e.g. '{dstRel}/{Path.GetFileName(srcFull)}').";

            if (!isCaseOnlyRename && File.Exists(dstFull) && !overwrite)
                return $"ERR_FILE_EXISTS: {destinationPath} already exists. Set overwrite=true to replace it.";

            Directory.CreateDirectory(Path.GetDirectoryName(dstFull)!);
            File.Move(srcFull, dstFull, overwrite: overwrite && !isCaseOnlyRename);
            return $"FS_MOVED: {srcRel} -> {dstRel}";
        }
    }

    public string CopyFile(string sourcePath, string destinationPath, bool overwrite = false)
    {
        lock (_fsGate)
        {
            var srcFull = ResolveSafePath(sourcePath);
            var dstFull = ResolveSafePath(destinationPath);

            if (IsRestrictedSecretFullPath(srcFull))
                return $"ERR_RESTRICTED_SECRET_FILE: {sourcePath} contains credentials and cannot be copied by agent tools.";

            if (IsProtectedSystemPath(dstFull))
                return $"ERR_PROTECTED_SYSTEM_PATH: {destinationPath}";

            if (Directory.Exists(srcFull))
                return $"ERR_SOURCE_IS_DIRECTORY: '{sourcePath}' is a directory; CopyFile only copies files.";

            if (!File.Exists(srcFull))
                return $"ERR_FILE_NOT_FOUND: {sourcePath}";

            var srcRel = Path.GetRelativePath(RootPath, srcFull).Replace('\\', '/');
            var dstRel = Path.GetRelativePath(RootPath, dstFull).Replace('\\', '/');

            if (string.Equals(srcFull, dstFull, StringComparison.OrdinalIgnoreCase))
                return $"ERR_SAME_PATH: Source and destination refer to the same file '{srcRel}'.";

            if (Directory.Exists(dstFull))
                return $"ERR_DESTINATION_IS_DIRECTORY: '{destinationPath}' is an existing directory; specify the full target file path (e.g. '{dstRel}/{Path.GetFileName(srcFull)}').";

            if (File.Exists(dstFull) && !overwrite)
                return $"ERR_FILE_EXISTS: {destinationPath} already exists. Set overwrite=true to replace it.";

            Directory.CreateDirectory(Path.GetDirectoryName(dstFull)!);
            File.Copy(srcFull, dstFull, overwrite);
            var bytes = new FileInfo(dstFull).Length;
            return $"FS_COPIED: {srcRel} -> {dstRel} ({bytes} bytes)";
        }
    }

    public string MoveDirectory(string sourceDir, string destinationDir)
    {
        lock (_fsGate)
        {
            var srcFull = ResolveSafePath(sourceDir);
            var dstFull = ResolveSafePath(destinationDir);

            if (IsProtectedSystemPath(srcFull))
                return $"ERR_PROTECTED_SYSTEM_PATH: {sourceDir}";

            if (IsProtectedSystemPath(dstFull))
                return $"ERR_PROTECTED_SYSTEM_PATH: {destinationDir}";

            if (File.Exists(srcFull))
                return $"ERR_SOURCE_IS_FILE: '{sourceDir}' is a file; use MoveFile instead.";

            if (!Directory.Exists(srcFull))
                return $"ERR_DIR_NOT_FOUND: {sourceDir}";

            var srcRel = Path.GetRelativePath(RootPath, srcFull).Replace('\\', '/');
            var dstRel = Path.GetRelativePath(RootPath, dstFull).Replace('\\', '/');

            if (string.Equals(srcFull, dstFull, StringComparison.Ordinal))
                return $"FS_DIR_MOVED_NOOP: '{srcRel}' is already at that path.";

            var srcPrefix = Path.EndsInDirectorySeparator(srcFull)
                ? srcFull
                : srcFull + Path.DirectorySeparatorChar;
            if (dstFull.StartsWith(srcPrefix, StringComparison.OrdinalIgnoreCase))
                return $"ERR_CANNOT_MOVE_INTO_SELF: Cannot move '{srcRel}' into its own subdirectory '{dstRel}'.";

            if (File.Exists(dstFull))
                return $"ERR_DESTINATION_IS_FILE: A file already exists at '{destinationDir}'.";

            bool isCaseOnlyRename = string.Equals(srcFull, dstFull, StringComparison.OrdinalIgnoreCase);
            if (!isCaseOnlyRename && Directory.Exists(dstFull))
                return $"ERR_DIR_EXISTS: Destination directory '{destinationDir}' already exists.";

            var dstParent = Path.GetDirectoryName(dstFull)!;
            Directory.CreateDirectory(dstParent);

            if (isCaseOnlyRename)
            {
                var tempPath = Path.Combine(dstParent, $".kestrel_ren_{Guid.NewGuid():N}");
                Directory.Move(srcFull, tempPath);
                Directory.Move(tempPath, dstFull);
            }
            else
            {
                Directory.Move(srcFull, dstFull);
            }

            return $"FS_DIR_MOVED: {srcRel} -> {dstRel}";
        }
    }

    public string InspectFile(string relativePath)
    {
        const long maxLineCountBytes = 10L * 1024 * 1024;
        const int maxListedDirEntries = 50;

        lock (_fsGate)
        {
            var target = ResolveSafePath(relativePath);
            if (IsRestrictedSecretFullPath(target))
                return $"ERR_RESTRICTED_SECRET_FILE: {relativePath} contains credentials and cannot be inspected by agent tools.";

            var normalized = Path.GetRelativePath(RootPath, target).Replace('\\', '/');
            bool isProtectedSystem = IsProtectedSystemPath(target);

            if (Directory.Exists(target))
            {
                var dirInfo = new DirectoryInfo(target);
                var subDirs = Directory.GetDirectories(target)
                    .OrderBy(d => d, StringComparer.OrdinalIgnoreCase)
                    .ToList();
                var files = Directory.GetFiles(target)
                    .Where(f => !IsRestrictedSecretFullPath(f))
                    .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
                    .ToList();

                var entries = new List<string>();
                foreach (var d in subDirs)
                {
                    if (entries.Count >= maxListedDirEntries) break;
                    entries.Add(Path.GetFileName(d) + "/");
                }
                foreach (var f in files)
                {
                    if (entries.Count >= maxListedDirEntries) break;
                    entries.Add(Path.GetFileName(f));
                }

                int totalDirectEntries = subDirs.Count + files.Count;
                return JsonSerializer.Serialize(new
                {
                    exists = true,
                    kind = "directory",
                    path = normalized,
                    name = dirInfo.Name,
                    directSubdirectoryCount = subDirs.Count,
                    directFileCount = files.Count,
                    isEmpty = totalDirectEntries == 0,
                    truncatedEntries = totalDirectEntries > maxListedDirEntries,
                    directEntries = entries,
                    createdUtc = dirInfo.CreationTimeUtc.ToString("O"),
                    modifiedUtc = dirInfo.LastWriteTimeUtc.ToString("O"),
                    isProtectedSystemPath = isProtectedSystem
                }, new JsonSerializerOptions { WriteIndented = true });
            }

            if (!File.Exists(target))
                return $"ERR_PATH_NOT_FOUND: {relativePath}";

            const long maxHashBytes = 50L * 1024 * 1024;
            var info = new FileInfo(target);
            var ext = info.Extension.ToLowerInvariant();
            var (contentKind, category, suggestedTools) = ClassifyFile(target, ext, info.Length);

            int? lineCount = null;
            if (contentKind is "text" or "empty" && info.Length <= maxLineCountBytes)
            {
                lineCount = CountTextLines(target, info.Length);
            }

            string? sha256 = info.Length <= maxHashBytes ? ComputeSha256Hex(target) : null;

            return JsonSerializer.Serialize(new
            {
                exists = true,
                kind = "file",
                path = normalized,
                name = info.Name,
                extension = ext,
                sizeBytes = info.Length,
                sizeFormatted = FormatByteSize(info.Length),
                contentKind,
                category,
                lineCount,
                sha256,
                createdUtc = info.CreationTimeUtc.ToString("O"),
                modifiedUtc = info.LastWriteTimeUtc.ToString("O"),
                isReadOnly = info.IsReadOnly,
                isProtectedSystemPath = isProtectedSystem,
                suggestedTools
            }, new JsonSerializerOptions { WriteIndented = true });
        }
    }

    private static (string ContentKind, string Category, string[] SuggestedTools) ClassifyFile(
        string fullPath,
        string ext,
        long length)
    {
        if (ext is ".jpg" or ".jpeg" or ".png" or ".webp" or ".gif" or ".bmp" or ".ico")
            return ("binary", "image", ["InspectImage", "EditImage"]);

        if (ext == ".pdf")
            return ("binary", "pdf", ["GetPdfInfo", "SearchPdf", "ReadPdfPages", "InspectPdfPage"]);

        if (ext == ".zip")
            return ("binary", "zip_archive", ["UnzipFile"]);

        if (ext is ".gz" or ".7z" or ".tar" or ".rar")
            return ("binary", "archive", []);

        if (ext is ".stl" or ".obj" or ".step" or ".stp")
            return (IsLikelyTextFile(fullPath, length) ? "text" : "binary", "cad_mesh", ["ReadFile"]);

        if (length == 0)
            return ("empty", "text", ["WriteFile", "AppendFile"]);

        if (BinaryExtensions.Contains(ext) || !IsLikelyTextFile(fullPath, length))
            return ("binary", "binary", []);

        var tools = ext is ".html" or ".htm" or ".md"
            ? new[] { "ReadFile", "AppendFile", "EditFile", "SearchFiles", "RenderDocument" }
            : new[] { "ReadFile", "AppendFile", "EditFile", "SearchFiles" };

        return ("text", "text", tools);
    }

    private static bool IsLikelyTextFile(string fullPath, long length)
    {
        if (length == 0)
            return true;

        Span<byte> header = stackalloc byte[512];
        using var fs = File.OpenRead(fullPath);
        int read = fs.Read(header);
        for (int i = 0; i < read; i++)
        {
            if (header[i] == 0)
                return false;
        }
        return true;
    }

    private static int CountTextLines(string fullPath, long length)
    {
        if (length == 0)
            return 0;

        int lines = 1;
        var buffer = new byte[64 * 1024];
        using var fs = File.OpenRead(fullPath);
        int read;
        while ((read = fs.Read(buffer, 0, buffer.Length)) > 0)
        {
            for (int i = 0; i < read; i++)
            {
                if (buffer[i] == (byte)'\n')
                    lines++;
            }
        }
        return lines;
    }

    private static string FormatByteSize(long bytes)
    {
        string[] units = ["B", "KB", "MB", "GB"];
        double value = bytes;
        int unitIdx = 0;
        while (value >= 1024.0 && unitIdx < units.Length - 1)
        {
            value /= 1024.0;
            unitIdx++;
        }
        return unitIdx == 0 ? $"{bytes} B" : $"{value:0.##} {units[unitIdx]}";
    }

    private static string ComputeSha256Hex(string fullPath)
    {
        using var fs = File.OpenRead(fullPath);
        var hash = SHA256.HashData(fs);
        return Convert.ToHexString(hash).ToLowerInvariant();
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

    public string SearchFiles(string query, string relativePath = "", bool caseSensitive = false, int maxMatches = 25, bool isRegex = false)
    {
        if (string.IsNullOrWhiteSpace(query))
            return "ERR_QUERY_EMPTY: Provide non-empty search text.";

        var safeLimit = Math.Clamp(maxMatches, 1, 100);
        var comparison = caseSensitive ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        Regex? regex = null;
        if (isRegex)
        {
            var regexOptions = RegexOptions.CultureInvariant | (caseSensitive ? RegexOptions.None : RegexOptions.IgnoreCase);
            try
            {
                regex = new Regex(query, regexOptions, TimeSpan.FromMilliseconds(250));
            }
            catch (ArgumentException ex)
            {
                return $"ERR_INVALID_REGEX: {ex.Message}";
            }
        }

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
                if (IsRestrictedSecretFullPath(target))
                    return $"ERR_RESTRICTED_SECRET_FILE: {relativePath} contains credentials and cannot be searched by agent tools.";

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
                if (IsRestrictedSecretFullPath(file) || !IsSearchableTextFile(file))
                    continue;

                var relFile = Path.GetRelativePath(RootPath, file).Replace('\\', '/');
                int lineNumber = 0;

                foreach (var line in File.ReadLines(file))
                {
                    lineNumber++;
                    bool isMatch;
                    if (regex is not null)
                    {
                        try
                        {
                            isMatch = regex.IsMatch(line);
                        }
                        catch (RegexMatchTimeoutException)
                        {
                            return $"ERR_REGEX_TIMEOUT: Regex evaluation timed out on '{relFile}' line {lineNumber}. Simplify the pattern or set isRegex=false.";
                        }
                    }
                    else
                    {
                        isMatch = line.Contains(query, comparison);
                    }

                    if (isMatch)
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
            isRegex,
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

    public bool IsRestrictedSecretPath(string? relativePath)
    {
        if (!IsAllowed(relativePath))
            return false;

        return IsRestrictedSecretFullPath(ResolveSafePath(relativePath!));
    }

    private bool IsProtectedSystemPath(string fullPath)
    {
        var normalizedRel = Path.GetRelativePath(RootPath, fullPath).Replace('\\', '/');
        return normalizedRel.StartsWith("system/", StringComparison.OrdinalIgnoreCase) ||
               normalizedRel.Equals("system", StringComparison.OrdinalIgnoreCase);
    }

    private bool IsRestrictedSecretFullPath(string fullPath)
    {
        var normalizedRel = Path.GetRelativePath(RootPath, fullPath).Replace('\\', '/');
        return normalizedRel.Equals(KestrelConfigRelativePath, StringComparison.OrdinalIgnoreCase) ||
               normalizedRel.Equals(LlmCredentialsRelativePath, StringComparison.OrdinalIgnoreCase) ||
               normalizedRel.Equals(MailCredentialsRelativePath, StringComparison.OrdinalIgnoreCase) ||
               normalizedRel.Equals(McpConfigRelativePath, StringComparison.OrdinalIgnoreCase) ||
               normalizedRel.Equals(HelpersConfigRelativePath, StringComparison.OrdinalIgnoreCase);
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

    public string ZipFiles(string sourcePath, string zipRelativePath, bool overwrite = false)
    {
        const int maxEntries = 500;
        const long maxTotalBytes = 100L * 1024 * 1024;

        if (!IsAllowed(zipRelativePath))
            return $"ERR_PATH_NOT_ALLOWED: {zipRelativePath}";

        if (!string.Equals(Path.GetExtension(zipRelativePath), ".zip", StringComparison.OrdinalIgnoreCase))
            return $"ERR_NOT_A_ZIP: Target path '{zipRelativePath}' must end with '.zip'.";

        if (!string.IsNullOrEmpty(sourcePath) && !IsAllowed(sourcePath))
            return $"ERR_PATH_NOT_ALLOWED: {sourcePath}";

        lock (_fsGate)
        {
            var targetZip = ResolveSafePath(zipRelativePath);
            if (IsProtectedSystemPath(targetZip))
                return $"ERR_PROTECTED_SYSTEM_PATH: {zipRelativePath}";

            if (File.Exists(targetZip) && !overwrite)
                return $"ERR_FILE_EXISTS: {zipRelativePath} already exists. Set overwrite=true to replace it.";

            if (!string.IsNullOrEmpty(sourcePath) && IsRestrictedSecretPath(sourcePath))
                return $"ERR_RESTRICTED_SECRET_FILE: {sourcePath} contains credentials and cannot be archived.";

            var sourceFull = string.IsNullOrEmpty(sourcePath)
                ? RootPath
                : ResolveSafePath(sourcePath);

            List<(string FullPath, string EntryName)> items = [];

            if (File.Exists(sourceFull))
            {
                if (IsRestrictedSecretFullPath(sourceFull))
                    return $"ERR_RESTRICTED_SECRET_FILE: {sourcePath} contains credentials and cannot be archived.";

                items.Add((sourceFull, Path.GetFileName(sourceFull)));
            }
            else if (Directory.Exists(sourceFull))
            {
                foreach (var file in Directory.GetFiles(sourceFull, "*", SearchOption.AllDirectories)
                             .OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
                {
                    if (string.Equals(file, targetZip, StringComparison.OrdinalIgnoreCase))
                        continue;

                    if (IsRestrictedSecretFullPath(file))
                        continue;

                    if (file.EndsWith(".kestrel_tmp", StringComparison.OrdinalIgnoreCase))
                        continue;

                    if ((File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0)
                        continue;

                    var entryName = Path.GetRelativePath(sourceFull, file).Replace('\\', '/');
                    items.Add((file, entryName));
                }
            }
            else
            {
                return $"ERR_PATH_NOT_FOUND: {sourcePath}";
            }

            if (items.Count == 0)
                return $"ERR_ZIP_EMPTY_SOURCE: No files found to compress under '{sourcePath}'.";

            if (items.Count > maxEntries)
                return $"ERR_ZIP_TOO_MANY_ENTRIES: {items.Count} files exceeds limit of {maxEntries}.";

            long rawTotal = 0;
            foreach (var (fullPath, _) in items)
            {
                rawTotal += new FileInfo(fullPath).Length;
                if (rawTotal > maxTotalBytes)
                    return $"ERR_ZIP_TOO_LARGE: Source files exceed {maxTotalBytes} byte uncompressed limit.";
            }

            Directory.CreateDirectory(Path.GetDirectoryName(targetZip)!);
            var tempZip = targetZip + ".kestrel_tmp";

            try
            {
                using (var archive = ZipFile.Open(tempZip, ZipArchiveMode.Create))
                {
                    foreach (var (fullPath, entryName) in items)
                    {
                        archive.CreateEntryFromFile(fullPath, entryName, CompressionLevel.Optimal);
                    }
                }

                File.Move(tempZip, targetZip, overwrite: true);
            }
            catch (Exception ex)
            {
                TryDeleteFileQuietly(tempZip);
                return $"ERR_ZIP_FAILED: {ex.Message}";
            }

            var compressedBytes = new FileInfo(targetZip).Length;
            return JsonSerializer.Serialize(new
            {
                sourcePath = string.IsNullOrEmpty(sourcePath) ? "(sandbox root)" : sourcePath.Replace('\\', '/'),
                zipFile = zipRelativePath.Replace('\\', '/'),
                entryCount = items.Count,
                uncompressedBytes = rawTotal,
                compressedBytes
            }, new JsonSerializerOptions { WriteIndented = true });
        }
    }

    public string UnzipFile(string zipRelativePath, string destinationDir = "", bool overwrite = false)
    {
        const int maxEntries = 500;
        const long maxSingleEntryBytes = 50L * 1024 * 1024;
        const long maxTotalBytes = 100L * 1024 * 1024;
        const int maxReportedFiles = 50;

        if (!IsAllowed(zipRelativePath))
            return $"ERR_PATH_NOT_ALLOWED: {zipRelativePath}";

        if (!string.IsNullOrWhiteSpace(destinationDir) && !IsAllowed(destinationDir))
            return $"ERR_PATH_NOT_ALLOWED: {destinationDir}";

        lock (_fsGate)
        {
            var fullZip = ResolveSafePath(zipRelativePath);
            if (!File.Exists(fullZip))
                return $"ERR_FILE_NOT_FOUND: {zipRelativePath}";

            var trimmedDest = destinationDir.Trim().TrimEnd('/', '\\');
            if (!string.IsNullOrEmpty(trimmedDest) && IsProtectedSystemPath(ResolveSafePath(trimmedDest)))
                return $"ERR_PROTECTED_SYSTEM_PATH: Cannot extract into '{destinationDir}'.";

            using var archive = ZipFile.OpenRead(fullZip);
            if (archive.Entries.Count > maxEntries)
                return $"ERR_ZIP_TOO_MANY_ENTRIES: Archive contains {archive.Entries.Count} entries (limit {maxEntries}).";

            long declaredTotal = 0;
            var plannedEntries = new List<(ZipArchiveEntry Entry, string RelOut, string FullOut)>();

            foreach (var entry in archive.Entries)
            {
                var normalizedEntry = entry.FullName;
                bool isDirectoryEntry = string.IsNullOrEmpty(entry.Name) &&
                                        (entry.FullName.EndsWith('/') || entry.FullName.EndsWith('\\'));

                var relOut = string.IsNullOrEmpty(trimmedDest)
                    ? normalizedEntry.TrimEnd('/', '\\')
                    : string.IsNullOrEmpty(normalizedEntry)
                        ? trimmedDest
                        : $"{trimmedDest}/{normalizedEntry.TrimEnd('/', '\\')}";

                if (string.IsNullOrEmpty(relOut) || !IsAllowed(relOut))
                    return $"ERR_ZIP_ENTRY_NOT_ALLOWED: Archive entry '{entry.FullName}' resolves to a disallowed path.";

                var fullOut = ResolveSafePath(relOut);
                if (IsProtectedSystemPath(fullOut))
                    return $"ERR_ZIP_SYSTEM_PATH_BLOCKED: Archive entry '{entry.FullName}' targets protected system/ directory.";

                if (isDirectoryEntry)
                    continue;

                if (entry.Length > maxSingleEntryBytes)
                    return $"ERR_ZIP_ENTRY_TOO_LARGE: Entry '{entry.FullName}' ({entry.Length} bytes) exceeds single-file limit.";

                declaredTotal += entry.Length;
                if (declaredTotal > maxTotalBytes)
                    return $"ERR_ZIP_TOO_LARGE: Uncompressed archive size exceeds {maxTotalBytes} byte limit.";

                plannedEntries.Add((entry, relOut.Replace('\\', '/'), fullOut));
            }

            long actualTotalBytes = 0;
            int extractedCount = 0;
            int skippedCount = 0;
            var extractedFiles = new List<string>();
            var buffer = new byte[64 * 1024];

            foreach (var (entry, relOut, fullOut) in plannedEntries)
            {
                if (File.Exists(fullOut) && !overwrite)
                {
                    skippedCount++;
                    continue;
                }

                Directory.CreateDirectory(Path.GetDirectoryName(fullOut)!);
                var tempOut = fullOut + ".kestrel_tmp";
                long entryBytes = 0;

                try
                {
                    using (var inStream = entry.Open())
                    using (var outStream = File.Create(tempOut))
                    {
                        int read;
                        while ((read = inStream.Read(buffer, 0, buffer.Length)) > 0)
                        {
                            entryBytes += read;
                            actualTotalBytes += read;

                            if (entryBytes > maxSingleEntryBytes || actualTotalBytes > maxTotalBytes)
                                throw new InvalidOperationException("Uncompressed size exceeded safety limit during extraction.");

                            outStream.Write(buffer, 0, read);
                        }
                    }

                    File.Move(tempOut, fullOut, overwrite: true);
                }
                catch (Exception ex)
                {
                    TryDeleteFileQuietly(tempOut);
                    return $"ERR_UNZIP_FAILED: Failed extracting '{entry.FullName}': {ex.Message}";
                }

                extractedCount++;
                if (extractedFiles.Count < maxReportedFiles)
                    extractedFiles.Add(relOut);
            }

            return JsonSerializer.Serialize(new
            {
                zipFile = zipRelativePath.Replace('\\', '/'),
                destinationDir = string.IsNullOrEmpty(trimmedDest) ? "(sandbox root)" : trimmedDest.Replace('\\', '/'),
                extractedCount,
                skippedCount,
                totalBytes = actualTotalBytes,
                truncatedList = extractedCount > maxReportedFiles,
                files = extractedFiles
            }, new JsonSerializerOptions { WriteIndented = true });
        }
    }

    private static void TryDeleteFileQuietly(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch
        {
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
