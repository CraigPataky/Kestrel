using System.ComponentModel;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Kestrel.Tools;

public sealed partial class AgentTools
{
    private const int MaxRestInlineChars = 16_000;
    private const int MaxRestInlineBytes = 512 * 1024;
    private const long MaxRestDownloadBytes = 25L * 1024 * 1024;

    private static readonly HttpClient RestHttpClient = CreateRestHttpClient();

    private static readonly Regex HtmlScriptStyleRegex = new(
        @"<(script|style|noscript|svg)\b[^>]*>[\s\S]*?</\1>|<!--[\s\S]*?-->",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex HtmlBlockBreakRegex = new(
        @"</?(p|div|li|tr|h[1-6]|section|article|header|footer|blockquote|pre|hr|br)\b[^>]*>",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex HtmlTagRegex = new(
        @"<[^>]+>",
        RegexOptions.Compiled);

    private static readonly Regex MultiBlankLinesRegex = new(
        @"\n{3,}",
        RegexOptions.Compiled);

    [Description("Send an HTTP GET request to an http/https URL. Leave savePath empty to return text/JSON/API data (or stripped HTML text) into context; provide savePath to download PDFs, images, binaries, or large pages directly into the sandbox.")]
    public string HttpGet(
        [Description("Absolute http:// or https:// URL to fetch.")] string url,
        [Description("Optional sandbox-relative path (no 'sandbox/' prefix, e.g. 'manuals/guide.pdf' or 'downloads/photo.jpg'). Leave empty to read text/JSON into context.")] string savePath = "",
        [Description("Optional JSON object of extra HTTP request headers, e.g. '{\"Accept\":\"application/json\"}'.")] string headersJson = "",
        [Description("When true (default) and savePath is empty, strips tags/scripts from text/html responses into readable text.")] bool stripHtml = true,
        CancellationToken cancellationToken = default)
    {
        if (!_config.Options.Hardware.Rest.Enabled)
            return "ERR_REST_DISABLED: [hardware.rest].enabled is false in kestrel.toml.";

        return ExecuteRestRequest(
            HttpMethod.Get,
            url,
            body: string.Empty,
            bodyFilePath: string.Empty,
            contentType: string.Empty,
            savePath,
            headersJson,
            stripHtml,
            cancellationToken);
    }

    [Description("Send an HTTP POST request to an http/https URL. Provide either inline 'body' text OR 'bodyFilePath' (a sandbox file to upload), not both. Leave savePath empty to read the response into context, or provide savePath to save large/binary responses to disk.")]
    public string HttpPost(
        [Description("Absolute http:// or https:// URL.")] string url,
        [Description("Optional inline UTF-8 request body (e.g. JSON string). Leave empty if using bodyFilePath or sending an empty body.")] string body = "",
        [Description("Optional sandbox-relative file path (no 'sandbox/' prefix) whose bytes will be sent as the request body.")] string bodyFilePath = "",
        [Description("MIME Content-Type for the request body (default 'application/json').")] string contentType = "application/json",
        [Description("Optional sandbox-relative path (no 'sandbox/' prefix) to save the response body to disk instead of returning it inline.")] string savePath = "",
        [Description("Optional JSON object of extra HTTP request headers, e.g. '{\"Authorization\":\"Bearer ...\"}'.")] string headersJson = "",
        CancellationToken cancellationToken = default)
    {
        if (!_config.Options.Hardware.Rest.Enabled)
            return "ERR_REST_DISABLED: [hardware.rest].enabled is false in kestrel.toml.";

        if (!_config.Options.Hardware.Rest.AllowMutations)
            return "ERR_REST_MUTATIONS_DISABLED: [hardware.rest].allow_mutations is false in kestrel.toml.";

        return ExecuteRestRequest(
            HttpMethod.Post,
            url,
            body,
            bodyFilePath,
            contentType,
            savePath,
            headersJson,
            stripHtml: true,
            cancellationToken);
    }

    [Description("Send an HTTP PUT request to an http/https URL. Provide either inline 'body' text OR 'bodyFilePath' (a sandbox file to upload), not both. Leave savePath empty to read the response into context, or provide savePath to save large/binary responses to disk.")]
    public string HttpPut(
        [Description("Absolute http:// or https:// URL.")] string url,
        [Description("Optional inline UTF-8 request body (e.g. JSON string). Leave empty if using bodyFilePath or sending an empty body.")] string body = "",
        [Description("Optional sandbox-relative file path (no 'sandbox/' prefix) whose bytes will be sent as the request body.")] string bodyFilePath = "",
        [Description("MIME Content-Type for the request body (default 'application/json').")] string contentType = "application/json",
        [Description("Optional sandbox-relative path (no 'sandbox/' prefix) to save the response body to disk instead of returning it inline.")] string savePath = "",
        [Description("Optional JSON object of extra HTTP request headers, e.g. '{\"Authorization\":\"Bearer ...\"}'.")] string headersJson = "",
        CancellationToken cancellationToken = default)
    {
        if (!_config.Options.Hardware.Rest.Enabled)
            return "ERR_REST_DISABLED: [hardware.rest].enabled is false in kestrel.toml.";

        if (!_config.Options.Hardware.Rest.AllowMutations)
            return "ERR_REST_MUTATIONS_DISABLED: [hardware.rest].allow_mutations is false in kestrel.toml.";

        return ExecuteRestRequest(
            HttpMethod.Put,
            url,
            body,
            bodyFilePath,
            contentType,
            savePath,
            headersJson,
            stripHtml: true,
            cancellationToken);
    }

    private string ExecuteRestRequest(
        HttpMethod method,
        string url,
        string body,
        string bodyFilePath,
        string contentType,
        string savePath,
        string headersJson,
        bool stripHtml,
        CancellationToken cancellationToken)
    {
        if (!TryValidateHttpUrl(url, out var uri, out var urlError))
            return urlError;

        var hasSavePath = !string.IsNullOrWhiteSpace(savePath);
        string? fullSavePath = null;
        if (hasSavePath)
        {
            if (!_fs.IsAllowed(savePath))
                return $"ERR_PATH_NOT_ALLOWED: {savePath}";

            if (_fs.IsSystemPath(savePath))
                return $"ERR_PROTECTED_SYSTEM_PATH: {savePath}";

            fullSavePath = _fs.ResolveSafePath(savePath);
        }

        if (!TryParseHeaders(headersJson, out var customHeaders, out var headerError))
            return headerError;

        using var request = new HttpRequestMessage(method, uri);
        foreach (var (name, value) in customHeaders)
        {
            if (name.Equals("Content-Type", StringComparison.OrdinalIgnoreCase))
                continue;

            if (!request.Headers.TryAddWithoutValidation(name, value))
                return $"ERR_INVALID_HEADER: Could not set header '{name}'.";
        }

        if (method != HttpMethod.Get)
        {
            var hasInlineBody = !string.IsNullOrEmpty(body);
            var hasFileBody = !string.IsNullOrWhiteSpace(bodyFilePath);

            if (hasInlineBody && hasFileBody)
                return "ERR_REST_AMBIGUOUS_BODY: Provide either inline 'body' OR 'bodyFilePath', not both.";

            var resolvedContentType = ResolveContentType(contentType, customHeaders);

            if (hasFileBody)
            {
                if (!_fs.IsAllowed(bodyFilePath))
                    return $"ERR_PATH_NOT_ALLOWED: {bodyFilePath}";

                if (_fs.IsRestrictedSecretPath(bodyFilePath))
                    return $"ERR_RESTRICTED_SECRET_FILE: {bodyFilePath} contains credentials and cannot be uploaded.";

                var fullBodyPath = _fs.ResolveSafePath(bodyFilePath);
                if (!File.Exists(fullBodyPath))
                    return $"ERR_FILE_NOT_FOUND: {bodyFilePath}";

                var bytes = File.ReadAllBytes(fullBodyPath);
                var byteContent = new ByteArrayContent(bytes);
                if (!MediaTypeHeaderValue.TryParse(resolvedContentType, out var parsedMedia))
                    return $"ERR_INVALID_CONTENT_TYPE: {resolvedContentType}";

                byteContent.Headers.ContentType = parsedMedia;
                request.Content = byteContent;
            }
            else if (hasInlineBody)
            {
                if (!MediaTypeHeaderValue.TryParse(resolvedContentType, out var parsedMedia))
                    return $"ERR_INVALID_CONTENT_TYPE: {resolvedContentType}";

                request.Content = new StringContent(body, Encoding.UTF8, parsedMedia.MediaType ?? "application/json");
            }
        }

        var timeoutSeconds = Math.Clamp(_config.Options.Hardware.Rest.TimeoutSeconds, 1, 120);
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));

        try
        {
            using var response = RestHttpClient
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token)
                .GetAwaiter()
                .GetResult();

            var statusCode = (int)response.StatusCode;
            var mediaType = response.Content.Headers.ContentType?.MediaType ?? "application/octet-stream";

            if (hasSavePath)
            {
                if (!response.IsSuccessStatusCode)
                {
                    var errPreview = ReadInlinePreview(response, maxBytes: 4096, maxChars: 2000, stripHtml: true, timeoutCts.Token);
                    return $"ERR_HTTP_STATUS: {statusCode} ({response.ReasonPhrase}) for {uri}; did not write to '{savePath}'.\n{errPreview}";
                }

                return SaveResponseToSandbox(response, fullSavePath!, savePath, method.Method, uri, statusCode, mediaType, timeoutCts.Token);
            }

            if (IsBinaryMediaType(mediaType))
            {
                var declaredLen = response.Content.Headers.ContentLength;
                var sizeNote = declaredLen.HasValue ? $"{declaredLen.Value} bytes" : "unknown size";
                return $"ERR_BINARY_RESPONSE: '{mediaType}' ({sizeNote}) cannot be returned inline to context. Re-run with savePath (e.g. 'downloads/file.pdf' or 'downloads/image.jpg').";
            }

            var text = ReadInlinePreview(response, MaxRestInlineBytes, MaxRestInlineChars, stripHtml, timeoutCts.Token);
            return $"HTTP {statusCode} ({response.ReasonPhrase}) | Content-Type: {mediaType}\n{text}";
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return $"ERR_HTTP_TIMEOUT: {method.Method} {uri} timed out after {timeoutSeconds}s.";
        }
        catch (HttpRequestException ex)
        {
            return $"ERR_HTTP_REQUEST: {ex.Message}";
        }
    }

    private static string SaveResponseToSandbox(
        HttpResponseMessage response,
        string fullSavePath,
        string relativeSavePath,
        string method,
        Uri uri,
        int statusCode,
        string mediaType,
        CancellationToken token)
    {
        var declaredLen = response.Content.Headers.ContentLength;
        if (declaredLen.HasValue && declaredLen.Value > MaxRestDownloadBytes)
            return $"ERR_DOWNLOAD_TOO_LARGE: Content-Length {declaredLen.Value} bytes exceeds {MaxRestDownloadBytes} byte limit.";

        var dir = System.IO.Path.GetDirectoryName(fullSavePath);
        if (!string.IsNullOrWhiteSpace(dir))
            Directory.CreateDirectory(dir);

        var tempPath = fullSavePath + ".kestrel_tmp";
        long totalBytes = 0;

        try
        {
            using (var netStream = response.Content.ReadAsStreamAsync(token).GetAwaiter().GetResult())
            using (var outStream = File.Create(tempPath))
            {
                var buffer = new byte[64 * 1024];
                int read;
                while ((read = netStream.ReadAsync(buffer, 0, buffer.Length, token).GetAwaiter().GetResult()) > 0)
                {
                    totalBytes += read;
                    if (totalBytes > MaxRestDownloadBytes)
                        throw new InvalidOperationException($"Response exceeded {MaxRestDownloadBytes} byte download limit.");

                    outStream.Write(buffer, 0, read);
                }
            }

            File.Move(tempPath, fullSavePath, overwrite: true);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            TryDeleteTemp(tempPath);
            return $"ERR_DOWNLOAD_FAILED: {ex.Message}";
        }

        return JsonSerializer.Serialize(new
        {
            method,
            url = uri.ToString(),
            statusCode,
            contentType = mediaType,
            bytesWritten = totalBytes,
            savedPath = relativeSavePath.Replace('\\', '/')
        }, new JsonSerializerOptions { WriteIndented = true });
    }

    private static string ReadInlinePreview(
        HttpResponseMessage response,
        int maxBytes,
        int maxChars,
        bool stripHtml,
        CancellationToken token)
    {
        using var netStream = response.Content.ReadAsStreamAsync(token).GetAwaiter().GetResult();
        using var ms = new MemoryStream();
        var buffer = new byte[16 * 1024];
        bool bytesTruncated = false;

        int read;
        while ((read = netStream.ReadAsync(buffer, 0, buffer.Length, token).GetAwaiter().GetResult()) > 0)
        {
            int remaining = maxBytes - (int)ms.Length;
            if (remaining <= 0)
            {
                bytesTruncated = true;
                break;
            }

            int toWrite = Math.Min(read, remaining);
            ms.Write(buffer, 0, toWrite);
            if (toWrite < read)
            {
                bytesTruncated = true;
                break;
            }
        }

        var rawBytes = ms.ToArray();
        if (ContainsNullBytes(rawBytes))
            return "ERR_BINARY_RESPONSE: Response body contains binary data. Re-run with savePath to write it to disk.";

        var text = DecodeText(rawBytes, response.Content.Headers.ContentType?.CharSet);
        var mediaType = response.Content.Headers.ContentType?.MediaType ?? string.Empty;

        if (stripHtml && IsHtmlResponse(mediaType, text))
        {
            text = ConvertHtmlToReadableText(text);
        }

        if (text.Length > maxChars)
        {
            return text[..maxChars] +
                   $"\n\n...[TRUNCATED at {maxChars} chars; pass savePath to save the full response to the sandbox.]";
        }

        if (bytesTruncated)
        {
            return text + "\n\n...[TRUNCATED: response exceeded inline byte buffer; pass savePath to save the full response to the sandbox.]";
        }

        return text;
    }

    private static string ConvertHtmlToReadableText(string html)
    {
        var cleaned = HtmlScriptStyleRegex.Replace(html, " ");
        cleaned = HtmlBlockBreakRegex.Replace(cleaned, "\n");
        cleaned = HtmlTagRegex.Replace(cleaned, " ");
        cleaned = WebUtility.HtmlDecode(cleaned);

        var lines = cleaned
            .Replace("\r\n", "\n")
            .Split('\n')
            .Select(line => Regex.Replace(line, @"[ \t]+", " ").Trim());

        var joined = string.Join("\n", lines);
        return MultiBlankLinesRegex.Replace(joined, "\n\n").Trim();
    }

    private static bool TryValidateHttpUrl(string url, out Uri uri, out string error)
    {
        uri = null!;
        error = string.Empty;

        if (string.IsNullOrWhiteSpace(url))
        {
            error = "ERR_URL_EMPTY: Provide an http:// or https:// URL.";
            return false;
        }

        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var parsed) ||
            (parsed.Scheme != Uri.UriSchemeHttp && parsed.Scheme != Uri.UriSchemeHttps))
        {
            error = $"ERR_URL_NOT_ALLOWED: Only absolute http:// and https:// URLs are allowed ('{url}').";
            return false;
        }

        uri = parsed;
        return true;
    }

    private static bool TryParseHeaders(
        string headersJson,
        out Dictionary<string, string> headers,
        out string error)
    {
        headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        error = string.Empty;

        if (string.IsNullOrWhiteSpace(headersJson))
            return true;

        try
        {
            using var doc = JsonDocument.Parse(headersJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                error = "ERR_INVALID_HEADERS_JSON: headersJson must be a JSON object of string key-value pairs.";
                return false;
            }

            foreach (var prop in doc.RootElement.EnumerateObject())
            {
                headers[prop.Name] = prop.Value.ValueKind == JsonValueKind.String
                    ? prop.Value.GetString() ?? string.Empty
                    : prop.Value.ToString();
            }

            return true;
        }
        catch (JsonException ex)
        {
            error = $"ERR_INVALID_HEADERS_JSON: {ex.Message}";
            return false;
        }
    }

    private static string ResolveContentType(string contentType, Dictionary<string, string> customHeaders)
    {
        if (!string.IsNullOrWhiteSpace(contentType))
            return contentType.Trim();

        if (customHeaders.TryGetValue("Content-Type", out var headerCt) && !string.IsNullOrWhiteSpace(headerCt))
            return headerCt.Trim();

        return "application/json";
    }

    private static bool IsBinaryMediaType(string mediaType)
    {
        if (string.IsNullOrWhiteSpace(mediaType))
            return false;

        if (mediaType.StartsWith("image/", StringComparison.OrdinalIgnoreCase) ||
            mediaType.StartsWith("audio/", StringComparison.OrdinalIgnoreCase) ||
            mediaType.StartsWith("video/", StringComparison.OrdinalIgnoreCase) ||
            mediaType.StartsWith("font/", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return mediaType.Equals("application/pdf", StringComparison.OrdinalIgnoreCase) ||
               mediaType.Equals("application/octet-stream", StringComparison.OrdinalIgnoreCase) ||
               mediaType.Equals("application/zip", StringComparison.OrdinalIgnoreCase) ||
               mediaType.Equals("application/gzip", StringComparison.OrdinalIgnoreCase) ||
               mediaType.Equals("application/x-gzip", StringComparison.OrdinalIgnoreCase) ||
               mediaType.Equals("application/x-7z-compressed", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsHtmlResponse(string mediaType, string text)
    {
        if (mediaType.Contains("html", StringComparison.OrdinalIgnoreCase))
            return true;

        var trimmed = text.TrimStart();
        return trimmed.StartsWith("<!DOCTYPE html", StringComparison.OrdinalIgnoreCase) ||
               trimmed.StartsWith("<html", StringComparison.OrdinalIgnoreCase);
    }

    private static bool ContainsNullBytes(byte[] bytes)
    {
        int checkLen = Math.Min(bytes.Length, 512);
        for (int i = 0; i < checkLen; i++)
        {
            if (bytes[i] == 0)
                return true;
        }
        return false;
    }

    private static string DecodeText(byte[] bytes, string? charset)
    {
        if (!string.IsNullOrWhiteSpace(charset))
        {
            try
            {
                return Encoding.GetEncoding(charset.Trim('"')).GetString(bytes);
            }
            catch
            {
            }
        }
        return Encoding.UTF8.GetString(bytes);
    }

    private static void TryDeleteTemp(string path)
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

    private static HttpClient CreateRestHttpClient()
    {
        var handler = new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            AutomaticDecompression = DecompressionMethods.All
        };

        var client = new HttpClient(handler)
        {
            Timeout = Timeout.InfiniteTimeSpan
        };

        client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("Kestrel", "1.0"));
        return client;
    }
}
