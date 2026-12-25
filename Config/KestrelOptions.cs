namespace Kestrel.Config;

public sealed class KestrelOptions
{
    public SystemOptions System { get; set; } = new();
    public LlmOptions Llm { get; set; } = new();
    public ChronoOptions Chrono { get; set; } = new();
    public CommsOptions Comms { get; set; } = new();
    public HardwareOptions Hardware { get; set; } = new();
    public List<AgentProfileOptions> Agents { get; set; } = new();
}

public sealed class SystemOptions
{
    public string Callsign { get; set; } = "KESTREL-01";
    public string SandboxRoot { get; set; } = @"C:\kestrel\agents\default";
    public bool EnableAudioSynth { get; set; } = true;
    public bool EnableCommentTts { get; set; } = false;
}

public sealed class LlmOptions
{
    public string Provider { get; set; } = "ollama";
    public string Endpoint { get; set; } = "http://localhost:11434";
    public string Model { get; set; } = "qwen2.5:14b";
    public string ApiKey { get; set; } = string.Empty;
    public string ApiKeyEnv { get; set; } = "KESTREL_LLM_KEY";
    public double Temperature { get; set; } = 0.2;
    public int MaxContextMessages { get; set; } = 40;
    public int MaxContextTokens { get; set; } = 45_000;
    public int MaxWakeTokens { get; set; } = 300_000;
    public int WrapUpSteps { get; set; } = 5;
}

public sealed class ChronoOptions
{
    public double MinSleepMinutes { get; set; } = 1.0;
    public double MaxSleepMinutes { get; set; } = 1440.0;
    public bool AutoResumeOnBoot { get; set; } = true;
}

public sealed class CommsOptions
{
    public MailOptions Mail { get; set; } = new();
}

public sealed class MailOptions
{
    public string SmtpHost { get; set; } = "127.0.0.1";
    public int SmtpPort { get; set; } = 587;
    public bool SmtpUseSsl { get; set; } = false;
    public string Pop3Host { get; set; } = "127.0.0.1";
    public int Pop3Port { get; set; } = 110;
    public bool Pop3UseSsl { get; set; } = false;
    public int MaxAttachmentMb { get; set; } = 25;
    public int PollIntervalSeconds { get; set; } = 30;
    public bool DeleteFromServerOnFetch { get; set; } = true;
    public string OperatorAddress { get; set; } = "operator@kestrel.local";
}

public sealed class HardwareOptions
{
    public SerialOptions Serial { get; set; } = new();
    public OpticsOptions Optics { get; set; } = new();
    public RestOptions Rest { get; set; } = new();
    public IpcOptions Ipc { get; set; } = new();
}

public sealed class SerialOptions
{
    public bool Enabled { get; set; } = true;
    public bool AllowTx { get; set; } = false;
    public int DefaultBaud { get; set; } = 9600;
    public string EstopCommand { get; set; } = "M112";
    public List<string> AllowedPorts { get; set; } = new();
    public List<string> AutoConnectPorts { get; set; } = new();
}

public sealed class OpticsOptions
{
    public bool Enabled { get; set; } = true;
    public int DeviceIndex { get; set; } = 0;
    public int PreviewFps { get; set; } = 10;
    public int CaptureWidth { get; set; } = 1280;
    public int CaptureHeight { get; set; } = 720;
}

public sealed class RestOptions
{
    public bool Enabled { get; set; } = true;
    public bool AllowMutations { get; set; } = false;
    public int TimeoutSeconds { get; set; } = 15;
}

public sealed class IpcOptions
{
    public bool Enabled { get; set; } = true;
    public int DefaultReadTimeoutMs { get; set; } = 10_000;
    public List<string> AllowedPipes { get; set; } = new();
}

public sealed class AgentProfileOptions
{
    public string Callsign { get; set; } = "KESTREL-CORE";
    public string Email { get; set; } = "core@kestrel.local";
    public string PasswordEnv { get; set; } = "KESTREL_CORE_PASS";
    public bool WakeOnSerial { get; set; } = true;
    public bool WakeOnUrgentMail { get; set; } = true;
}
