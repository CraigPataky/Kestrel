using System.IO;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Windows.Threading;
using Kestrel.Memory;
using Markdig;
using Microsoft.Web.WebView2.Core;
using UglyToad.PdfPig;
using WpfWebView2 = Microsoft.Web.WebView2.Wpf.WebView2;

namespace Kestrel.Documents;

/// <summary>
/// Converts sandbox Markdown (.md) files to styled HTML and exports HTML/Markdown
/// documents to PDF using an isolated, script-disabled off-screen WebView2 instance.
/// </summary>
public sealed class DocumentRenderService : IDisposable
{
    private const string RenderHost = "kestrel.render";
    private const string VirtualDocumentName = "__kestrel_doc__.html";
    private const long MaxSourceBytes = 2L * 1024 * 1024;
    private const long MaxInlineAssetBytes = 25L * 1024 * 1024;
    private static readonly TimeSpan PdfRenderTimeout = TimeSpan.FromSeconds(30);

    private static readonly HashSet<string> MarkdownExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".md", ".markdown"
    };

    private static readonly HashSet<string> HtmlExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".html", ".htm"
    };

    private static readonly HashSet<string> AllowedAssetExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".gif", ".webp", ".bmp", ".svg", ".ico", ".css"
    };

    private static readonly MarkdownPipeline Pipeline = new MarkdownPipelineBuilder()
        .UseAdvancedExtensions()
        .Build();

    private readonly SandboxFileSystem _fs;
    private readonly SemaphoreSlim _renderGate = new(1, 1);
    private readonly object _attachLock = new();

    private Dispatcher? _dispatcher;
    private WpfWebView2? _printView;
    private CoreWebView2Environment? _environment;
    private byte[]? _activeHtmlBytes;
    private string _activeSourceDir = string.Empty;
    private long _renderSequence;
    private bool _disposed;

    public DocumentRenderService(SandboxFileSystem fs)
    {
        _fs = fs;
    }

    public void AttachWebView(Dispatcher dispatcher, WpfWebView2 printView, CoreWebView2Environment environment)
    {
        ArgumentNullException.ThrowIfNull(dispatcher);
        ArgumentNullException.ThrowIfNull(printView);
        ArgumentNullException.ThrowIfNull(environment);

        if (printView.CoreWebView2 is null)
            throw new InvalidOperationException("PrintView CoreWebView2 must be initialized before attaching.");

        lock (_attachLock)
        {
            if (_disposed)
                return;

            _dispatcher = dispatcher;
            _printView = printView;
            _environment = environment;

            var core = printView.CoreWebView2;
            core.Settings.IsScriptEnabled = false;
            core.Settings.AreDefaultScriptDialogsEnabled = false;
            core.Settings.AreDevToolsEnabled = false;
            core.Settings.IsStatusBarEnabled = false;
            core.Settings.AreDefaultContextMenusEnabled = false;

            core.AddWebResourceRequestedFilter($"https://{RenderHost}/*", CoreWebView2WebResourceContext.All);
            core.WebResourceRequested += OnWebResourceRequested;
        }
    }

    public void DetachWebView()
    {
        lock (_attachLock)
        {
            if (_printView?.CoreWebView2 is not null)
            {
                _printView.CoreWebView2.WebResourceRequested -= OnWebResourceRequested;
            }

            _printView = null;
            _dispatcher = null;
            _environment = null;
            _activeHtmlBytes = null;
            _activeSourceDir = string.Empty;
        }
    }

    public string RenderDocument(
        string sourcePath,
        string outputPath,
        string title = "",
        string theme = "light",
        bool landscape = false,
        bool overwrite = true,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(sourcePath))
            return "ERR_SOURCE_PATH_EMPTY: Provide a sandbox-relative .md or .html sourcePath.";

        if (string.IsNullOrWhiteSpace(outputPath))
            return "ERR_OUTPUT_PATH_EMPTY: Provide a sandbox-relative .pdf or .html outputPath.";

        if (!_fs.IsAllowed(sourcePath))
            return $"ERR_PATH_NOT_ALLOWED: {sourcePath}";

        if (_fs.IsRestrictedSecretPath(sourcePath))
            return $"ERR_RESTRICTED_SECRET_FILE: {sourcePath} cannot be rendered.";

        if (!_fs.IsAllowed(outputPath))
            return $"ERR_PATH_NOT_ALLOWED: {outputPath}";

        if (_fs.IsSystemPath(outputPath))
            return $"ERR_PROTECTED_SYSTEM_PATH: {outputPath}";

        var srcExt = Path.GetExtension(sourcePath.Trim());
        var dstExt = Path.GetExtension(outputPath.Trim());

        var isSourceMarkdown = MarkdownExtensions.Contains(srcExt);
        var isSourceHtml = HtmlExtensions.Contains(srcExt);
        if (!isSourceMarkdown && !isSourceHtml)
            return $"ERR_UNSUPPORTED_SOURCE_TYPE: '{sourcePath}' must end with .md, .markdown, .html, or .htm.";

        var isOutputHtml = HtmlExtensions.Contains(dstExt);
        var isOutputPdf = string.Equals(dstExt, ".pdf", StringComparison.OrdinalIgnoreCase);
        if (!isOutputHtml && !isOutputPdf)
            return $"ERR_UNSUPPORTED_OUTPUT_TYPE: '{outputPath}' must end with .pdf, .html, or .htm.";

        if (isSourceHtml && isOutputHtml)
            return "ERR_RENDER_NOOP: Source is already HTML; render it to a '.pdf' outputPath instead.";

        var fullSource = _fs.ResolveSafePath(sourcePath);
        if (!File.Exists(fullSource))
            return $"ERR_FILE_NOT_FOUND: {sourcePath}";

        var srcInfo = new FileInfo(fullSource);
        if (srcInfo.Length > MaxSourceBytes)
            return $"ERR_SOURCE_TOO_LARGE: {sourcePath} exceeds {MaxSourceBytes / (1024 * 1024)} MB limit.";

        var srcBytes = File.ReadAllBytes(fullSource);
        if (ContainsNullBytes(srcBytes))
            return $"ERR_SOURCE_BINARY: {sourcePath} appears to be binary.";

        var fullOutput = _fs.ResolveSafePath(outputPath);
        if (string.Equals(fullSource, fullOutput, StringComparison.OrdinalIgnoreCase))
            return "ERR_OUTPUT_SAME_AS_SOURCE: outputPath must be different from sourcePath.";

        if (File.Exists(fullOutput) && !overwrite)
            return $"ERR_FILE_EXISTS: {outputPath} already exists. Set overwrite=true to replace it.";

        var normalizedTheme = NormalizeTheme(theme);
        var sourceText = Encoding.UTF8.GetString(srcBytes);
        var resolvedTitle = ResolveTitle(title, sourcePath, sourceText, isSourceMarkdown);

        string htmlContent = isSourceMarkdown
            ? BuildStyledHtmlFromMarkdown(sourceText, resolvedTitle, normalizedTheme)
            : sourceText;

        var normalizedOutputRel = outputPath.Trim().Replace('\\', '/');
        var normalizedSourceRel = sourcePath.Trim().Replace('\\', '/');

        if (isOutputHtml)
        {
            WriteAtomically(fullOutput, Encoding.UTF8.GetBytes(htmlContent));
            return JsonSerializer.Serialize(new
            {
                sourcePath = normalizedSourceRel,
                outputPath = normalizedOutputRel,
                format = "html",
                theme = normalizedTheme,
                bytesWritten = new FileInfo(fullOutput).Length
            }, new JsonSerializerOptions { WriteIndented = true });
        }

        var sourceDir = Path.GetDirectoryName(normalizedSourceRel)?.Replace('\\', '/') ?? string.Empty;
        return ExportPdf(normalizedSourceRel, normalizedOutputRel, sourceDir, fullOutput, htmlContent, normalizedTheme, landscape, cancellationToken);
    }

    private string ExportPdf(
        string normalizedSourceRel,
        string normalizedOutputRel,
        string sourceDir,
        string fullOutput,
        string htmlContent,
        string normalizedTheme,
        bool landscape,
        CancellationToken cancellationToken)
    {
        bool gateAcquired = false;
        try
        {
            _renderGate.Wait(cancellationToken);
            gateAcquired = true;

            Dispatcher? dispatcher;
            WpfWebView2? printView;
            CoreWebView2Environment? env;

            lock (_attachLock)
            {
                if (_disposed)
                    return "ERR_PDF_RENDERER_DISPOSED";

                dispatcher = _dispatcher;
                printView = _printView;
                env = _environment;
            }

            if (dispatcher is null || printView is null || env is null)
                return "ERR_PDF_RENDERER_NOT_READY: Off-screen WebView2 PDF renderer is not initialized yet.";

            if (dispatcher.CheckAccess())
                return "ERR_PDF_RENDER_UI_THREAD_REENTRANCY: RenderDocument must run from a background thread.";

            var dir = Path.GetDirectoryName(fullOutput);
            if (!string.IsNullOrWhiteSpace(dir))
                Directory.CreateDirectory(dir);

            var tempPdf = fullOutput + ".kestrel_tmp.pdf";

            try
            {
                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeoutCts.CancelAfter(PdfRenderTimeout);

                var renderTask = dispatcher.InvokeAsync(() =>
                    RenderHtmlOnUiThreadAsync(printView, env, sourceDir, htmlContent, tempPdf, landscape, timeoutCts.Token)).Task.Unwrap();

                renderTask.GetAwaiter().GetResult();

                if (!File.Exists(tempPdf) || new FileInfo(tempPdf).Length == 0)
                    return $"ERR_PDF_RENDER_EMPTY: WebView2 produced no PDF bytes for '{normalizedSourceRel}'.";

                File.Move(tempPdf, fullOutput, overwrite: true);

                int? pageCount = null;
                try
                {
                    using var pdfDoc = PdfDocument.Open(fullOutput);
                    pageCount = pdfDoc.NumberOfPages;
                }
                catch
                {
                }

                return JsonSerializer.Serialize(new
                {
                    sourcePath = normalizedSourceRel,
                    outputPath = normalizedOutputRel,
                    format = "pdf",
                    theme = normalizedTheme,
                    landscape,
                    bytesWritten = new FileInfo(fullOutput).Length,
                    pdfPages = pageCount
                }, new JsonSerializerOptions { WriteIndented = true });
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                TryDeleteQuietly(tempPdf);
                throw;
            }
            catch (OperationCanceledException)
            {
                TryDeleteQuietly(tempPdf);
                return $"ERR_PDF_RENDER_TIMEOUT: Rendering '{normalizedSourceRel}' exceeded {(int)PdfRenderTimeout.TotalSeconds}s.";
            }
            catch (Exception ex)
            {
                TryDeleteQuietly(tempPdf);
                return $"ERR_PDF_RENDER_FAILED: {ex.Message}";
            }
            finally
            {
                lock (_attachLock)
                {
                    _activeHtmlBytes = null;
                    _activeSourceDir = string.Empty;
                }
            }
        }
        finally
        {
            if (gateAcquired)
                _renderGate.Release();
        }
    }

    private async Task RenderHtmlOnUiThreadAsync(
        WpfWebView2 printView,
        CoreWebView2Environment env,
        string sourceDir,
        string htmlContent,
        string tempPdfPath,
        bool landscape,
        CancellationToken token)
    {
        var core = printView.CoreWebView2
            ?? throw new InvalidOperationException("PrintView CoreWebView2 is unavailable.");

        var htmlBytes = Encoding.UTF8.GetBytes(htmlContent);
        long seq;
        lock (_attachLock)
        {
            _activeHtmlBytes = htmlBytes;
            _activeSourceDir = sourceDir;
            seq = Interlocked.Increment(ref _renderSequence);
        }

        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        void OnCompleted(object? sender, CoreWebView2NavigationCompletedEventArgs args)
        {
            if (args.IsSuccess)
                tcs.TrySetResult(true);
            else
                tcs.TrySetException(new InvalidOperationException($"WebView2 navigation failed ({args.WebErrorStatus})."));
        }

        using var reg = token.Register(() => tcs.TrySetCanceled(token));
        core.NavigationCompleted += OnCompleted;
        try
        {
            var docPrefix = string.IsNullOrWhiteSpace(sourceDir) ? string.Empty : sourceDir.Trim('/') + "/";
            core.Navigate($"https://{RenderHost}/{docPrefix}{VirtualDocumentName}?render={seq}");
            await tcs.Task.ConfigureAwait(true);

            var printSettings = env.CreatePrintSettings();
            printSettings.ShouldPrintBackgrounds = true;
            printSettings.ShouldPrintHeaderAndFooter = false;
            printSettings.Orientation = landscape
                ? CoreWebView2PrintOrientation.Landscape
                : CoreWebView2PrintOrientation.Portrait;
            printSettings.MarginTop = 0.5;
            printSettings.MarginBottom = 0.5;
            printSettings.MarginLeft = 0.5;
            printSettings.MarginRight = 0.5;

            var ok = await core.PrintToPdfAsync(tempPdfPath, printSettings).ConfigureAwait(true);
            if (!ok)
                throw new InvalidOperationException("CoreWebView2.PrintToPdfAsync returned false.");
        }
        finally
        {
            core.NavigationCompleted -= OnCompleted;
        }
    }

    private void OnWebResourceRequested(object? sender, CoreWebView2WebResourceRequestedEventArgs e)
    {
        CoreWebView2Environment? env;
        byte[]? htmlBytes;
        string sourceDir;

        lock (_attachLock)
        {
            env = _environment;
            htmlBytes = _activeHtmlBytes;
            sourceDir = _activeSourceDir;
        }

        if (env is null)
            return;

        if (!Uri.TryCreate(e.Request.Uri, UriKind.Absolute, out var uri) ||
            !uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) ||
            !uri.Host.Equals(RenderHost, StringComparison.OrdinalIgnoreCase))
        {
            e.Response = env.CreateWebResourceResponse(null, 403, "Blocked", "Content-Type: text/plain");
            return;
        }

        var path = Uri.UnescapeDataString(uri.AbsolutePath).TrimStart('/');
        if (path.Equals(VirtualDocumentName, StringComparison.OrdinalIgnoreCase) ||
            path.EndsWith("/" + VirtualDocumentName, StringComparison.OrdinalIgnoreCase))
        {
            var payload = htmlBytes ?? [];
            e.Response = env.CreateWebResourceResponse(
                new MemoryStream(payload, writable: false),
                200,
                "OK",
                "Content-Type: text/html; charset=utf-8\r\nCache-Control: no-store");
            return;
        }

        if (path.Equals("favicon.ico", StringComparison.OrdinalIgnoreCase))
        {
            e.Response = env.CreateWebResourceResponse(null, 404, "Not Found", "Content-Type: text/plain");
            return;
        }

        var resolvedAsset = ResolveSafeSandboxAsset(path, sourceDir);
        if (resolvedAsset is null)
        {
            e.Response = env.CreateWebResourceResponse(null, 404, "Not Found", "Content-Type: text/plain");
            return;
        }

        var bytes = File.ReadAllBytes(resolvedAsset.FullPath);
        e.Response = env.CreateWebResourceResponse(
            new MemoryStream(bytes, writable: false),
            200,
            "OK",
            $"Content-Type: {resolvedAsset.MimeType}\r\nCache-Control: no-store");
    }

    private ResolvedAsset? ResolveSafeSandboxAsset(string requestRelPath, string sourceDir)
    {
        var candidates = new List<string> { requestRelPath };

        // If the source document was inside a subfolder (e.g. "reports/daily.md") and wrote a
        // sandbox-root-relative path like "captures/snap.jpg", browser relative resolution produces
        // "reports/captures/snap.jpg". Fall back to stripping sourceDir if not found inside sourceDir.
        if (!string.IsNullOrWhiteSpace(sourceDir))
        {
            var prefix = sourceDir.Trim('/') + "/";
            if (requestRelPath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                var rootFallback = requestRelPath[prefix.Length..];
                if (!string.IsNullOrWhiteSpace(rootFallback))
                    candidates.Add(rootFallback);
            }
        }

        foreach (var candidate in candidates)
        {
            if (!_fs.IsAllowed(candidate) || _fs.IsSystemPath(candidate) || _fs.IsRestrictedSecretPath(candidate))
                continue;

            var ext = Path.GetExtension(candidate);
            if (!AllowedAssetExtensions.Contains(ext))
                continue;

            var fullPath = _fs.ResolveSafePath(candidate);
            if (!File.Exists(fullPath))
                continue;

            if (new FileInfo(fullPath).Length > MaxInlineAssetBytes)
                continue;

            return new ResolvedAsset(fullPath, GetMimeType(ext));
        }

        return null;
    }

    private static string BuildStyledHtmlFromMarkdown(string markdown, string title, string theme)
    {
        var bodyHtml = Markdown.ToHtml(markdown, Pipeline);
        var encodedTitle = WebUtility.HtmlEncode(title);
        var isDark = string.Equals(theme, "dark", StringComparison.OrdinalIgnoreCase);

        var pageBg = isDark ? "#0f172a" : "#ffffff";
        var textColor = isDark ? "#e2e8f0" : "#1e293b";
        var headingColor = isDark ? "#f8fafc" : "#0f172a";
        var mutedColor = isDark ? "#94a3b8" : "#64748b";
        var borderColor = isDark ? "#334155" : "#cbd5e1";
        var surfaceBg = isDark ? "#1e293b" : "#f8fafc";
        var tableHeaderBg = isDark ? "#1e293b" : "#f1f5f9";
        var tableStripeBg = isDark ? "rgba(30, 41, 59, 0.45)" : "#f8fafc";
        var accentColor = isDark ? "#38bdf8" : "#2563eb";
        var quoteBg = isDark ? "rgba(56, 189, 248, 0.08)" : "#eff6ff";

        return $$"""
            <!DOCTYPE html>
            <html lang="en">
            <head>
              <meta charset="utf-8" />
              <meta name="viewport" content="width=device-width, initial-scale=1.0" />
              <title>{{encodedTitle}}</title>
              <style>
                *, *::before, *::after {
                  box-sizing: border-box;
                }

                html, body {
                  background: {{pageBg}};
                  color: {{textColor}};
                  font-family: "Segoe UI", -apple-system, BlinkMacSystemFont, "Helvetica Neue", Arial, sans-serif;
                  font-size: 10.5pt;
                  line-height: 1.58;
                  -webkit-print-color-adjust: exact;
                  print-color-adjust: exact;
                }

                body {
                  margin: 0;
                  padding: 0;
                }

                @media screen {
                  body {
                    max-width: 880px;
                    margin: 36px auto;
                    padding: 0 28px 48px;
                  }
                }

                h1, h2, h3, h4 {
                  color: {{headingColor}};
                  font-weight: 600;
                  line-height: 1.25;
                  margin: 1.35em 0 0.55em;
                  break-after: avoid;
                  page-break-after: avoid;
                }

                h1 {
                  font-size: 20pt;
                  margin-top: 0;
                  padding-bottom: 0.3em;
                  border-bottom: 2px solid {{borderColor}};
                  letter-spacing: -0.015em;
                }

                h2 {
                  font-size: 14.5pt;
                  padding-bottom: 0.2em;
                  border-bottom: 1px solid {{borderColor}};
                }

                h3 { font-size: 12pt; }
                h4 { font-size: 10.5pt; color: {{mutedColor}}; text-transform: uppercase; letter-spacing: 0.04em; }

                p { margin: 0 0 0.85em; }

                a { color: {{accentColor}}; text-decoration: none; }
                a:hover { text-decoration: underline; }

                ul, ol {
                  margin: 0 0 0.9em;
                  padding-left: 1.5em;
                }

                li { margin-bottom: 0.28em; }
                li > p { margin-bottom: 0.35em; }

                hr {
                  border: 0;
                  border-top: 1px solid {{borderColor}};
                  margin: 1.4em 0;
                }

                blockquote {
                  margin: 1em 0;
                  padding: 0.65em 1em;
                  border-left: 4px solid {{accentColor}};
                  background: {{quoteBg}};
                  border-radius: 0 6px 6px 0;
                  color: {{textColor}};
                  break-inside: avoid;
                }

                blockquote > p:last-child { margin-bottom: 0; }

                code {
                  font-family: "Cascadia Code", "Consolas", "SFMono-Regular", monospace;
                  font-size: 9.2pt;
                  background: {{surfaceBg}};
                  border: 1px solid {{borderColor}};
                  border-radius: 4px;
                  padding: 0.1em 0.35em;
                }

                pre {
                  background: {{surfaceBg}};
                  border: 1px solid {{borderColor}};
                  border-radius: 6px;
                  padding: 0.85em 1em;
                  overflow-x: auto;
                  white-space: pre-wrap;
                  word-break: break-word;
                  line-height: 1.45;
                  margin: 0.9em 0;
                  break-inside: avoid;
                }

                pre code {
                  background: transparent;
                  border: none;
                  padding: 0;
                  font-size: 9pt;
                }

                table {
                  width: 100%;
                  border-collapse: collapse;
                  margin: 1em 0;
                  font-size: 9.6pt;
                }

                thead { display: table-header-group; }
                tr { break-inside: avoid; page-break-inside: avoid; }

                th, td {
                  border: 1px solid {{borderColor}};
                  padding: 0.5em 0.7em;
                  text-align: left;
                  vertical-align: top;
                }

                th {
                  background: {{tableHeaderBg}};
                  color: {{headingColor}};
                  font-weight: 600;
                }

                tbody tr:nth-child(even) {
                  background: {{tableStripeBg}};
                }

                img {
                  display: block;
                  max-width: 100%;
                  max-height: 6.5in;
                  width: auto;
                  height: auto;
                  margin: 0.9em auto;
                  border-radius: 6px;
                  border: 1px solid {{borderColor}};
                  break-inside: avoid;
                  page-break-inside: avoid;
                }

                input[type="checkbox"] {
                  margin-right: 0.45em;
                  accent-color: {{accentColor}};
                }
              </style>
            </head>
            <body>
            {{bodyHtml}}
            </body>
            </html>
            """;
    }

    private static string ResolveTitle(string explicitTitle, string sourcePath, string sourceText, bool isMarkdown)
    {
        if (!string.IsNullOrWhiteSpace(explicitTitle))
            return explicitTitle.Trim();

        if (isMarkdown)
        {
            foreach (var rawLine in sourceText.Replace("\r\n", "\n").Split('\n'))
            {
                var line = rawLine.Trim();
                if (line.StartsWith("# ", StringComparison.Ordinal))
                    return line[2..].Trim();
            }
        }

        return Path.GetFileNameWithoutExtension(sourcePath);
    }

    private static string NormalizeTheme(string? theme)
        => string.Equals(theme?.Trim(), "dark", StringComparison.OrdinalIgnoreCase) ? "dark" : "light";

    private static string GetMimeType(string ext) => ext.ToLowerInvariant() switch
    {
        ".png" => "image/png",
        ".jpg" or ".jpeg" => "image/jpeg",
        ".gif" => "image/gif",
        ".webp" => "image/webp",
        ".bmp" => "image/bmp",
        ".svg" => "image/svg+xml",
        ".ico" => "image/x-icon",
        ".css" => "text/css; charset=utf-8",
        _ => "application/octet-stream"
    };

    private static void WriteAtomically(string fullPath, byte[] bytes)
    {
        var dir = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrWhiteSpace(dir))
            Directory.CreateDirectory(dir);

        var tempPath = fullPath + ".kestrel_tmp";
        try
        {
            File.WriteAllBytes(tempPath, bytes);
            File.Move(tempPath, fullPath, overwrite: true);
        }
        catch
        {
            TryDeleteQuietly(tempPath);
            throw;
        }
    }

    private static bool ContainsNullBytes(byte[] bytes)
    {
        int len = Math.Min(bytes.Length, 512);
        for (int i = 0; i < len; i++)
        {
            if (bytes[i] == 0)
                return true;
        }
        return false;
    }

    private static void TryDeleteQuietly(string path)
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

    public void Dispose()
    {
        lock (_attachLock)
        {
            if (_disposed)
                return;

            _disposed = true;
        }

        DetachWebView();
        _renderGate.Dispose();
    }

    private sealed record ResolvedAsset(string FullPath, string MimeType);
}
