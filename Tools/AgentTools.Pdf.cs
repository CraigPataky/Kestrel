using System.ComponentModel;
using System.IO;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.AI;
using SkiaSharp;
using UglyToad.PdfPig;
using UglyToad.PdfPig.DocumentLayoutAnalysis.TextExtractor;
using UglyToad.PdfPig.Outline;
using UglyToad.PdfPig.Outline.Destinations;

namespace Kestrel.Tools;

public sealed partial class AgentTools
{
    private static readonly object PdfRenderGate = new();
    private const int MaxPdfPagesPerRead = 5;
    private const int MaxPdfReadChars = 16_000;
    private const int MaxPdfBookmarks = 100;

    [Description("Inspect a PDF file's metadata, total page count, and table of contents / bookmarks. Call this first when opening a manual or datasheet.")]
    public string GetPdfInfo(
        [Description("Path to the .pdf file relative to the sandbox root without a 'sandbox/' prefix (e.g. 'manuals/arduino_uno.pdf').")] string relativePath)
    {
        if (!TryResolvePdfPath(relativePath, out var fullPath, out var error))
            return error;

        using var document = PdfDocument.Open(fullPath);

        var bookmarkList = new List<object>();
        var bookmarksTruncated = false;

        if (document.TryGetBookmarks(out var bookmarks))
        {
            foreach (var root in bookmarks.Roots)
            {
                CollectBookmarks(root, level: 0, bookmarkList, ref bookmarksTruncated);
                if (bookmarksTruncated)
                    break;
            }
        }

        return JsonSerializer.Serialize(new
        {
            file = relativePath.Replace('\\', '/'),
            pageCount = document.NumberOfPages,
            title = NullIfBlank(document.Information.Title),
            author = NullIfBlank(document.Information.Author),
            subject = NullIfBlank(document.Information.Subject),
            bookmarkCount = bookmarkList.Count,
            bookmarksTruncated,
            bookmarks = bookmarkList
        }, new JsonSerializerOptions { WriteIndented = true });
    }

    [Description("Extract reading-order text from a 1-based page range of a PDF file inside the sandbox (max 5 pages per call). Use InspectPdfPage for diagrams, wiring schematics, charts, tables, or scanned pages.")]
    public string ReadPdfPages(
        [Description("Path to the .pdf file relative to the sandbox root without a 'sandbox/' prefix.")] string relativePath,
        [Description("1-based starting page number (default 1).")] int startPage = 1,
        [Description("1-based ending page number inclusive; pass 0 (default) to read only startPage.")] int endPage = 0)
    {
        if (!TryResolvePdfPath(relativePath, out var fullPath, out var error))
            return error;

        using var document = PdfDocument.Open(fullPath);
        int totalPages = document.NumberOfPages;
        if (totalPages == 0)
            return $"ERR_PDF_EMPTY: {relativePath} has 0 pages.";

        if (startPage < 1 || startPage > totalPages)
            return $"ERR_PDF_PAGE_OUT_OF_RANGE: startPage={startPage} must be between 1 and {totalPages}.";

        int requestedEnd = endPage <= 0 ? startPage : endPage;
        if (requestedEnd < startPage)
            return $"ERR_PDF_PAGE_RANGE_INVALID: endPage={requestedEnd} cannot be less than startPage={startPage}.";

        int clampedEnd = Math.Min(totalPages, Math.Min(requestedEnd, startPage + MaxPdfPagesPerRead - 1));
        bool pageRangeClamped = requestedEnd > clampedEnd && requestedEnd <= totalPages;

        var sb = new StringBuilder();
        bool charLimitReached = false;
        int lastReadPage = startPage - 1;

        for (int pageNum = startPage; pageNum <= clampedEnd; pageNum++)
        {
            var page = document.GetPage(pageNum);
            var text = ContentOrderTextExtractor.GetText(page)?.Trim();

            var section = new StringBuilder();
            section.AppendLine($"--- Page {pageNum} of {totalPages} ---");
            if (string.IsNullOrWhiteSpace(text))
            {
                section.AppendLine("[No extractable text on this page — may be scanned or diagram-only; use InspectPdfPage.]");
            }
            else
            {
                section.AppendLine(text);
            }
            section.AppendLine();

            if (sb.Length > 0 && sb.Length + section.Length > MaxPdfReadChars)
            {
                charLimitReached = true;
                break;
            }

            if (section.Length > MaxPdfReadChars)
            {
                sb.Append(section.ToString(0, MaxPdfReadChars));
                sb.AppendLine();
                sb.AppendLine($"[TRUNCATED: Page {pageNum} exceeded {MaxPdfReadChars} chars; use InspectPdfPage or SearchPdf for targeted sections.]");
                lastReadPage = pageNum;
                charLimitReached = true;
                break;
            }

            sb.Append(section);
            lastReadPage = pageNum;
        }

        if (charLimitReached && lastReadPage < clampedEnd)
        {
            sb.AppendLine($"[OUTPUT_TRUNCATED_AT_PAGE {lastReadPage} of {totalPages}: call ReadPdfPages starting at page {lastReadPage + 1} to continue.]");
        }
        else if (pageRangeClamped)
        {
            sb.AppendLine($"[PAGE_BATCH_LIMIT: Returned pages {startPage}-{clampedEnd} of {totalPages} (max {MaxPdfPagesPerRead} pages per call). Call ReadPdfPages starting at page {clampedEnd + 1} to continue.]");
        }

        return sb.ToString().TrimEnd();
    }

    [Description("Search a PDF file's text for a literal substring and return matching 1-based page numbers, line numbers, and snippets.")]
    public string SearchPdf(
        [Description("Path to the .pdf file relative to the sandbox root without a 'sandbox/' prefix.")] string relativePath,
        [Description("Literal text substring to search for (not regex).")] string query,
        [Description("Optional 1-based starting page (default 1).")] int startPage = 1,
        [Description("Optional 1-based ending page inclusive; 0 (default) searches through the last page.")] int endPage = 0,
        [Description("Set true for case-sensitive matching; false (default) is case-insensitive.")] bool caseSensitive = false,
        [Description("Maximum number of line matches to return (1-100).")] int maxMatches = 25)
    {
        if (string.IsNullOrWhiteSpace(query))
            return "ERR_QUERY_EMPTY: Provide non-empty search text.";

        if (!TryResolvePdfPath(relativePath, out var fullPath, out var error))
            return error;

        using var document = PdfDocument.Open(fullPath);
        int totalPages = document.NumberOfPages;
        if (totalPages == 0)
            return $"ERR_PDF_EMPTY: {relativePath} has 0 pages.";

        int fromPage = Math.Clamp(startPage, 1, totalPages);
        int toPage = endPage <= 0 ? totalPages : Math.Clamp(endPage, 1, totalPages);
        if (toPage < fromPage)
            return $"ERR_PDF_PAGE_RANGE_INVALID: endPage={toPage} cannot be less than startPage={fromPage}.";

        int safeLimit = Math.Clamp(maxMatches, 1, 100);
        var comparison = caseSensitive ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        var matches = new List<object>();
        var truncated = false;

        for (int pageNum = fromPage; pageNum <= toPage; pageNum++)
        {
            var page = document.GetPage(pageNum);
            var text = ContentOrderTextExtractor.GetText(page);
            if (string.IsNullOrWhiteSpace(text))
                continue;

            var lines = text.Replace("\r\n", "\n").Split('\n');
            for (int i = 0; i < lines.Length; i++)
            {
                if (!lines[i].Contains(query, comparison))
                    continue;

                var clipped = lines[i].Trim();
                if (clipped.Length > 240)
                    clipped = clipped[..240] + "...";

                matches.Add(new
                {
                    page = pageNum,
                    line = i + 1,
                    text = clipped
                });

                if (matches.Count >= safeLimit)
                {
                    truncated = true;
                    break;
                }
            }

            if (truncated)
                break;
        }

        return JsonSerializer.Serialize(new
        {
            file = relativePath.Replace('\\', '/'),
            query,
            pageCount = totalPages,
            searchedRange = $"{fromPage}-{toPage}",
            matchCount = matches.Count,
            truncated,
            matches
        }, new JsonSerializerOptions { WriteIndented = true });
    }

    [Description("Render a single 1-based page of a PDF file to an image and visually inspect its diagrams, schematics, pinouts, charts, tables, photos, or scanned text.")]
    public string InspectPdfPage(
        [Description("Path to the .pdf file relative to the sandbox root without a 'sandbox/' prefix.")] string relativePath,
        [Description("1-based page number to render and inspect.")] int pageNumber,
        [Description("Specific question or instruction about diagrams, pinouts, tables, figures, or text on this page.")] string question = "Describe everything visible on this page in detail, including any diagrams, schematics, pinout labels, charts, tables, and text.",
        [Description("Render resolution in DPI (72-300, default 150). Increase to 200-300 for small pin labels or dense schematics.")] int dpi = 150,
        CancellationToken cancellationToken = default)
    {
        if (!TryResolvePdfPath(relativePath, out var fullPath, out var error))
            return error;

        int totalPages;
        using (var document = PdfDocument.Open(fullPath))
        {
            totalPages = document.NumberOfPages;
        }

        if (totalPages == 0)
            return $"ERR_PDF_EMPTY: {relativePath} has 0 pages.";

        if (pageNumber < 1 || pageNumber > totalPages)
            return $"ERR_PDF_PAGE_OUT_OF_RANGE: pageNumber={pageNumber} must be between 1 and {totalPages}.";

        var client = _plannerFactory.GetClient();
        if (client is null)
            return "ERR_VISION_CLIENT_UNAVAILABLE";

        int clampedDpi = Math.Clamp(dpi, 72, 300);
        byte[] pngBytes;

        lock (PdfRenderGate)
        {
            using var pdfStream = File.OpenRead(fullPath);
            using var bitmap = PDFtoImage.Conversion.ToImage(
                pdfStream,
                page: pageNumber - 1,
                options: new PDFtoImage.RenderOptions(Dpi: clampedDpi, WithAspectRatio: true));
            using var pngStream = new MemoryStream();
            bitmap.Encode(pngStream, SKEncodedImageFormat.Png, quality: 100);
            pngBytes = pngStream.ToArray();
        }

        if (pngBytes.Length == 0)
            return $"ERR_PDF_RENDER_EMPTY: {relativePath} page {pageNumber}";

        var prompt = string.IsNullOrWhiteSpace(question)
            ? "Describe everything visible on this page in detail, including any diagrams, schematics, pinout labels, charts, tables, and text."
            : question.Trim();

        List<ChatMessage> messages =
        [
            new ChatMessage(
                ChatRole.System,
                "You are a precise technical manual and schematic visual inspector. Describe and transcribe only what is directly visible on this PDF page, including wiring diagrams, pinout labels, command tables, charts, units, and callouts."),
            new ChatMessage(ChatRole.User,
            [
                new TextContent(prompt),
                new DataContent(pngBytes, "image/png")
            ])
        ];

        var response = client.GetResponseAsync(messages, cancellationToken: cancellationToken).GetAwaiter().GetResult();
        _tokens.Record("InspectPdfPage", response.Usage, isMainContext: false);
        var description = response.Text?.Trim();
        return string.IsNullOrWhiteSpace(description)
            ? "ERR_VISION_EMPTY_RESPONSE"
            : $"[Page {pageNumber} of {totalPages} @ {clampedDpi} DPI]\n{description}";
    }

    private bool TryResolvePdfPath(string relativePath, out string fullPath, out string error)
    {
        fullPath = string.Empty;
        error = string.Empty;

        if (!_fs.IsAllowed(relativePath))
        {
            error = $"ERR_PATH_NOT_ALLOWED: {relativePath}";
            return false;
        }

        if (!string.Equals(System.IO.Path.GetExtension(relativePath), ".pdf", StringComparison.OrdinalIgnoreCase))
        {
            error = $"ERR_NOT_A_PDF: {relativePath}";
            return false;
        }

        fullPath = _fs.ResolveSafePath(relativePath);
        if (!File.Exists(fullPath))
        {
            error = $"ERR_FILE_NOT_FOUND: {relativePath}";
            return false;
        }

        return true;
    }

    private static void CollectBookmarks(
        BookmarkNode node,
        int level,
        List<object> output,
        ref bool truncated)
    {
        if (output.Count >= MaxPdfBookmarks)
        {
            truncated = true;
            return;
        }

        int? pageNumber = (node as DocumentBookmarkNode)?.Destination is ExplicitDestination dest
            ? dest.PageNumber
            : null;

        output.Add(new
        {
            title = node.Title?.Trim() ?? string.Empty,
            level,
            pageNumber
        });

        if (node.Children is null)
            return;

        foreach (var child in node.Children)
        {
            CollectBookmarks(child, level + 1, output, ref truncated);
            if (truncated)
                return;
        }
    }

    private static string? NullIfBlank(string? value)
        => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
