using Kestrel.Agent;
using Kestrel.Config;
using Kestrel.Hardware;
using Kestrel.Telemetry;

namespace Kestrel.Host;

/// <summary>
/// Coordinates explicit startup and orderly shutdown of Kestrel subsystems.
/// </summary>
public sealed class KestrelRuntimeHost : IDisposable
{
    private readonly LoadedConfig _config;
    private readonly ITelemetryBus _bus;
    private readonly OpticsService _optics;
    private readonly SerialNodeManager _serial;
    private readonly AgentLoopEngine _loop;
    private bool _started;

    public KestrelRuntimeHost(
        LoadedConfig config,
        ITelemetryBus bus,
        OpticsService optics,
        SerialNodeManager serial,
        AgentLoopEngine loop)
    {
        _config = config;
        _bus = bus;
        _optics = optics;
        _serial = serial;
        _loop = loop;
    }

    public void Start()
    {
        if (_started) return;
        _started = true;

        _bus.Emit("CONFIG_LOADED", new
        {
            path = _config.ConfigPath,
            sandboxRoot = _config.SandboxRootPath,
            minSleepMinutes = _config.Options.Chrono.MinSleepMinutes,
            maxSleepMinutes = _config.Options.Chrono.MaxSleepMinutes,
            autoResumeOnBoot = _config.Options.Chrono.AutoResumeOnBoot
        });

        _bus.Emit("TX_ARM_STATE", new { armed = _serial.TxArmed });

        _optics.Start();
        _loop.Initialize();
    }

    public void Dispose()
    {
        _loop.Dispose();
        _serial.Dispose();
        _optics.Dispose();
    }
}
