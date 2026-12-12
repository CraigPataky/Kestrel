using System.ComponentModel;

namespace Kestrel.Tools;

public sealed partial class AgentTools
{
    private const int MaxIpcInlineChars = 16_000;

    [Description("Send a single UTF-8 request string to a local Win32 Message-mode named pipe server and synchronously return its response string. Pass only the short pipe name (no slashes, dots, or \\\\.\\pipe\\ prefix). Check skills/ files for available local pipe services and message schemas.")]
    public string PipeTransact(
        [Description("Short named pipe identifier on the local host (letters, digits, '_' or '-' only, e.g. 'PRINT_SPOOLER' or 'MAP_SERVICE').")] string pipeName,
        [Description("Single UTF-8 request string (command, JSON payload, or text) to send to the pipe server.")] string request,
        [Description("Optional response timeout in milliseconds (0 uses configured default of 10000ms; clamped 100-120000).")] int readTimeoutMs = 0,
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

        var effectiveTimeout = readTimeoutMs > 0 ? readTimeoutMs : ipcCfg.DefaultReadTimeoutMs;
        var result = _ipc.TryTransact(
            validPipeName,
            request ?? string.Empty,
            readTimeoutMs: effectiveTimeout,
            cancellationToken: cancellationToken);

        if (!result.Success)
            return $"ERR_IPC_PIPE: {result.Error}";

        if (result.Response.Length > MaxIpcInlineChars)
            return result.Response[..MaxIpcInlineChars] +
                   $"\n...[TRUNCATED: {result.Response.Length} total chars]";

        return result.Response;
    }
}
