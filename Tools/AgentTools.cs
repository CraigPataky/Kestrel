using System.Text.Json;
using Kestrel.Agent;
using Kestrel.Chrono;
using Kestrel.Comms;
using Kestrel.Config;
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
    private readonly OpticsService _optics;
    private readonly SerialNodeManager _serial;
    private readonly PlannerClientFactory _plannerFactory;
    private readonly ITelemetryBus _bus;
    private readonly McpToolManager _mcp;
    private readonly List<AITool> _tools;
    private readonly Dictionary<string, AIFunction> _byName = new(StringComparer.OrdinalIgnoreCase);

    public IReadOnlyList<AITool> All => _tools;

    public AgentTools(
        McpToolManager mcp,
        LoadedConfig config,
        SandboxFileSystem fs,
        AgentMemoryModule memory,
        SleepController chrono,
        KestrelMailTools mail,
        OpticsService optics,
        SerialNodeManager serial,
        PlannerClientFactory plannerFactory,
        ITelemetryBus bus)
    {
        _config = config;
        _fs = fs;
        _memory = memory;
        _chrono = chrono;
        _mail = mail;
        _optics = optics;
        _serial = serial;
        _plannerFactory = plannerFactory;
        _bus = bus;
        _mcp = mcp;

        //The agent's tool catalog is a flat list of all available tools, including those provided by the MCP.
        //We should not register more than around 35 tools, as the agent's reasoning may degrade with too many options.  The frontier models are
        //great but they are not perfect, and they can get confused with too many choices.  We should consider grouping tools by category and allowing the agent to select a category first, then a tool within that category.
        //TODO: Consider adding a "ToolCategory" property to AITool to allow the agent to group tools by category (e.g., FileSystem, Communication, Hardware, etc.).
        //TODO: Ask the AI if it is satisfied with its tools and descriptions for its intended
        //// persona and job function.  It is smart enough to assess that.  Always keep this as a TODO and actually do it from time to time.
        _tools =
        [
            //The agent can comment to the user or to itself, sort of like talking to oneself. This is useful for debugging, logging, and providing feedback to the user.
            AIFunctionFactory.Create(Comment),  //We might want to consider using piper or some other text-to-speech engine to allow the agent to speak its comments out loud, but for now we will just use text comments.
            
            //State management allows the agent to store and retrieve arbitrary key-value pairs in its persistent memory.
            //TODO: We should consider adding a "DeleteState" function to allow the agent to remove keys from its state.
            //TODO: We should consider adding a "GetStateKeys" function to allow the agent to list all keys in its state.
            //TODO: We should consider "ReadStateKeys" and "WriteStateKeys" functions to allow the agent to read and write multiple keys at once.
            AIFunctionFactory.Create(SetState),
            AIFunctionFactory.Create(GetAllState),
            
            //A journal provides a persistent, chronological record of events, observations, and actions taken by the agent.
            //The agent chooses what to write to the journal, and can read it back later for context or reflection.
            AIFunctionFactory.Create(WriteJournalEntry),
            AIFunctionFactory.Create(ReadJournalEntries),
            
            //Get information about the agent's environment, including OS, hardware, and configuration.
            AIFunctionFactory.Create(GetEnvironmentInfo),
            
            //File system operations for reading, writing, and managing files in the agent's sandbox.
            AIFunctionFactory.Create(ReadFile),
            AIFunctionFactory.Create(WriteFile),
            AIFunctionFactory.Create(ListFiles),
            AIFunctionFactory.Create(DeleteFile),
            AIFunctionFactory.Create(EditFile),
            AIFunctionFactory.Create(SearchFiles),
            
            //Compress and decompress files to save space and bandwidth.
            AIFunctionFactory.Create(ZipFiles),
            AIFunctionFactory.Create(UnzipFile),
            
            //Captre and inspect images from the agent's camera or other optical sensors.
            AIFunctionFactory.Create(CaptureSnapshot),
            AIFunctionFactory.Create(InspectImage),
            
            //Handle PDF files natively so we can read manuals, datasheets, and other reference material.
            AIFunctionFactory.Create(GetPdfInfo),
            AIFunctionFactory.Create(ReadPdfPages),
            AIFunctionFactory.Create(SearchPdf),
            AIFunctionFactory.Create(InspectPdfPage),
            
            //REST 
            AIFunctionFactory.Create(HttpGet),
            AIFunctionFactory.Create(HttpPost),
            AIFunctionFactory.Create(HttpPut),
            
            //Email
            AIFunctionFactory.Create(FetchInbox),
            AIFunctionFactory.Create(SendEmail),
            
            //TODO: Win32 named pipe IO
            
            //TODO: Serial port IO

            //We're done with this cycle!
            AIFunctionFactory.Create(EnterSleep),
        ];

        _tools.AddRange(_mcp.Tools);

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
