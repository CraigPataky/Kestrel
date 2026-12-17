using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Text;
using Kestrel.Telemetry;

namespace Kestrel.Comms;

public sealed record PipeTransactionResult(
    bool Success,
    string Response,
    string? Error,
    long ElapsedMs);

public sealed record PipeBinaryTransactionResult(
    bool Success,
    byte[] ResponseBytes,
    string? Error,
    long ElapsedMs);

/// <summary>
/// Synchronous, transactional Win32 Named Pipe IPC client (local host ".", Message mode, UTF-8 without BOM).
/// Sends one string request and reads one complete Win32 message response per transaction.
/// </summary>
public sealed class NamedPipeIpcClient
{
    public const int DefaultConnectTimeoutMs = 3_000;
    public const int DefaultReadTimeoutMs = 5_000;
    public const int DefaultMaxResponseBytes = 1024 * 1024; // 1 MiB
    public const int MaxFileResponseBytes = 16 * 1024 * 1024; // 16 MiB
    public const int MaxPipeNameLength = 128;

    private static readonly Encoding Utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
    private readonly ITelemetryBus? _bus;

    public NamedPipeIpcClient(ITelemetryBus? bus = null)
    {
        _bus = bus;
    }

    public byte[] TransactBytes(
        string pipeName,
        string request,
        int connectTimeoutMs = DefaultConnectTimeoutMs,
        int readTimeoutMs = DefaultReadTimeoutMs,
        int maxResponseBytes = DefaultMaxResponseBytes,
        CancellationToken cancellationToken = default)
    {
        var validPipeName = ValidatePipeName(pipeName);
        ArgumentNullException.ThrowIfNull(request);

        var safeConnectTimeoutMs = Math.Clamp(connectTimeoutMs, 100, 60_000);
        var safeReadTimeoutMs = Math.Clamp(readTimeoutMs, 100, 120_000);
        var safeMaxBytes = Math.Clamp(maxResponseBytes, 1024, MaxFileResponseBytes);

        var sw = Stopwatch.StartNew();

        try
        {
            using var pipe = new NamedPipeClientStream(
                ".",
                validPipeName,
                PipeDirection.InOut,
                PipeOptions.Asynchronous);

            try
            {
                pipe.ConnectAsync(safeConnectTimeoutMs, cancellationToken).GetAwaiter().GetResult();
            }
            catch (TimeoutException ex)
            {
                throw new TimeoutException(
                    $"Timed out connecting to named pipe '{validPipeName}' after {safeConnectTimeoutMs}ms.", ex);
            }

            try
            {
                pipe.ReadMode = PipeTransmissionMode.Message;
            }
            catch (Exception ex) when (ex is ArgumentException or IOException or InvalidOperationException or NotSupportedException)
            {
                throw new InvalidOperationException(
                    $"Named pipe '{validPipeName}' does not support Win32 Message transmission mode.", ex);
            }

            using var ioCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            ioCts.CancelAfter(safeReadTimeoutMs);

            var requestBytes = Utf8NoBom.GetBytes(request);

            try
            {
                pipe.WriteAsync(requestBytes, ioCts.Token).AsTask().GetAwaiter().GetResult();
                pipe.FlushAsync(ioCts.Token).GetAwaiter().GetResult();

                using var ms = new MemoryStream();
                var buffer = new byte[16 * 1024];

                do
                {
                    var read = pipe.ReadAsync(buffer, ioCts.Token).AsTask().GetAwaiter().GetResult();
                    if (read == 0)
                    {
                        if (!pipe.IsMessageComplete)
                            throw new EndOfStreamException(
                                $"Named pipe '{validPipeName}' closed before completing its response message.");
                        break;
                    }

                    if (ms.Length + read > safeMaxBytes)
                        throw new IOException(
                            $"Named pipe '{validPipeName}' response exceeded {safeMaxBytes} byte limit.");

                    ms.Write(buffer, 0, read);
                }
                while (!pipe.IsMessageComplete);

                var responseBytes = ms.ToArray();
                sw.Stop();

                _bus?.Emit("IPC_PIPE_TX", new
                {
                    pipe = validPipeName,
                    requestChars = request.Length,
                    responseBytes = responseBytes.Length,
                    elapsedMs = sw.ElapsedMilliseconds,
                    success = true
                });

                return responseBytes;
            }
            catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested && ioCts.IsCancellationRequested)
            {
                throw new TimeoutException(
                    $"Timed out transacting with named pipe '{validPipeName}' after {safeReadTimeoutMs}ms.", ex);
            }
        }
        catch (Exception ex)
        {
            sw.Stop();
            _bus?.Emit("IPC_PIPE_ERROR", new
            {
                pipe = validPipeName,
                requestChars = request.Length,
                elapsedMs = sw.ElapsedMilliseconds,
                error = ex.Message
            });
            throw;
        }
    }

    public string Transact(
        string pipeName,
        string request,
        int connectTimeoutMs = DefaultConnectTimeoutMs,
        int readTimeoutMs = DefaultReadTimeoutMs,
        int maxResponseBytes = DefaultMaxResponseBytes,
        CancellationToken cancellationToken = default)
    {
        var responseBytes = TransactBytes(
            pipeName,
            request,
            connectTimeoutMs,
            readTimeoutMs,
            maxResponseBytes,
            cancellationToken);

        return Utf8NoBom.GetString(responseBytes);
    }

    public PipeBinaryTransactionResult TryTransactBytes(
        string pipeName,
        string request,
        int connectTimeoutMs = DefaultConnectTimeoutMs,
        int readTimeoutMs = DefaultReadTimeoutMs,
        int maxResponseBytes = DefaultMaxResponseBytes,
        CancellationToken cancellationToken = default)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            var responseBytes = TransactBytes(
                pipeName,
                request,
                connectTimeoutMs,
                readTimeoutMs,
                maxResponseBytes,
                cancellationToken);
            sw.Stop();
            return new PipeBinaryTransactionResult(true, responseBytes, null, sw.ElapsedMilliseconds);
        }
        catch (Exception ex)
        {
            sw.Stop();
            return new PipeBinaryTransactionResult(false, Array.Empty<byte>(), ex.Message, sw.ElapsedMilliseconds);
        }
    }

    public PipeTransactionResult TryTransact(
        string pipeName,
        string request,
        int connectTimeoutMs = DefaultConnectTimeoutMs,
        int readTimeoutMs = DefaultReadTimeoutMs,
        int maxResponseBytes = DefaultMaxResponseBytes,
        CancellationToken cancellationToken = default)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            var response = Transact(
                pipeName,
                request,
                connectTimeoutMs,
                readTimeoutMs,
                maxResponseBytes,
                cancellationToken);
            sw.Stop();
            return new PipeTransactionResult(true, response, null, sw.ElapsedMilliseconds);
        }
        catch (Exception ex)
        {
            sw.Stop();
            return new PipeTransactionResult(false, string.Empty, ex.Message, sw.ElapsedMilliseconds);
        }
    }

    public static string ValidatePipeName(string? pipeName)
    {
        if (string.IsNullOrWhiteSpace(pipeName))
            throw new ArgumentException("Pipe name cannot be empty.", nameof(pipeName));

        var trimmed = pipeName.Trim();
        if (trimmed.Length > MaxPipeNameLength)
            throw new ArgumentException($"Pipe name exceeds {MaxPipeNameLength} characters.", nameof(pipeName));

        foreach (var ch in trimmed)
        {
            var allowed = (ch >= 'A' && ch <= 'Z') ||
                          (ch >= 'a' && ch <= 'z') ||
                          (ch >= '0' && ch <= '9') ||
                          ch == '_' ||
                          ch == '-';
            if (!allowed)
            {
                throw new ArgumentException(
                    $"Invalid pipe name '{pipeName}'. Specify only the unique pipe name using letters, digits, '_' or '-' (no slashes, dots, or full \\\\.\\pipe\\ paths).",
                    nameof(pipeName));
            }
        }

        return trimmed;
    }
}
