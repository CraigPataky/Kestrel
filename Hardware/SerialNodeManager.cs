using System.Collections.Concurrent;
using System.IO.Ports;
using System.Text.Json;
using Kestrel.Config;
using Kestrel.Telemetry;

namespace Kestrel.Hardware;

public sealed class SerialNodeManager : IDisposable
{
    private readonly SerialOptions _cfg;
    private readonly ITelemetryBus _bus;
    private readonly ConcurrentDictionary<string, SerialPort> _ports = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, ConcurrentQueue<string>> _rxBuffers = new(StringComparer.OrdinalIgnoreCase);

    public bool TxArmed { get; private set; }

    public SerialNodeManager(LoadedConfig config, ITelemetryBus bus)
    {
        _cfg = config.Options.Hardware.Serial;
        _bus = bus;
        TxArmed = _cfg.AllowTx;
    }

    public void SetTxArmed(bool armed)
    {
        TxArmed = armed;
        _bus.Emit("TX_ARM_STATE", new { armed });
    }

    public IReadOnlyList<string> GetOpenPortNames()
        => _ports
            .Where(kv => kv.Value.IsOpen)
            .Select(kv => kv.Key)
            .OrderBy(name => name, StringComparer.OrdinalIgnoreCase)
            .ToList();

    public string ListPorts()
    {
        const string tool = "SerialNodeManager.ListPorts";
        var sw = ToolTrace.Call(_bus, tool, null);
        try
        {
            var result = JsonSerializer.Serialize(SerialPort.GetPortNames());
            ToolTrace.Result(_bus, tool, sw, result);
            return result;
        }
        catch (Exception ex)
        {
            ToolTrace.Error(_bus, tool, sw, ex);
            throw;
        }
    }

    public string OpenPort(string portName, int baudRate = 0)
    {
        const string tool = "SerialNodeManager.OpenPort";
        var sw = ToolTrace.Call(_bus, tool, new { portName, baudRate });
        try
        {
            if (!_cfg.Enabled)
            {
                const string disabled = "ERR_SERIAL_DISABLED";
                ToolTrace.Result(_bus, tool, sw, disabled);
                return disabled;
            }

            if (_ports.ContainsKey(portName))
            {
                var already = $"PORT_ALREADY_OPEN: {portName}";
                ToolTrace.Result(_bus, tool, sw, already);
                return already;
            }

            var baud = baudRate > 0 ? baudRate : _cfg.DefaultBaud;
            var sp = new SerialPort(portName, baud) { NewLine = "\n", ReadTimeout = 500, WriteTimeout = 500 };
            var queue = _rxBuffers.GetOrAdd(portName, _ => new ConcurrentQueue<string>());

            sp.DataReceived += (_, _) =>
            {
                try
                {
                    while (sp.BytesToRead > 0)
                    {
                        var line = sp.ReadLine().Trim();
                        if (string.IsNullOrEmpty(line)) continue;
                        queue.Enqueue(line);
                        while (queue.Count > 500) queue.TryDequeue(out _);
                        _bus.Emit("SERIAL_RX", new { port = portName, line });
                    }
                }
                catch
                {
                }
            };

            sp.Open();
            _ports[portName] = sp;
            _bus.Emit("PORT_STATUS", new { port = portName, open = true, baud });
            var result = $"PORT_OPENED: {portName} @ {baud}";
            ToolTrace.Result(_bus, tool, sw, result);
            return result;
        }
        catch (Exception ex)
        {
            ToolTrace.Error(_bus, tool, sw, ex);
            throw;
        }
    }

    public string ReadSerial(string portName, int maxLines = 25)
    {
        const string tool = "SerialNodeManager.ReadSerial";
        var sw = ToolTrace.Call(_bus, tool, new { portName, maxLines });
        try
        {
            if (!_rxBuffers.TryGetValue(portName, out var queue))
            {
                ToolTrace.Result(_bus, tool, sw, "[]");
                return "[]";
            }
            var lines = new List<string>();
            while (lines.Count < maxLines && queue.TryDequeue(out var line)) lines.Add(line);
            var result = JsonSerializer.Serialize(lines);
            ToolTrace.Result(_bus, tool, sw, result);
            return result;
        }
        catch (Exception ex)
        {
            ToolTrace.Error(_bus, tool, sw, ex);
            throw;
        }
    }

    public string WriteSerial(string portName, string commandLine)
    {
        const string tool = "SerialNodeManager.WriteSerial";
        var sw = ToolTrace.Call(_bus, tool, new { portName, commandLine });
        try
        {
            if (!TxArmed)
            {
                const string safeLocked = "ERR_SERIAL_TX_SAFE_LOCKED: Operator must arm TX.";
                ToolTrace.Result(_bus, tool, sw, safeLocked);
                return safeLocked;
            }
            if (!_ports.TryGetValue(portName, out var sp) || !sp.IsOpen)
            {
                var closed = $"ERR_PORT_CLOSED: {portName}";
                ToolTrace.Result(_bus, tool, sw, closed);
                return closed;
            }

            var clean = commandLine.Trim();
            sp.WriteLine(clean);
            _bus.Emit("SERIAL_TX", new { port = portName, line = clean });
            var result = $"SERIAL_SENT [{portName}]: {clean}";
            ToolTrace.Result(_bus, tool, sw, result);
            return result;
        }
        catch (Exception ex)
        {
            ToolTrace.Error(_bus, tool, sw, ex);
            throw;
        }
    }

    public void TriggerEmergencyStop()
    {
        const string tool = "SerialNodeManager.TriggerEmergencyStop";
        var sw = ToolTrace.Call(_bus, tool, null);
        SetTxArmed(false);
        foreach (var (name, sp) in _ports)
        {
            try
            {
                if (sp.IsOpen)
                {
                    sp.WriteLine(_cfg.EstopCommand);
                    _bus.Emit("SERIAL_TX", new { port = name, line = $"[ESTOP] {_cfg.EstopCommand}" });
                }
            }
            catch
            {
            }
        }
        _bus.Emit("ESTOP_TRIGGERED", new { utc = DateTimeOffset.UtcNow });
        ToolTrace.Result(_bus, tool, sw, "ESTOP_TRIGGERED");
    }

    public void Dispose()
    {
        foreach (var sp in _ports.Values)
        {
            try
            {
                sp.Close();
                sp.Dispose();
            }
            catch
            {
            }
        }
        _ports.Clear();
    }
}
