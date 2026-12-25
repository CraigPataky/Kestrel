using Kestrel.Agent;
using Kestrel.Comms;
using Kestrel.Config;
using Kestrel.Hardware;
using Kestrel.Memory;
using Kestrel.Telemetry;

namespace Kestrel.Host;

/// <summary>
/// Coordinates explicit startup and orderly shutdown of Kestrel subsystems.
/// </summary>
public sealed class KestrelRuntimeHost : IDisposable
{
    private readonly LoadedConfig _config;
    private readonly ITelemetryBus _bus;
    private readonly AgentMemoryModule _memory;
    private readonly OpticsService _optics;
    private readonly SerialNodeManager _serial;
    private readonly KestrelMailTools _mail;
    private readonly AgentLoopEngine _loop;
    private bool _started;

    public KestrelRuntimeHost(
        LoadedConfig config,
        ITelemetryBus bus,
        AgentMemoryModule memory,
        OpticsService optics,
        SerialNodeManager serial,
        KestrelMailTools mail,
        AgentLoopEngine loop)
    {
        _config = config;
        _bus = bus;
        _memory = memory;
        _optics = optics;
        _serial = serial;
        _mail = mail;
        _loop = loop;
    }

    public void Start()
    {
        if (_started) return;
        _started = true;

        _bus.Emit("CONFIG_LOADED", new
        {
            callsign = _config.Options.System.Callsign,
            path = _config.ConfigPath,
            sandboxRoot = _config.SandboxRootPath,
            model = _config.Options.Llm.Model,
            provider = _config.Options.Llm.Provider,
            mailEnabled = _mail.IsSleepPollingEnabled(),
            mailPollMinutes = Math.Round(_mail.GetPollInterval().TotalMinutes, 2),
            minSleepMinutes = _config.Options.Chrono.MinSleepMinutes,
            maxSleepMinutes = _config.Options.Chrono.MaxSleepMinutes,
            autoResumeOnBoot = _config.Options.Chrono.AutoResumeOnBoot,
            commentTtsEnabled = _memory.CommentTtsEnabled
        });

        _bus.Emit("TX_ARM_STATE", new { armed = _serial.TxArmed });

        HelperProcessLauncher.LaunchConfiguredHelpers(_config.SandboxRootPath, _bus);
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
