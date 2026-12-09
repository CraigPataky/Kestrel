using System.Text.Json;
using Kestrel.Agent;
using Kestrel.Chrono;
using Kestrel.Hardware;
using Kestrel.Memory;
using Kestrel.Telemetry;
using Microsoft.Extensions.AI;
using Kestrel.Config;
using Tomlyn;

namespace Kestrel.Tools;



/// <summary>
/// Central, flat catalog of synchronous agent tools grouped across partial class files.
/// To add a new tool capability (e.g., Arduino serial or lab instrumentation),
/// add a partial file under Tools/ and append the method to _tools below.
/// </summary>
public sealed partial class AgentTools
{
    private readonly SandboxFileSystem _fs;
    private readonly AgentMemoryModule _memory;
    private readonly SleepController _chrono;
    private readonly OpticsService _optics;
    private readonly PlannerClientFactory _plannerFactory;
    private readonly ITelemetryBus _bus;
    private readonly SerialNodeManager _serial;

    private readonly LoadedConfig _config;

    private readonly List<AITool> _tools;
    private readonly Dictionary<string, AIFunction> _byName = new(StringComparer.OrdinalIgnoreCase);

    public IReadOnlyList<AITool> All => _tools;

    public AgentTools(
        SerialNodeManager serial,
        LoadedConfig config,
        SandboxFileSystem fs,
        AgentMemoryModule memory,
        SleepController chrono,
        OpticsService optics,
        PlannerClientFactory plannerFactory,
        ITelemetryBus bus)
    {
        _serial = serial;
        _config = config;
        _fs = fs;
        _memory = memory;
        _chrono = chrono;
        _optics = optics;
        _plannerFactory = plannerFactory;
        _bus = bus;

        _tools =
        [
            AIFunctionFactory.Create(Comment),
            AIFunctionFactory.Create(SetState),
            AIFunctionFactory.Create(GetAllState),
            
            AIFunctionFactory.Create(GetEnvironmentInfo),

            AIFunctionFactory.Create(WriteJournalEntry),
            AIFunctionFactory.Create(ReadJournalEntries),
            
            AIFunctionFactory.Create(ReadFile),
            AIFunctionFactory.Create(WriteFile),
            AIFunctionFactory.Create(ListFiles),
            AIFunctionFactory.Create(DeleteFile),
            AIFunctionFactory.Create(EditFile),
            AIFunctionFactory.Create(SearchFiles),

            AIFunctionFactory.Create(ZipFiles),
            AIFunctionFactory.Create(UnzipFile),

            AIFunctionFactory.Create(CaptureSnapshot),
            AIFunctionFactory.Create(InspectImage),
            
            AIFunctionFactory.Create(GetPdfInfo),
            AIFunctionFactory.Create(ReadPdfPages),
            AIFunctionFactory.Create(SearchPdf),
            AIFunctionFactory.Create(InspectPdfPage),
            
            AIFunctionFactory.Create(HttpGet),
            AIFunctionFactory.Create(HttpPost),
            AIFunctionFactory.Create(HttpPut),

            //TODO: Get and Send email
            
            //TODO: MCP Client (for lab instrumentation and other devices)

            //TODO: COMM tools (for serial ports)

            AIFunctionFactory.Create(EnterSleep)
        ]; 

        foreach (var tool in _tools)
        {
            if (tool is AIFunction fn)
                _byName[fn.Name] = fn;
        }
    }

    public string InvokeSynchronous(
        string toolName,
        IDictionary<string, object?>? arguments,
        CancellationToken cancellationToken)
    {
        if (!_byName.TryGetValue(toolName, out var fn))
            return $"ERR_UNKNOWN_TOOL: '{toolName}' is not registered.";

        var sw = ToolTrace.Call(_bus, fn.Name, arguments);
        try
        {
            var aiArgs = arguments is not null
                ? new AIFunctionArguments(arguments)
                : new AIFunctionArguments();

            var raw = fn.InvokeAsync(aiArgs, cancellationToken).AsTask().GetAwaiter().GetResult();
            var output = raw switch
            {
                null => "OK",
                string s => s,
                JsonElement el => el.GetRawText(),
                _ => JsonSerializer.Serialize(raw)
            };

            ToolTrace.Result(_bus, fn.Name, sw, output);
            return output;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            ToolTrace.Error(_bus, fn.Name, sw, ex);
            return $"ERR_TOOL_EXCEPTION [{fn.Name}]: {ex.Message}";
        }
    }
}
