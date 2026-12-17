using System.ComponentModel;
using System.IO;
using System.Text;
using System.Text.Json;

namespace Kestrel.Tools;

public sealed partial class AgentTools
{
    private const int MaxIpcInlineChars = 16_000;
    private const int MaxIpcErrorPreviewChars = 300;

    [Description("Send a single UTF-8 request string to a local Win32 Message-mode named pipe server and synchronously receive its response. Pass only the short pipe name (no slashes, dots, or \\\\.\\pipe\\ prefix). Leave savePath empty to return text inline; provide savePath to save large text, raw binary, or Base64-decoded payloads directly into the sandbox without flooding context. Check skills/ files for available local pipe services and message schemas.")]
    public string PipeTransact(
        [Description("Short named pipe identifier on the local host (letters, digits, '_' or '-' only, e.g. 'STL_RENDERER' or 'PRINT_SPOOLER').")] string pipeName,
        [Description("Single UTF-8 request string (command, JSON payload, or text) to send to the pipe server.")] string request,
        [Description("Optional response timeout in milliseconds (0 uses configured default of 10000ms; clamped 100-120000).")] int readTimeoutMs = 0,
        [Description("Optional sandbox-relative path (no 'sandbox/' prefix, e.g. 'renders/part.jpg' or 'exports/dump.json') to save the pipe response to disk instead of returning it inline.")] string savePath = "",
        [Description("When savePath is set and true, Base64-decodes the pipe response (stripping whitespace and optional 'data:...;base64,' prefix) before saving as binary bytes.")] bool decodeBase64 = false,
        CancellationToken cancellationToken = default)
    {
        var ipcCfg = _config.Options.Hardware.Ipc;
        if (!ipcCfg.Enabled)
            return "ERR_IPC_DISABLED: [hardware.ipc].enabled is false in system/kestrel.toml.";

        string validPipeName;
        try
        {
            validPipeName = Comms.NamedPipeIpcClient.ValidatePipeName(pipeName);
        }
        catch (ArgumentException ex)
        {
            return $"ERR_IPC_INVALID_PIPE: {ex.Message}";
        }

        if (ipcCfg.AllowedPipes.Count > 0 &&
            !ipcCfg.AllowedPipes.Any(p => string.Equals(p?.Trim(), validPipeName, StringComparison.OrdinalIgnoreCase)))
        {
            return $"ERR_IPC_PIPE_NOT_ALLOWED: Pipe '{validPipeName}' is not in [hardware.ipc].allowed_pipes in system/kestrel.toml.";
        }

        var hasSavePath = !string.IsNullOrWhiteSpace(savePath);
        if (decodeBase64 && !hasSavePath)
        {
            return "ERR_IPC_SAVE_PATH_REQUIRED: decodeBase64=true requires a sandbox-relative savePath so decoded binary data is written to disk instead of context.";
        }

        string? fullSavePath = null;
        if (hasSavePath)
        {
            if (!_fs.IsAllowed(savePath))
                return $"ERR_PATH_NOT_ALLOWED: {savePath}";

            if (_fs.IsSystemPath(savePath))
                return $"ERR_PROTECTED_SYSTEM_PATH: {savePath}";

            fullSavePath = _fs.ResolveSafePath(savePath);
        }

        var effectiveTimeout = readTimeoutMs > 0 ? readTimeoutMs : ipcCfg.DefaultReadTimeoutMs;

        if (hasSavePath)
        {
            var binResult = _ipc.TryTransactBytes(
                validPipeName,
                request ?? string.Empty,
                readTimeoutMs: effectiveTimeout,
                maxResponseBytes: Comms.NamedPipeIpcClient.MaxFileResponseBytes,
                cancellationToken: cancellationToken);

            if (!binResult.Success)
                return $"ERR_IPC_PIPE: {binResult.Error}";

            byte[] bytesToWrite;
            if (decodeBase64)
            {
                if (!TryDecodePipeBase64(binResult.ResponseBytes, out bytesToWrite, out var preview))
                {
                    var previewNote = string.IsNullOrEmpty(preview)
                        ? "Response was empty."
                        : $"Preview: {preview}";
                    return $"ERR_IPC_INVALID_BASE64: Pipe '{validPipeName}' response was not valid Base64; did not write '{savePath}'. {previewNote}";
                }
            }
            else
            {
                bytesToWrite = binResult.ResponseBytes;
            }

            var outDir = System.IO.Path.GetDirectoryName(fullSavePath!);
            if (!string.IsNullOrWhiteSpace(outDir))
                Directory.CreateDirectory(outDir);

            var tempPath = fullSavePath! + ".kestrel_tmp";
            try
            {
                File.WriteAllBytes(tempPath, bytesToWrite);
                File.Move(tempPath, fullSavePath!, overwrite: true);
            }
            catch (Exception ex)
            {
                TryDeletePipeTempQuietly(tempPath);
                return $"ERR_IPC_SAVE_FAILED: {ex.Message}";
            }

            return JsonSerializer.Serialize(new
            {
                pipe = validPipeName,
                savedPath = savePath.Trim().Replace('\\', '/'),
                bytesWritten = bytesToWrite.Length,
                rawResponseBytes = binResult.ResponseBytes.Length,
                decodedBase64 = decodeBase64,
                elapsedMs = binResult.ElapsedMs
            }, new JsonSerializerOptions { WriteIndented = true });
        }

        var result = _ipc.TryTransact(
            validPipeName,
            request ?? string.Empty,
            readTimeoutMs: effectiveTimeout,
            cancellationToken: cancellationToken);

        if (!result.Success)
            return $"ERR_IPC_PIPE: {result.Error}";

        if (result.Response.Length > MaxIpcInlineChars)
            return result.Response[..MaxIpcInlineChars] +
                   $"\n...[TRUNCATED: {result.Response.Length} total chars; pass savePath (and decodeBase64=true for Base64 binary) to save the full response to the sandbox.]";

        return result.Response;
    }

    private static bool TryDecodePipeBase64(byte[] rawBytes, out byte[] decoded, out string preview)
    {
        decoded = Array.Empty<byte>();
        preview = string.Empty;

        if (rawBytes.Length == 0)
            return false;

        var text = Encoding.UTF8.GetString(rawBytes).TrimStart('\uFEFF').Trim();
        if (text.Length == 0)
            return false;

        var candidate = text;
        if (candidate.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
        {
            var markerIdx = candidate.IndexOf(";base64,", StringComparison.OrdinalIgnoreCase);
            if (markerIdx >= 0)
                candidate = candidate[(markerIdx + ";base64,".Length)..].Trim();
        }

        try
        {
            decoded = Convert.FromBase64String(candidate);
            return true;
        }
        catch (FormatException)
        {
            preview = BuildSafePreview(text, MaxIpcErrorPreviewChars);
            return false;
        }
    }

    private static string BuildSafePreview(string text, int maxChars)
    {
        var sb = new StringBuilder(Math.Min(text.Length, maxChars));
        for (int i = 0; i < text.Length && sb.Length < maxChars; i++)
        {
            var ch = text[i];
            if (ch == '\r' || ch == '\n' || ch == '\t')
                sb.Append(' ');
            else if (!char.IsControl(ch))
                sb.Append(ch);
        }

        var snippet = sb.ToString().Trim();
        return text.Length > maxChars ? snippet + "..." : snippet;
    }

    private static void TryDeletePipeTempQuietly(string path)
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
}
