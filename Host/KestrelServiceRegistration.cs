using Kestrel.Agent;
using Kestrel.Chrono;
using Kestrel.Comms;
using Kestrel.Config;
using Kestrel.Documents;
using Kestrel.Hardware;
using Kestrel.Memory;
using Kestrel.Telemetry;
using Kestrel.Tools;
using Microsoft.Extensions.DependencyInjection;

namespace Kestrel.Host;

public static class KestrelServiceRegistration
{
    public static ServiceProvider BuildServiceProvider(string[] startupArgs)
    {
        var services = new ServiceCollection();

        var agentRoot = KestrelConfigLoader.ResolveAgentRoot(startupArgs);
        var loadedConfig = KestrelConfigLoader.LoadOrCreate(agentDirArg: agentRoot);
        services.AddSingleton(loadedConfig);

        // Telemetry bus (buffered until WebView2 finishes loading)
        services.AddSingleton<WebViewTelemetryBus>();
        services.AddSingleton<ITelemetryBus>(sp => sp.GetRequiredService<WebViewTelemetryBus>());

        // Domain services
        services.AddSingleton<SandboxFileSystem>();
        services.AddSingleton<AgentMemoryModule>();
        services.AddSingleton<AgentIdentityModule>();
        services.AddSingleton<MailSecurityFilter>();
        services.AddSingleton<KestrelMailTools>();
        services.AddSingleton<DocumentRenderService>();
        services.AddSingleton<NamedPipeIpcClient>();
        services.AddSingleton<OpticsService>();
        services.AddSingleton<SleepController>();
        services.AddSingleton<SerialNodeManager>();

        // Flat partial-class tool catalog + local CLI MCP servers
        services.AddSingleton<McpToolManager>();
        services.AddSingleton<AgentTools>();

        // Agent loop & orchestration
        services.AddSingleton<WakeTokenTracker>();
        services.AddSingleton<PlannerClientFactory>();
        services.AddSingleton<AgentLoopEngine>();
        services.AddSingleton<KestrelRuntimeHost>();

        // WPF face window
        services.AddSingleton<MainWindow>();

        return services.BuildServiceProvider();
    }
}
