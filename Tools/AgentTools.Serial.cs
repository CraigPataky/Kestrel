using System.ComponentModel;

namespace Kestrel.Tools;

public sealed partial class AgentTools
{
    [Description("List available non-Bluetooth COM ports on this machine, including description and whether each port is currently open.")]
    public string SerialListPorts() => _serial.ListPorts();

    [Description("Open a COM port with 8N1 ASCII framing (default 9600 baud). Multiple ports may stay open simultaneously and remain open across sleep/wake cycles. If this specific port is already open, it is closed and reopened.")]
    public string SerialOpen(
        [Description("COM port name, e.g., 'COM3'. Always discover ports with SerialListPorts first.")] string portName,
        [Description("Baud rate (default 9600; pass 0 to use configured default_baud).")] int baudRate = 9600)
        => _serial.Open(portName, baudRate);

    [Description("Close an open COM port. Safe to call if already closed.")]
    public string SerialClose(
        [Description("COM port name to close, e.g., 'COM3'.")] string portName)
        => _serial.Close(portName);

    [Description("Flushes stale receive data, validates pure printable ASCII, and writes text followed by CRLF to an open COM port. Requires global TxArmed. Follow with SerialDelay and SerialRead to collect the response.")]
    public string SerialWrite(
        [Description("Open COM port name, e.g., 'COM3'.")] string portName,
        [Description("Printable ASCII command text (CRLF is appended automatically).")] string text,
        [Description("Optional delay in milliseconds between each transmitted character (0 to 500).")] int charDelayMs = 0,
        CancellationToken cancellationToken = default)
        => _serial.Write(portName, text, charDelayMs, cancellationToken);

    [Description("Wait synchronously for a specified number of milliseconds to let a serial device process a command or finish booting.")]
    public string SerialDelay(
        [Description("Delay duration in milliseconds (1 to 30000).")] int milliseconds,
        CancellationToken cancellationToken = default)
    {
        var clamped = Math.Clamp(milliseconds, 1, 30_000);
        if (cancellationToken.CanBeCanceled)
        {
            if (cancellationToken.WaitHandle.WaitOne(clamped))
                cancellationToken.ThrowIfCancellationRequested();
        }
        else
        {
            Thread.Sleep(clamped);
        }

        return $"OK: Delayed {clamped}ms.";
    }

    [Description("Read lines from an open COM port until maxLines is reached or no new data arrives for idleTimeoutMs. Returns a JSON array of strings. Note: many serial devices echo sent commands, so the first returned line may be the exact command written by SerialWrite.")]
    public string SerialRead(
        [Description("Open COM port name, e.g., 'COM3'.")] string portName,
        [Description("Maximum number of lines to return (default 50).")] int maxLines = 50,
        [Description("Stop reading once the line is quiet for this many milliseconds (default 200).")] int idleTimeoutMs = 200,
        CancellationToken cancellationToken = default)
        => _serial.Read(portName, maxLines, idleTimeoutMs, cancellationToken);

    [Description("Read and discard incoming serial data until the line stays completely quiet for quietMs consecutive milliseconds.")]
    public string SerialFlush(
        [Description("Open COM port name, e.g., 'COM3'.")] string portName,
        [Description("Required consecutive quiet time in milliseconds (default 100).")] int quietMs = 100,
        CancellationToken cancellationToken = default)
        => _serial.Flush(portName, quietMs, cancellationToken);

    [Description("Pulse DTR on an open COM port to trigger an Arduino hardware reset. Requires global TxArmed. Follow with SerialDelay (1500-2500ms for bootloader startup) and SerialFlush before sending commands.")]
    public string SerialReset(
        [Description("Open COM port name, e.g., 'COM3'.")] string portName,
        [Description("DTR pulse duration in milliseconds (default 100, range 50 to 1000).")] int pulseMs = 100,
        CancellationToken cancellationToken = default)
        => _serial.Reset(portName, pulseMs, cancellationToken);
}
