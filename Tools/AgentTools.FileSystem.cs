using System.ComponentModel;

namespace Kestrel.Tools;

public sealed partial class AgentTools
{
    [Description("Read a UTF-8 text file from the agent sandbox. For image files (.jpg, .png, etc.), use InspectImage; for PDF files (.pdf), use GetPdfInfo, ReadPdfPages, SearchPdf, or InspectPdfPage.")]
    public string ReadFile([Description("Path relative to the sandbox root without a 'sandbox/' prefix (e.g. 'notes/todo.txt' or 'skills/guide.md').")] string relativePath)
    {
        if (!_fs.IsAllowed(relativePath))
            return $"ERR_PATH_NOT_ALLOWED: {relativePath}";

        return _fs.ReadFile(relativePath);
    }

    [Description("Create or completely overwrite a UTF-8 text file inside the sandbox (creates parent directories automatically). Cannot overwrite protected system/ files; use EditFile for targeted edits to existing files.")]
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

    [Description("List files inside the sandbox or a specific sandbox subdirectory.")]
    public string ListFiles(
        [Description("Directory relative to the sandbox root (e.g. 'captures' or 'skills'), or empty string for the entire sandbox.")] string relativeDir = "")
    {
        if (!string.IsNullOrEmpty(relativeDir) && !_fs.IsAllowed(relativeDir))
            return $"ERR_PATH_NOT_ALLOWED: {relativeDir}";

        return _fs.ListFiles(relativeDir);
    }

    [Description("Delete a file inside the agent sandbox. Protected system/ files cannot be deleted.")]
    public string DeleteFile(
        [Description("Path to the file relative to the sandbox root without a 'sandbox/' prefix.")] string relativePath)
    {
        if (!_fs.IsAllowed(relativePath))
            return $"ERR_PATH_NOT_ALLOWED: {relativePath}";

        return _fs.DeleteFile(relativePath);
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

    [Description("Search UTF-8 text files inside the sandbox for a literal substring, returning matching file paths, 1-based line numbers, and line snippets. Skips binary and PDF files (use SearchPdf for .pdf files).")]
    public string SearchFiles(
        [Description("Literal text substring to search for (not regex).")] string query,
        [Description("Optional file or subdirectory relative to the sandbox root; leave empty to search the entire sandbox.")] string relativePath = "",
        [Description("Set true for case-sensitive matching; false (default) is case-insensitive.")] bool caseSensitive = false,
        [Description("Maximum number of line matches to return (1-100).")] int maxMatches = 25)
    {
        if (!string.IsNullOrEmpty(relativePath) && !_fs.IsAllowed(relativePath))
            return $"ERR_PATH_NOT_ALLOWED: {relativePath}";

        return _fs.SearchFiles(query, relativePath, caseSensitive, maxMatches);
    }
}
