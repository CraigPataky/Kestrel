using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace Kestrel.Tools;

public sealed partial class AgentTools
{
    [Description("Inspect agent callsign, active LLM provider/model and context limit, current local/UTC time, timezone, OS and machine details, RAM, sandbox disk space, available serial COM ports, network status, and hardware/REST/mail/IPC capability gates.")]
    public string GetEnvironmentInfo()
    {
        var nowLocal = DateTimeOffset.Now;
        var nowUtc = nowLocal.ToUniversalTime();

        var uptimeSeconds = 0.0;
        try
        {
            using var proc = Process.GetCurrentProcess();
            uptimeSeconds = Math.Round((nowUtc - proc.StartTime.ToUniversalTime()).TotalSeconds, 1);
        }
        catch
        {
        }

        var availablePorts = _serial.DiscoverPorts();
        var openPorts = _serial.GetOpenPortNames();

        var memoryInfo = ReadMemoryStats();
        var diskInfo = ReadSandboxVolumeStats();

        var payload = new
        {
            agent = new
            {
                callsign = _config.Options.System.Callsign,
                provider = _config.Options.Llm.Provider,
                model = _config.Options.Llm.Model,
                maxContextMessages = _config.Options.Llm.MaxContextMessages,
                maxContextTokens = _config.Options.Llm.MaxContextTokens,
                maxWakeTokens = _config.Options.Llm.MaxWakeTokens,
                wrapUpSteps = _config.Options.Llm.WrapUpSteps
            },
            time = new
            {
                local = nowLocal.ToString("yyyy-MM-dd HH:mm:ss zzz"),
                localIso = nowLocal.ToString("O"),
                utc = nowUtc.ToString("O"),
                timeZoneId = TimeZoneInfo.Local.Id,
                timeZoneName = TimeZoneInfo.Local.DisplayName,
                isDaylightSavingTime = TimeZoneInfo.Local.IsDaylightSavingTime(nowLocal),
                processUptimeSeconds = uptimeSeconds,
                systemUptimeHours = Math.Round(Environment.TickCount64 / 3_600_000.0, 2)
            },
            host = new
            {
                machineName = Environment.MachineName,
                os = RuntimeInformation.OSDescription,
                architecture = RuntimeInformation.OSArchitecture.ToString(),
                dotnetRuntime = RuntimeInformation.FrameworkDescription,
                cpuCount = Environment.ProcessorCount,
                networkAvailable = NetworkInterface.GetIsNetworkAvailable()
            },
            memory = memoryInfo,
            sandboxVolume = diskInfo,
            capabilities = new
            {
                chrono = new
                {
                    minSleepMinutes = _chrono.MinSleepMinutes,
                    maxSleepMinutes = _chrono.MaxSleepMinutes
                },
                serial = new
                {
                    enabled = _config.Options.Hardware.Serial.Enabled,
                    txArmed = _serial.TxArmed,
                    defaultBaud = _config.Options.Hardware.Serial.DefaultBaud,
                    allowedPorts = _config.Options.Hardware.Serial.AllowedPorts.Count == 0
                        ? (object)"ANY_NON_BLUETOOTH_PORT"
                        : _config.Options.Hardware.Serial.AllowedPorts,
                    availablePorts,
                    openPorts
                },
                optics = new
                {
                    enabled = _config.Options.Hardware.Optics.Enabled,
                    deviceIndex = _config.Options.Hardware.Optics.DeviceIndex,
                    hasLiveFrame = _optics.HasLiveFrame
                },
                rest = new
                {
                    enabled = _config.Options.Hardware.Rest.Enabled,
                    allowMutations = _config.Options.Hardware.Rest.AllowMutations,
                    timeoutSeconds = _config.Options.Hardware.Rest.TimeoutSeconds
                },
                mail = _mail.GetEnvironmentSummary(),
                ipc = new
                {
                    enabled = _config.Options.Hardware.Ipc.Enabled,
                    defaultReadTimeoutMs = _config.Options.Hardware.Ipc.DefaultReadTimeoutMs,
                    allowedPipes = _config.Options.Hardware.Ipc.AllowedPipes.Count == 0
                        ? (object)"ANY_VALID_PIPE"
                        : _config.Options.Hardware.Ipc.AllowedPipes
                }
            }
        };

        return JsonSerializer.Serialize(payload, new JsonSerializerOptions { WriteIndented = true });
    }

    private static object ReadMemoryStats()
    {
        var processWorkingSetMb = Math.Round(Environment.WorkingSet / (1024.0 * 1024.0), 1);

        var memStatus = new MemoryStatusEx();
        if (OperatingSystem.IsWindows() && GlobalMemoryStatusEx(memStatus))
        {
            return new
            {
                totalPhysicalMb = Math.Round(memStatus.ullTotalPhys / (1024.0 * 1024.0), 1),
                freePhysicalMb = Math.Round(memStatus.ullAvailPhys / (1024.0 * 1024.0), 1),
                memoryLoadPercent = memStatus.dwMemoryLoad,
                processWorkingSetMb
            };
        }

        var gcInfo = GC.GetGCMemoryInfo();
        return new
        {
            totalPhysicalMb = Math.Round(gcInfo.TotalAvailableMemoryBytes / (1024.0 * 1024.0), 1),
            freePhysicalMb = (double?)null,
            memoryLoadPercent = (uint?)null,
            processWorkingSetMb
        };
    }

    private object ReadSandboxVolumeStats()
    {
        try
        {
            var root = System.IO.Path.GetPathRoot(_fs.RootPath);
            if (!string.IsNullOrWhiteSpace(root))
            {
                var drive = new DriveInfo(root);
                if (drive.IsReady)
                {
                    const double gb = 1024.0 * 1024.0 * 1024.0;
                    return new
                    {
                        format = drive.DriveFormat,
                        freeBytes = drive.AvailableFreeSpace,
                        freeGb = Math.Round(drive.AvailableFreeSpace / gb, 2),
                        totalGb = Math.Round(drive.TotalSize / gb, 2)
                    };
                }
            }
        }
        catch
        {
        }

        return new
        {
            format = (string?)null,
            freeBytes = (long?)null,
            freeGb = (double?)null,
            totalGb = (double?)null
        };
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Auto, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalMemoryStatusEx([In, Out] MemoryStatusEx lpBuffer);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
    private sealed class MemoryStatusEx
    {
        public uint dwLength = (uint)Marshal.SizeOf<MemoryStatusEx>();
        public uint dwMemoryLoad;
        public ulong ullTotalPhys;
        public ulong ullAvailPhys;
        public ulong ullTotalPageFile;
        public ulong ullAvailPageFile;
        public ulong ullTotalVirtual;
        public ulong ullAvailVirtual;
        public ulong ullAvailExtendedVirtual;
    }
}
