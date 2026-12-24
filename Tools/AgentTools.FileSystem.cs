using System.ComponentModel;

namespace Kestrel.Tools;

public sealed partial class AgentTools
{
    [Description("Read a UTF-8 text file (or a specific line window / tail of a large file) from the agent sandbox. Output is capped at 16,000 chars per call so large logs/archives cannot blow up context—use tailLines to read the end, startLine/maxLines to page through, or AppendFile to add entries without reading the whole file. For images use InspectImage; for PDFs use GetPdfInfo/ReadPdfPages/SearchPdf/InspectPdfPage.")]
    public string ReadFile(
        [Description("Path relative to the sandbox root without a 'sandbox/' prefix (e.g. 'notes/todo.txt' or 'skills/guide.md').")] string relativePath,
        [Description("Optional 1-based starting line number (0 = start from line 1). Ignored when tailLines > 0.")] int startLine = 0,
        [Description("Optional maximum number of lines to return from startLine (0 = as many as fit within the 16,000-char safety cap).")] int maxLines = 0,
        [Description("Optional number of lines to read from the END of the file (e.g. 60 to inspect the latest entries of a large archive/log). Overrides startLine/maxLines when > 0.")] int tailLines = 0)
    {
        if (!_fs.IsAllowed(relativePath))
            return $"ERR_PATH_NOT_ALLOWED: {relativePath}";

        return _fs.ReadFileWindow(relativePath, startLine, maxLines, tailLines);
    }

    [Description("Create or completely overwrite a UTF-8 text file inside the sandbox (creates parent directories automatically). Cannot overwrite protected system/ files; use EditFile for targeted edits or AppendFile to add to the end of logs/archives without reading them first.")]
    public string WriteFile(
        [Description("Path relative to the sandbox root without a 'sandbox/' prefix (e.g. 'skills/arduino.md').")] string relativePath,
        [Description("Full UTF-8 text content to write.")] string content)
    {
        if (!_fs.IsAllowed(relativePath))
            return $"ERR_PATH_NOT_ALLOWED: {relativePath}";

        if (_fs.IsSystemPath(relativePath))
            return $"ERR_PROTECTED_SYSTEM_PATH: {relativePath}";

        return _fs.WriteFile(relativePath, content);
    }

    [Description("Append UTF-8 text to the end of a file inside the sandbox (creates the file and parent directories if missing) WITHOUT reading the file into context. Preferred for growing logs, correspondence archives, and journals. Cannot modify protected system/ files.")]
    public string AppendFile(
        [Description("Path relative to the sandbox root without a 'sandbox/' prefix (e.g. 'correspondence/craig.md' or 'notes/log.md').")] string relativePath,
        [Description("UTF-8 text content to append to the end of the file.")] string content,
        [Description("When true (default), inserts a newline before appending if the existing file does not already end with one.")] bool ensureLeadingNewline = true)
    {
        if (!_fs.IsAllowed(relativePath))
            return $"ERR_PATH_NOT_ALLOWED: {relativePath}";

        if (_fs.IsSystemPath(relativePath))
            return $"ERR_PROTECTED_SYSTEM_PATH: {relativePath}";

        return _fs.AppendFile(relativePath, content, ensureLeadingNewline);
    }

    [Description("List files inside the sandbox or a specific sandbox subdirectory (omits the protected system/ folder). Supports an optional filename wildcard pattern and maxResults cap to avoid blowing up context on large sandboxes.")]
    public string ListFiles(
        [Description("Directory relative to the sandbox root (e.g. 'captures' or 'skills'), or empty string for the entire sandbox.")] string relativeDir = "",
        [Description("Optional filename wildcard filter (e.g. '*.md', '*.pdf', '*report*'). Default '*' matches all files.")] string pattern = "*",
        [Description("Maximum number of file paths to return (1-500, default 200).")] int maxResults = 200)
    {
        if (!string.IsNullOrEmpty(relativeDir) && !_fs.IsAllowed(relativeDir))
            return $"ERR_PATH_NOT_ALLOWED: {relativeDir}";

        return _fs.ListFiles(relativeDir, pattern, maxResults);
    }

    [Description("Delete a file inside the agent sandbox. Protected system/ files cannot be deleted.")]
    public string DeleteFile(
        [Description("Path to the file relative to the sandbox root without a 'sandbox/' prefix.")] string relativePath)
    {
        if (!_fs.IsAllowed(relativePath))
            return $"ERR_PATH_NOT_ALLOWED: {relativePath}";

        return _fs.DeleteFile(relativePath);
    }

    [Description("Inspect metadata for a file or directory inside the sandbox without loading its contents into context (returns size, extension, text/binary classification, line count for text files, SHA-256 hash up to 50 MB, timestamps, and suggested tools; for directories returns direct counts and entry names). Blocks restricted credential files under system/.")]
    public string InspectFile(
        [Description("Path to a file or directory relative to the sandbox root without a 'sandbox/' prefix (e.g. 'correspondence/craig.md', 'inbox_attachments/part.stl', or 'skills').")] string relativePath)
    {
        if (!_fs.IsAllowed(relativePath))
            return $"ERR_PATH_NOT_ALLOWED: {relativePath}";

        return _fs.InspectFile(relativePath);
    }

    [Description("Copy a text or binary file inside the sandbox (creates destination parent directories automatically). Blocks restricted credential files on source and protected system/ paths on destination.")]
    public string CopyFile(
        [Description("Existing source file path relative to the sandbox root without a 'sandbox/' prefix.")] string sourcePath,
        [Description("Destination file path relative to the sandbox root without a 'sandbox/' prefix (must include the filename).")] string destinationPath,
        [Description("Set true to overwrite an existing destination file; false (default) fails if the destination file already exists.")] bool overwrite = false)
    {
        if (!_fs.IsAllowed(sourcePath))
            return $"ERR_PATH_NOT_ALLOWED: {sourcePath}";

        if (!_fs.IsAllowed(destinationPath))
            return $"ERR_PATH_NOT_ALLOWED: {destinationPath}";

        if (_fs.IsRestrictedSecretPath(sourcePath))
            return $"ERR_RESTRICTED_SECRET_FILE: {sourcePath}";

        if (_fs.IsSystemPath(destinationPath))
            return $"ERR_PROTECTED_SYSTEM_PATH: {destinationPath}";

        return _fs.CopyFile(sourcePath, destinationPath, overwrite);
    }

    [Description("Move or rename a file inside the sandbox (creates destination parent directories automatically). Protects system/ paths on both source and destination.")]
    public string MoveFile(
        [Description("Existing source file path relative to the sandbox root without a 'sandbox/' prefix.")] string sourcePath,
        [Description("Destination file path relative to the sandbox root without a 'sandbox/' prefix (must include the filename).")] string destinationPath,
        [Description("Set true to overwrite an existing destination file; false (default) fails if the destination file already exists.")] bool overwrite = false)
    {
        if (!_fs.IsAllowed(sourcePath))
            return $"ERR_PATH_NOT_ALLOWED: {sourcePath}";

        if (!_fs.IsAllowed(destinationPath))
            return $"ERR_PATH_NOT_ALLOWED: {destinationPath}";

        if (_fs.IsSystemPath(sourcePath))
            return $"ERR_PROTECTED_SYSTEM_PATH: {sourcePath}";

        if (_fs.IsSystemPath(destinationPath))
            return $"ERR_PROTECTED_SYSTEM_PATH: {destinationPath}";

        return _fs.MoveFile(sourcePath, destinationPath, overwrite);
    }

    [Description("Create a directory (and any missing parent directories) inside the sandbox. Protected system/ paths cannot be modified.")]
    public string CreateDirectory(
        [Description("Directory path relative to the sandbox root without a 'sandbox/' prefix (e.g. 'archive/2026-12').")] string relativePath)
    {
        if (!_fs.IsAllowed(relativePath))
            return $"ERR_PATH_NOT_ALLOWED: {relativePath}";

        if (_fs.IsSystemPath(relativePath))
            return $"ERR_PROTECTED_SYSTEM_PATH: {relativePath}";

        return _fs.CreateDirectory(relativePath);
    }

    [Description("Move or rename an entire directory (and its contents) inside the sandbox in a single step. Protects system/ paths on both source and destination, and fails safely if the destination directory already exists.")]
    public string MoveDirectory(
        [Description("Existing source directory path relative to the sandbox root without a 'sandbox/' prefix.")] string sourceDir,
        [Description("New destination directory path relative to the sandbox root without a 'sandbox/' prefix.")] string destinationDir)
    {
        if (!_fs.IsAllowed(sourceDir))
            return $"ERR_PATH_NOT_ALLOWED: {sourceDir}";

        if (!_fs.IsAllowed(destinationDir))
            return $"ERR_PATH_NOT_ALLOWED: {destinationDir}";

        if (_fs.IsSystemPath(sourceDir))
            return $"ERR_PROTECTED_SYSTEM_PATH: {sourceDir}";

        if (_fs.IsSystemPath(destinationDir))
            return $"ERR_PROTECTED_SYSTEM_PATH: {destinationDir}";

        return _fs.MoveDirectory(sourceDir, destinationDir);
    }

    [Description("Delete an EMPTY directory inside the sandbox. Fails safely if the directory contains any files or subdirectories. Protected system/ directories cannot be deleted.")]
    public string DeleteDirectory(
        [Description("Directory path relative to the sandbox root without a 'sandbox/' prefix.")] string relativePath)
    {
        if (!_fs.IsAllowed(relativePath))
            return $"ERR_PATH_NOT_ALLOWED: {relativePath}";

        if (_fs.IsSystemPath(relativePath))
            return $"ERR_PROTECTED_SYSTEM_PATH: {relativePath}";

        return _fs.DeleteDirectory(relativePath);
    }

    [Description("Edit an existing text file inside the sandbox by replacing an exact text block (pass empty newText to remove text, or repeat an adjacent anchor line plus new lines to insert text). Protected system/ files cannot be edited.")]
    public string EditFile(
        [Description("Path to the file relative to the sandbox root without a 'sandbox/' prefix.")] string relativePath,
        [Description("Exact existing text block to match.")] string oldText,
        [Description("Replacement text block. Pass empty string to delete oldText.")] string newText,
        [Description("Set true to replace all matches; false (default) requires a single unique match.")] bool replaceAll = false)
    {
        if (!_fs.IsAllowed(relativePath))
            return $"ERR_PATH_NOT_ALLOWED: {relativePath}";

        return _fs.EditFile(relativePath, oldText, newText, replaceAll);
    }

    [Description("Search UTF-8 text files inside the sandbox for a literal substring or regular expression (isRegex=true), returning matching file paths, 1-based line numbers, and line snippets. Skips binary and PDF files (use SearchPdf for .pdf files).")]
    public string SearchFiles(
        [Description("Literal text substring (when isRegex=false) or .NET regular expression pattern (when isRegex=true) to search for.")] string query,
        [Description("Optional file or subdirectory relative to the sandbox root; leave empty to search the entire sandbox.")] string relativePath = "",
        [Description("Set true for case-sensitive matching; false (default) is case-insensitive.")] bool caseSensitive = false,
        [Description("Maximum number of line matches to return (1-100).")] int maxMatches = 25,
        [Description("Set true to interpret query as a regular expression; false (default) performs a literal substring search.")] bool isRegex = false)
    {
        if (!string.IsNullOrEmpty(relativePath) && !_fs.IsAllowed(relativePath))
            return $"ERR_PATH_NOT_ALLOWED: {relativePath}";

        return _fs.SearchFiles(query, relativePath, caseSensitive, maxMatches, isRegex);
    }

    [Description("Compress a sandbox file or subdirectory into a .zip archive inside the sandbox.")]
    public string ZipFiles(
        [Description("File or directory relative to the sandbox root to compress (no 'sandbox/' prefix, or empty string for the sandbox root).")] string sourcePath,
        [Description("Output .zip path relative to the sandbox root (e.g. 'archives/bundle.zip'). Cannot be inside system/.")] string zipRelativePath,
        [Description("Set true to overwrite if zipRelativePath already exists; false (default) fails if it exists.")] bool overwrite = false)
    {
        if (!string.IsNullOrEmpty(sourcePath) && !_fs.IsAllowed(sourcePath))
            return $"ERR_PATH_NOT_ALLOWED: {sourcePath}";

        if (!_fs.IsAllowed(zipRelativePath))
            return $"ERR_PATH_NOT_ALLOWED: {zipRelativePath}";

        if (_fs.IsSystemPath(zipRelativePath))
            return $"ERR_PROTECTED_SYSTEM_PATH: {zipRelativePath}";

        return _fs.ZipFiles(sourcePath, zipRelativePath, overwrite);
    }

    [Description("Extract a .zip archive inside the sandbox safely (enforces sandbox path limits, blocks zip-slip and protected system/ paths).")]
    public string UnzipFile(
        [Description("Path to the .zip file relative to the sandbox root without a 'sandbox/' prefix (e.g. 'inbox/job.zip').")] string zipRelativePath,
        [Description("Optional target subdirectory relative to the sandbox root (e.g. 'jobs/job_01'); leave empty to extract relative to the sandbox root.")] string destinationDir = "",
        [Description("Set true to overwrite existing files; false (default) skips files that already exist.")] bool overwrite = false)
    {
        if (!_fs.IsAllowed(zipRelativePath))
            return $"ERR_PATH_NOT_ALLOWED: {zipRelativePath}";

        if (!string.IsNullOrWhiteSpace(destinationDir) && !_fs.IsAllowed(destinationDir))
            return $"ERR_PATH_NOT_ALLOWED: {destinationDir}";

        if (!string.IsNullOrWhiteSpace(destinationDir) && _fs.IsSystemPath(destinationDir))
            return $"ERR_PROTECTED_SYSTEM_PATH: {destinationDir}";

        return _fs.UnzipFile(zipRelativePath, destinationDir, overwrite);
    }
}
