using System.Text.Json;
using Kestrel.Agent;
using Kestrel.Chrono;
using Kestrel.Comms;
using Kestrel.Config;
using Kestrel.Documents;
using Kestrel.Hardware;
using Kestrel.Memory;
using Kestrel.Telemetry;
using Microsoft.Extensions.AI;

namespace Kestrel.Tools;

/// <summary>
/// Central, flat catalog of synchronous agent tools grouped across partial class files.
/// To add a new tool capability (e.g., Arduino serial or lab instrumentation),
/// add a partial file under Tools/ and append the method to _tools below.
/// </summary>
public sealed partial class AgentTools
{
    private readonly LoadedConfig _config;
    private readonly SandboxFileSystem _fs;
    private readonly AgentMemoryModule _memory;
    private readonly SleepController _chrono;
    private readonly KestrelMailTools _mail;
    private readonly DocumentRenderService _documents;
    private readonly NamedPipeIpcClient _ipc;
    private readonly OpticsService _optics;
    private readonly SerialNodeManager _serial;
    private readonly McpToolManager _mcp;
    private readonly PlannerClientFactory _plannerFactory;
    private readonly WakeTokenTracker _tokens;
    private readonly ITelemetryBus _bus;

    private static readonly HashSet<string> WrapUpAllowedToolNames = new(StringComparer.OrdinalIgnoreCase)
    {
        nameof(WriteFile),
        nameof(AppendFile),
        nameof(EditFile),
        nameof(SetState),
        nameof(WriteJournalEntry),
        nameof(Comment),
        nameof(RenderDocument),
        nameof(ZipFiles),
        nameof(SendEmail),
        nameof(EnterSleep)
    };

    private readonly List<AITool> _tools;
    private readonly List<AITool> _wrapUpTools;
    private readonly Dictionary<string, AIFunction> _byName = new(StringComparer.OrdinalIgnoreCase);

    public IReadOnlyList<AITool> All => _tools;
    public IReadOnlyList<AITool> WrapUpOnly => _wrapUpTools;
    public bool IsAllowedDuringWrapUp(string toolName) => WrapUpAllowedToolNames.Contains(toolName);

    public AgentTools(
        LoadedConfig config,
        SandboxFileSystem fs,
        AgentMemoryModule memory,
        SleepController chrono,
        KestrelMailTools mail,
        DocumentRenderService documents,
        NamedPipeIpcClient ipc,
        OpticsService optics,
        SerialNodeManager serial,
        McpToolManager mcp,
        PlannerClientFactory plannerFactory,
        WakeTokenTracker tokens,
        ITelemetryBus bus)
    {
        _config = config;
        _fs = fs;
        _memory = memory;
        _chrono = chrono;
        _mail = mail;
        _documents = documents;
        _ipc = ipc;
        _optics = optics;
        _serial = serial;
        _mcp = mcp;
        _plannerFactory = plannerFactory;
        _tokens = tokens;
        _bus = bus;

        _tools =
        [
            AIFunctionFactory.Create(Comment),
            AIFunctionFactory.Create(SetState),
            AIFunctionFactory.Create(GetAllState),
            AIFunctionFactory.Create(WriteJournalEntry),
            AIFunctionFactory.Create(ReadJournalEntries),
            AIFunctionFactory.Create(GetEnvironmentInfo),
            AIFunctionFactory.Create(ReadFile),
            AIFunctionFactory.Create(WriteFile),
            AIFunctionFactory.Create(AppendFile),
            AIFunctionFactory.Create(ListFiles),
            AIFunctionFactory.Create(InspectFile),
            AIFunctionFactory.Create(CopyFile),
            AIFunctionFactory.Create(MoveFile),
            AIFunctionFactory.Create(CreateDirectory),
            AIFunctionFactory.Create(MoveDirectory),
            AIFunctionFactory.Create(DeleteDirectory),
            AIFunctionFactory.Create(DeleteFile),
            AIFunctionFactory.Create(EditFile),
            AIFunctionFactory.Create(SearchFiles),
            AIFunctionFactory.Create(ZipFiles),
            AIFunctionFactory.Create(UnzipFile),
            AIFunctionFactory.Create(CaptureSnapshot),
            AIFunctionFactory.Create(InspectImage),
            AIFunctionFactory.Create(EditImage),
            AIFunctionFactory.Create(GetPdfInfo),
            AIFunctionFactory.Create(ReadPdfPages),
            AIFunctionFactory.Create(SearchPdf),
            AIFunctionFactory.Create(InspectPdfPage),
            AIFunctionFactory.Create(RenderDocument),
            AIFunctionFactory.Create(HttpGet),
            AIFunctionFactory.Create(HttpPost),
            AIFunctionFactory.Create(HttpPut),
            AIFunctionFactory.Create(FetchInbox),
            AIFunctionFactory.Create(SendEmail),
            AIFunctionFactory.Create(PipeTransact),
            AIFunctionFactory.Create(SerialListPorts),
            AIFunctionFactory.Create(SerialOpen),
            AIFunctionFactory.Create(SerialClose),
            AIFunctionFactory.Create(SerialWrite),
            AIFunctionFactory.Create(SerialDelay),
            AIFunctionFactory.Create(SerialRead),
            AIFunctionFactory.Create(SerialFlush),
            AIFunctionFactory.Create(SerialReset),
            AIFunctionFactory.Create(EnterSleep),
        ];

        _tools.AddRange(_mcp.Tools);

        _wrapUpTools = _tools
            .Where(t => t is AIFunction fn && WrapUpAllowedToolNames.Contains(fn.Name))
            .ToList();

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
