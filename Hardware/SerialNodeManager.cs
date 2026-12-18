using System.Diagnostics;
using System.IO;
using System.IO.Ports;
using System.Management;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Kestrel.Config;
using Kestrel.Telemetry;

namespace Kestrel.Hardware;

public sealed record DiscoveredSerialPort(string Port, string Description, bool Open);

public sealed class SerialNodeManager : IDisposable
{
    private const int MaxReadInlineChars = 16_000;
    private const int MaxFlushMs = 5_000;

    private static readonly Regex ComPortRegex = new(@"\((COM\d+)\)", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private readonly SerialOptions _cfg;
    private readonly ITelemetryBus _bus;
    private readonly object _sync = new();
    private readonly Dictionary<string, SerialPort> _openPorts = new(StringComparer.OrdinalIgnoreCase);
    private volatile bool _txArmed;

    public bool TxArmed => _txArmed;

    public SerialNodeManager(LoadedConfig config, ITelemetryBus bus)
    {
        _cfg = config.Options.Hardware.Serial;
        _bus = bus;
        _txArmed = _cfg.AllowTx;
    }

    public void SetTxArmed(bool armed)
    {
        _txArmed = armed;
        _bus.Emit("TX_ARM_STATE", new { armed });
    }

    public IReadOnlyList<string> GetOpenPortNames()
    {
        lock (_sync)
            return _openPorts.Keys.OrderBy(k => k, StringComparer.OrdinalIgnoreCase).ToList();
    }

    public IReadOnlyList<DiscoveredSerialPort> DiscoverPorts()
    {
        if (!_cfg.Enabled)
            return [];

        var discovered = QueryNonBluetoothPorts();
        return discovered
            .Where(p => IsPortAllowed(p.Port))
            .Select(p =>
            {
                bool isOpen;
                lock (_sync) isOpen = _openPorts.ContainsKey(p.Port);
                return new DiscoveredSerialPort(p.Port, p.Description, isOpen);
            })
            .OrderBy(p => p.Port, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public string ListPorts()
    {
        if (!_cfg.Enabled) return "ERR_SERIAL_DISABLED";
        return JsonSerializer.Serialize(DiscoverPorts());
    }

    public string Open(string portName, int baudRate = 0)
    {
        if (!_cfg.Enabled) return "ERR_SERIAL_DISABLED";
        var normalized = NormalizePort(portName);
        if (string.IsNullOrEmpty(normalized)) return "ERR_SERIAL_PORT_NOT_ALLOWED: Invalid port name.";
        if (!IsPortAllowed(normalized)) return $"ERR_SERIAL_PORT_NOT_ALLOWED: {normalized} is not in allowed_ports.";
        if (IsBluetoothPort(normalized)) return $"ERR_SERIAL_PORT_NOT_ALLOWED: Bluetooth port {normalized} is blocked.";

        var baud = baudRate > 0 ? baudRate : (_cfg.DefaultBaud > 0 ? _cfg.DefaultBaud : 9600);

        lock (_sync)
        {
            // Auto-close existing handle for this specific port only; leave other ports open.
            CloseUnsafe(normalized, emitEvent: false);

            try
            {
                var sp = new SerialPort(normalized, baud, Parity.None, 8, StopBits.One)
                {
                    Encoding = Encoding.ASCII,
                    Handshake = Handshake.None,
                    DtrEnable = false,
                    RtsEnable = false,
                    NewLine = "\n",
                    ReadTimeout = 50,
                    WriteTimeout = 2000
                };

                sp.Open();
                _openPorts[normalized] = sp;
                _bus.Emit("PORT_STATUS", new { port = normalized, open = true, baudRate = baud });
                return $"OK: Opened {normalized} at {baud} 8N1.";
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                return $"ERR_SERIAL_IO: Failed to open {normalized}: {ex.Message}";
            }
        }
    }

    public string Close(string portName)
    {
        var normalized = NormalizePort(portName);
        if (string.IsNullOrEmpty(normalized)) return "ERR_SERIAL_PORT_NOT_ALLOWED: Invalid port name.";

        lock (_sync)
        {
            var existed = CloseUnsafe(normalized, emitEvent: true);
            return existed
                ? $"OK: Closed {normalized}."
                : $"OK: {normalized} was already closed.";
        }
    }

    public string Write(string portName, string text, int charDelayMs = 0, CancellationToken cancellationToken = default)
    {
        if (!_cfg.Enabled) return "ERR_SERIAL_DISABLED";
        if (!_txArmed) return "ERR_SERIAL_TX_NOT_ARMED: Global TxArmed is false.";

        var normalized = NormalizePort(portName);
        if (string.IsNullOrEmpty(normalized)) return "ERR_SERIAL_PORT_NOT_ALLOWED: Invalid port name.";

        var cleanText = (text ?? string.Empty).TrimEnd('\r', '\n');

        if (!IsPurePrintableAscii(cleanText))
            return "ERR_SERIAL_NON_ASCII: Payload must contain only printable ASCII characters (0x20-0x7E or tab).";

        var delay = Math.Clamp(charDelayMs, 0, 500);
        var payload = cleanText + "\r\n";

        lock (_sync)
        {
            if (!_openPorts.TryGetValue(normalized, out var sp) || !sp.IsOpen)
                return $"ERR_SERIAL_PORT_CLOSED: {normalized} is not open.";

            try
            {
                // Flush stale receive data before transmitting.
                sp.DiscardInBuffer();

                if (delay == 0)
                {
                    sp.Write(payload);
                }
                else
                {
                    var singleByte = new byte[1];
                    foreach (var ch in payload)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        singleByte[0] = (byte)ch;
                        sp.Write(singleByte, 0, 1);
                        SleepInterruptible(delay, cancellationToken);
                    }
                }

                _bus.Emit("SERIAL_TX", new { port = normalized, text = cleanText, line = cleanText, bytes = payload.Length });
                return $"OK: Sent {payload.Length} bytes to {normalized}.";
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or TimeoutException or UnauthorizedAccessException)
            {
                CloseUnsafe(normalized, emitEvent: true);
                return $"ERR_SERIAL_IO: Write failed on {normalized} (port closed): {ex.Message}";
            }
        }
    }

    public string Read(string portName, int maxLines = 50, int idleTimeoutMs = 200, CancellationToken cancellationToken = default)
    {
        if (!_cfg.Enabled) return "ERR_SERIAL_DISABLED";

        var normalized = NormalizePort(portName);
        if (string.IsNullOrEmpty(normalized)) return "ERR_SERIAL_PORT_NOT_ALLOWED: Invalid port name.";

        var lineLimit = Math.Clamp(maxLines, 1, 500);
        var idleMs = Math.Clamp(idleTimeoutMs, 20, 10_000);

        lock (_sync)
        {
            if (!_openPorts.TryGetValue(normalized, out var sp) || !sp.IsOpen)
                return $"ERR_SERIAL_PORT_CLOSED: {normalized} is not open.";

            var lines = new List<string>();
            var lineBuf = new StringBuilder();
            var rawBuf = new byte[4096];
            var totalChars = 2; // "[]"
            var lastWasCr = false;
            var sw = Stopwatch.StartNew();
            var lastByteAtMs = sw.ElapsedMilliseconds;

            try
            {
                while (lines.Count < lineLimit)
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    var available = sp.BytesToRead;
                    if (available > 0)
                    {
                        // Read raw bytes directly so non-ASCII binary bytes (>= 0x80) are genuinely stripped
                        // rather than silently converted to '?' (0x3F) by Encoding.ASCII.
                        var toRead = Math.Min(available, rawBuf.Length);
                        var bytesRead = sp.Read(rawBuf, 0, toRead);
                        if (bytesRead > 0)
                        {
                            lastByteAtMs = sw.ElapsedMilliseconds;

                            for (int i = 0; i < bytesRead; i++)
                            {
                                byte b = rawBuf[i];
                                if (b == (byte)'\r')
                                {
                                    var completed = lineBuf.ToString();
                                    lineBuf.Clear();
                                    lastWasCr = true;
                                    if (!TryAddLine(lines, completed, ref totalChars))
                                        goto Done;
                                    if (lines.Count >= lineLimit)
                                        goto Done;
                                }
                                else if (b == (byte)'\n')
                                {
                                    // Swallow the LF half of a CRLF sequence so we don't emit a spurious blank line.
                                    if (lastWasCr)
                                    {
                                        lastWasCr = false;
                                        continue;
                                    }

                                    var completed = lineBuf.ToString();
                                    lineBuf.Clear();
                                    if (!TryAddLine(lines, completed, ref totalChars))
                                        goto Done;
                                    if (lines.Count >= lineLimit)
                                        goto Done;
                                }
                                else
                                {
                                    lastWasCr = false;
                                    if (b == (byte)'\t' || (b >= 0x20 && b <= 0x7E))
                                    {
                                        lineBuf.Append((char)b);
                                    }
                                }
                            }
                        }
                    }
                    else
                    {
                        if (sw.ElapsedMilliseconds - lastByteAtMs >= idleMs)
                            break;
                        SleepInterruptible(5, cancellationToken);
                    }
                }

                // Capture any trailing partial line without a newline terminator.
                if (lineBuf.Length > 0 && lines.Count < lineLimit)
                {
                    TryAddLine(lines, lineBuf.ToString(), ref totalChars);
                }

            Done:
                if (lines.Count > 0)
                    _bus.Emit("SERIAL_RX", new { port = normalized, lines });

                return JsonSerializer.Serialize(lines);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or TimeoutException or UnauthorizedAccessException)
            {
                CloseUnsafe(normalized, emitEvent: true);
                return $"ERR_SERIAL_IO: Read failed on {normalized} (port closed): {ex.Message}";
            }
        }
    }

    public string Flush(string portName, int quietMs = 100, CancellationToken cancellationToken = default)
    {
        if (!_cfg.Enabled) return "ERR_SERIAL_DISABLED";

        var normalized = NormalizePort(portName);
        if (string.IsNullOrEmpty(normalized)) return "ERR_SERIAL_PORT_NOT_ALLOWED: Invalid port name.";

        var quiet = Math.Clamp(quietMs, 20, 5_000);

        lock (_sync)
        {
            if (!_openPorts.TryGetValue(normalized, out var sp) || !sp.IsOpen)
                return $"ERR_SERIAL_PORT_CLOSED: {normalized} is not open.";

            var discarded = 0;
            var rawBuf = new byte[4096];
            var sw = Stopwatch.StartNew();
            var lastByteAtMs = sw.ElapsedMilliseconds;

            try
            {
                while (sw.ElapsedMilliseconds < MaxFlushMs)
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    var available = sp.BytesToRead;
                    if (available > 0)
                    {
                        var read = sp.Read(rawBuf, 0, Math.Min(available, rawBuf.Length));
                        discarded += read;
                        lastByteAtMs = sw.ElapsedMilliseconds;
                    }
                    else
                    {
                        if (sw.ElapsedMilliseconds - lastByteAtMs >= quiet)
                            return $"OK: Flushed {discarded} bytes on {normalized} (quiet for {quiet}ms).";
                        SleepInterruptible(5, cancellationToken);
                    }
                }

                return $"OK: Flushed {discarded} bytes on {normalized} (hit {MaxFlushMs}ms safety cap).";
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or TimeoutException or UnauthorizedAccessException)
            {
                CloseUnsafe(normalized, emitEvent: true);
                return $"ERR_SERIAL_IO: Flush failed on {normalized} (port closed): {ex.Message}";
            }
        }
    }

    public string Reset(string portName, int pulseMs = 100, CancellationToken cancellationToken = default)
    {
        if (!_cfg.Enabled) return "ERR_SERIAL_DISABLED";
        if (!_txArmed) return "ERR_SERIAL_TX_NOT_ARMED: Global TxArmed is false.";

        var normalized = NormalizePort(portName);
        if (string.IsNullOrEmpty(normalized)) return "ERR_SERIAL_PORT_NOT_ALLOWED: Invalid port name.";

        var pulse = Math.Clamp(pulseMs, 50, 1_000);

        lock (_sync)
        {
            if (!_openPorts.TryGetValue(normalized, out var sp) || !sp.IsOpen)
                return $"ERR_SERIAL_PORT_CLOSED: {normalized} is not open.";

            try
            {
                sp.DtrEnable = true;
                try
                {
                    SleepInterruptible(pulse, cancellationToken);
                }
                finally
                {
                    sp.DtrEnable = false;
                }

                var label = $"<DTR_RESET {pulse}ms>";
                _bus.Emit("SERIAL_TX", new { port = normalized, text = label, line = label, bytes = 0 });
                return $"OK: Reset pulse sent on {normalized} ({pulse}ms). Follow with SerialDelay (1500-2500ms) and SerialFlush before sending commands.";
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException)
            {
                CloseUnsafe(normalized, emitEvent: true);
                return $"ERR_SERIAL_IO: Reset failed on {normalized} (port closed): {ex.Message}";
            }
        }
    }

    public void TriggerEmergencyStop()
    {
        SetTxArmed(false);
        var cmd = string.IsNullOrWhiteSpace(_cfg.EstopCommand) ? "M112" : _cfg.EstopCommand.TrimEnd('\r', '\n');
        var payload = cmd + "\r\n";

        lock (_sync)
        {
            foreach (var (port, sp) in _openPorts.ToList())
            {
                try
                {
                    if (sp.IsOpen)
                    {
                        sp.Write(payload);
                        var label = $"[ESTOP] {cmd}";
                        _bus.Emit("SERIAL_TX", new { port, text = label, line = label, bytes = payload.Length });
                    }
                }
                catch
                {
                    CloseUnsafe(port, emitEvent: true);
                }
            }
        }

        _bus.Emit("ESTOP_TRIGGERED", new { utc = DateTimeOffset.UtcNow });
    }

    public void BroadcastEmergencyStop() => TriggerEmergencyStop();

    private bool CloseUnsafe(string normalizedPort, bool emitEvent)
    {
        if (!_openPorts.Remove(normalizedPort, out var sp))
            return false;

        try { if (sp.IsOpen) sp.Close(); } catch { }
        try { sp.Dispose(); } catch { }

        if (emitEvent)
            _bus.Emit("PORT_STATUS", new { port = normalizedPort, open = false, baudRate = 0 });

        return true;
    }

    private bool IsPortAllowed(string normalizedPort) =>
        _cfg.AllowedPorts.Count == 0 ||
        _cfg.AllowedPorts.Contains(normalizedPort, StringComparer.OrdinalIgnoreCase);

    private static string NormalizePort(string? portName) =>
        string.IsNullOrWhiteSpace(portName) ? string.Empty : portName.Trim().ToUpperInvariant();

    private static bool IsPurePrintableAscii(string text)
    {
        foreach (var ch in text)
        {
            if (ch != '\t' && (ch < 0x20 || ch > 0x7E))
                return false;
        }
        return true;
    }

    private static bool TryAddLine(List<string> lines, string line, ref int totalChars)
    {
        var added = line.Length + 4; // quotes, comma, escape buffer
        if (totalChars + added > MaxReadInlineChars && lines.Count > 0)
            return false;

        lines.Add(line);
        totalChars += added;
        return true;
    }

    private static void SleepInterruptible(int milliseconds, CancellationToken cancellationToken)
    {
        if (milliseconds <= 0)
            return;

        if (cancellationToken.CanBeCanceled)
        {
            if (cancellationToken.WaitHandle.WaitOne(milliseconds))
                cancellationToken.ThrowIfCancellationRequested();
        }
        else
        {
            Thread.Sleep(milliseconds);
        }
    }

    private static bool IsBluetoothPort(string normalizedPort)
    {
        var nonBt = QueryNonBluetoothPorts();
        return !nonBt.Any(p => p.Port.Equals(normalizedPort, StringComparison.OrdinalIgnoreCase))
               && SerialPort.GetPortNames().Any(p => p.Equals(normalizedPort, StringComparison.OrdinalIgnoreCase));
    }

    private static List<(string Port, string Description)> QueryNonBluetoothPorts()
    {
        var results = new List<(string Port, string Description)>();

        try
        {
            using var searcher = new ManagementObjectSearcher(
                "SELECT Name, DeviceID FROM Win32_PnPEntity WHERE Name LIKE '%(COM%'");
            using var collection = searcher.Get();

            foreach (var obj in collection)
            {
                using (obj)
                {
                    var name = obj["Name"]?.ToString() ?? string.Empty;
                    var deviceId = obj["DeviceID"]?.ToString() ?? string.Empty;

                    // Exclude Bluetooth virtual COM ports by both friendly name and PnP enumerator.
                    if (name.Contains("Bluetooth", StringComparison.OrdinalIgnoreCase) ||
                        deviceId.StartsWith("BTHENUM\\", StringComparison.OrdinalIgnoreCase) ||
                        deviceId.StartsWith("BTH\\", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    var match = ComPortRegex.Match(name);
                    if (!match.Success) continue;

                    var port = match.Groups[1].Value.ToUpperInvariant();
                    if (!results.Any(r => r.Port.Equals(port, StringComparison.OrdinalIgnoreCase)))
                        results.Add((port, name));
                }
            }
        }
        catch
        {
            // Fallback if WMI is unavailable: return raw ports without description.
            foreach (var p in SerialPort.GetPortNames())
            {
                var upper = p.ToUpperInvariant();
                if (!results.Any(r => r.Port.Equals(upper, StringComparison.OrdinalIgnoreCase)))
                    results.Add((upper, upper));
            }
        }

        return results;
    }

    public void Dispose()
    {
        lock (_sync)
        {
            foreach (var port in _openPorts.Keys.ToList())
                CloseUnsafe(port, emitEvent: false);
        }
    }
}
