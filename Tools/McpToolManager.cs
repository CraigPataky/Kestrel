using System.IO;
using System.Text;
using System.Text.Json;
using Kestrel.Memory;
using Kestrel.Telemetry;
using Microsoft.Extensions.AI;
using ModelContextProtocol.Client;

namespace Kestrel.Tools;

/// <summary>
/// Loads local CLI (stdio) MCP servers configured in system/mcp.json using the standard
/// "mcpServers" schema and surfaces their tools as prefixed Microsoft.Extensions.AI functions.
/// </summary>
public sealed class McpToolManager : IDisposable
{
    private const int StartupTimeoutSeconds = 20;
    private const int ToolCallTimeoutSeconds = 60;
    private const int MaxMcpOutputChars = 16_000;

    private readonly SandboxFileSystem _fs;
    private readonly ITelemetryBus _bus;
    private readonly List<McpClient> _clients = [];
    private readonly List<AIFunction> _tools = [];
    private readonly HashSet<string> _usedNames = new(StringComparer.OrdinalIgnoreCase);
    private bool _disposed;

    public IReadOnlyList<AIFunction> Tools => _tools;

    public McpToolManager(SandboxFileSystem fs, ITelemetryBus bus)
    {
        _fs = fs;
        _bus = bus;

        EnsureSeeded();
        LoadConfiguredServers();
    }

    private string ConfigFilePath => _fs.ResolveSafePath(SandboxFileSystem.McpConfigRelativePath);

    private void EnsureSeeded()
    {
        var path = ConfigFilePath;
        if (File.Exists(path))
            return;

        System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
        const string starterJson = """
            {
              "mcpServers": {}
            }
            """;
        File.WriteAllText(path, starterJson + Environment.NewLine, Encoding.UTF8);
    }

    private void LoadConfiguredServers()
    {
        List<McpServerSpec> specs;
        try
        {
            specs = ParseServerSpecs(ConfigFilePath);
        }
        catch (Exception ex)
        {
            _bus.Emit("MCP_SERVER_ERROR", new
            {
                server = "(config)",
                error = $"Failed to parse {SandboxFileSystem.McpConfigRelativePath}: {ex.Message}"
            });
            return;
        }

        foreach (var spec in specs)
        {
            if (spec.Disabled)
                continue;

            try
            {
                ConnectServer(spec);
            }
            catch (Exception ex)
            {
                _bus.Emit("MCP_SERVER_ERROR", new
                {
                    server = spec.Name,
                    command = spec.Command,
                    error = ex.Message
                });
            }
        }
    }

    private void ConnectServer(McpServerSpec spec)
    {
        var (resolvedCommand, resolvedArgs) = ResolveWindowsShimIfNeeded(spec.Command, spec.Args);

        var transportOptions = new StdioClientTransportOptions
        {
            Name = spec.Name,
            Command = resolvedCommand,
            Arguments = resolvedArgs,
            WorkingDirectory = string.IsNullOrWhiteSpace(spec.WorkingDirectory) ? _fs.RootPath : spec.WorkingDirectory,
            InheritEnvironmentVariables = spec.InheritEnvironmentVariables
        };

        if (spec.Env.Count > 0)
        {
            transportOptions.EnvironmentVariables = new Dictionary<string, string?>(spec.Env, StringComparer.OrdinalIgnoreCase);
        }

        var transport = new StdioClientTransport(transportOptions);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(StartupTimeoutSeconds));
        var client = McpClient.CreateAsync(transport, cancellationToken: cts.Token).GetAwaiter().GetResult();

        try
        {
            var discovered = client.ListToolsAsync(cancellationToken: cts.Token).AsTask().GetAwaiter().GetResult();
            var addedNames = new List<string>();

            foreach (var rawTool in discovered)
            {
                if (spec.IncludeTools.Count > 0 && !spec.IncludeTools.Contains(rawTool.Name))
                    continue;

                if (spec.ExcludeTools.Contains(rawTool.Name))
                    continue;

                var exposedName = BuildUniqueToolName(spec.Name, rawTool.Name);
                var wrapped = new McpPrefixedFunction(rawTool, exposedName, spec.Name);
                _tools.Add(wrapped);
                addedNames.Add(exposedName);
            }

            _clients.Add(client);
            _bus.Emit("MCP_SERVER_LOADED", new
            {
                server = spec.Name,
                command = spec.Command,
                toolCount = addedNames.Count,
                tools = addedNames
            });
        }
        catch
        {
            try
            {
                client.DisposeAsync().AsTask().Wait(TimeSpan.FromSeconds(3));
            }
            catch
            {
            }
            throw;
        }
    }

    private string BuildUniqueToolName(string serverName, string toolName)
    {
        var cleanServer = SanitizeToken(serverName);
        var cleanTool = SanitizeToken(toolName);
        var candidate = $"mcp_{cleanServer}_{cleanTool}";
        if (candidate.Length > 64)
            candidate = candidate[..64].TrimEnd('_');

        var unique = candidate;
        int suffix = 2;
        while (!_usedNames.Add(unique))
        {
            var tag = $"_{suffix++}";
            var prefixLen = Math.Max(1, 64 - tag.Length);
            unique = (candidate.Length > prefixLen ? candidate[..prefixLen] : candidate) + tag;
        }

        return unique;
    }

    private static string SanitizeToken(string value)
    {
        var sb = new StringBuilder(value.Length);
        foreach (var ch in value)
        {
            if (char.IsAsciiLetterOrDigit(ch) || ch == '_' || ch == '-')
                sb.Append(ch);
            else
                sb.Append('_');
        }

        var cleaned = sb.ToString().Trim('_');
        return string.IsNullOrEmpty(cleaned) ? "tool" : cleaned;
    }

    private static (string Command, IList<string> Args) ResolveWindowsShimIfNeeded(string command, IReadOnlyList<string> args)
    {
        if (!OperatingSystem.IsWindows())
            return (command, [.. args]);

        var trimmed = command.Trim();
        var ext = System.IO.Path.GetExtension(trimmed);

        if (ext.Equals(".cmd", StringComparison.OrdinalIgnoreCase) ||
            ext.Equals(".bat", StringComparison.OrdinalIgnoreCase))
        {
            return ("cmd.exe", ["/c", trimmed, .. args]);
        }

        if (!string.IsNullOrEmpty(ext) ||
            trimmed.Equals("cmd", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals("cmd.exe", StringComparison.OrdinalIgnoreCase))
        {
            return (trimmed, [.. args]);
        }

        var pathVar = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        foreach (var dir in pathVar.Split(System.IO.Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                var exeCandidate = System.IO.Path.Combine(dir.Trim(), trimmed + ".exe");
                if (File.Exists(exeCandidate))
                    return (trimmed, [.. args]);

                var cmdCandidate = System.IO.Path.Combine(dir.Trim(), trimmed + ".cmd");
                if (File.Exists(cmdCandidate))
                    return ("cmd.exe", ["/c", trimmed, .. args]);

                var batCandidate = System.IO.Path.Combine(dir.Trim(), trimmed + ".bat");
                if (File.Exists(batCandidate))
                    return ("cmd.exe", ["/c", trimmed, .. args]);
            }
            catch
            {
            }
        }

        return (trimmed, [.. args]);
    }

    private static List<McpServerSpec> ParseServerSpecs(string configPath)
    {
        var json = File.ReadAllText(configPath);
        using var doc = JsonDocument.Parse(json, new JsonDocumentOptions
        {
            CommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true
        });

        var result = new List<McpServerSpec>();
        if (doc.RootElement.ValueKind != JsonValueKind.Object)
            return result;

        if (!doc.RootElement.TryGetProperty("mcpServers", out var serversEl) ||
            serversEl.ValueKind != JsonValueKind.Object)
        {
            return result;
        }

        foreach (var prop in serversEl.EnumerateObject())
        {
            if (prop.Value.ValueKind != JsonValueKind.Object)
                continue;

            var obj = prop.Value;
            var disabled = obj.TryGetProperty("disabled", out var disEl) && disEl.ValueKind == JsonValueKind.True;
            if (!disabled && obj.TryGetProperty("enabled", out var enEl) && enEl.ValueKind == JsonValueKind.False)
                disabled = true;

            var command = obj.TryGetProperty("command", out var cmdEl) && cmdEl.ValueKind == JsonValueKind.String
                ? cmdEl.GetString()?.Trim() ?? string.Empty
                : string.Empty;

            if (string.IsNullOrWhiteSpace(command))
                continue;

            var args = new List<string>();
            if (obj.TryGetProperty("args", out var argsEl) && argsEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in argsEl.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.String)
                    {
                        var val = item.GetString();
                        if (val is not null)
                            args.Add(val);
                    }
                    else
                    {
                        args.Add(item.ToString());
                    }
                }
            }

            var env = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
            if (obj.TryGetProperty("env", out var envEl) && envEl.ValueKind == JsonValueKind.Object)
            {
                foreach (var envProp in envEl.EnumerateObject())
                {
                    env[envProp.Name] = envProp.Value.ValueKind switch
                    {
                        JsonValueKind.String => envProp.Value.GetString(),
                        JsonValueKind.Null => null,
                        _ => envProp.Value.ToString()
                    };
                }
            }

            string? cwd = null;
            if (obj.TryGetProperty("cwd", out var cwdEl) && cwdEl.ValueKind == JsonValueKind.String)
                cwd = cwdEl.GetString()?.Trim();
            else if (obj.TryGetProperty("workingDirectory", out var wdEl) && wdEl.ValueKind == JsonValueKind.String)
                cwd = wdEl.GetString()?.Trim();

            var inheritEnv = true;
            if (obj.TryGetProperty("inheritEnvironmentVariables", out var inhEl) && inhEl.ValueKind is JsonValueKind.True or JsonValueKind.False)
                inheritEnv = inhEl.GetBoolean();
            else if (obj.TryGetProperty("inheritEnv", out var inhShortEl) && inhShortEl.ValueKind is JsonValueKind.True or JsonValueKind.False)
                inheritEnv = inhShortEl.GetBoolean();

            var includeTools = ReadStringSet(obj, "includeTools", "enabledTools");
            var excludeTools = ReadStringSet(obj, "excludeTools", "disabledTools");

            result.Add(new McpServerSpec(
                prop.Name,
                command,
                args,
                env,
                cwd,
                disabled,
                inheritEnv,
                includeTools,
                excludeTools));
        }

        return result;
    }

    private static HashSet<string> ReadStringSet(JsonElement obj, params string[] names)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in names)
        {
            if (!obj.TryGetProperty(name, out var arrEl) || arrEl.ValueKind != JsonValueKind.Array)
                continue;

            foreach (var item in arrEl.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String)
                {
                    var s = item.GetString()?.Trim();
                    if (!string.IsNullOrWhiteSpace(s))
                        set.Add(s);
                }
            }
        }
        return set;
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;

        foreach (var client in _clients)
        {
            try
            {
                client.DisposeAsync().AsTask().Wait(TimeSpan.FromSeconds(3));
            }
            catch
            {
            }
        }
        _clients.Clear();
    }

    private sealed record McpServerSpec(
        string Name,
        string Command,
        List<string> Args,
        Dictionary<string, string?> Env,
        string? WorkingDirectory,
        bool Disabled,
        bool InheritEnvironmentVariables,
        HashSet<string> IncludeTools,
        HashSet<string> ExcludeTools);

    private sealed class McpPrefixedFunction : DelegatingAIFunction
    {
        private readonly string _name;
        private readonly string _description;

        public McpPrefixedFunction(AIFunction innerFunction, string exposedName, string serverName)
            : base(innerFunction)
        {
            _name = exposedName;
            var baseDesc = string.IsNullOrWhiteSpace(innerFunction.Description)
                ? $"Tool '{innerFunction.Name}' provided by MCP server '{serverName}'."
                : innerFunction.Description.Trim();
            _description = $"[MCP:{serverName}] {baseDesc}";
        }

        public override string Name => _name;
        public override string Description => _description;

        protected override async ValueTask<object?> InvokeCoreAsync(
            AIFunctionArguments arguments,
            CancellationToken cancellationToken)
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(ToolCallTimeoutSeconds));

            var raw = await base.InvokeCoreAsync(arguments, timeoutCts.Token).ConfigureAwait(false);
            return FormatBoundedOutput(raw);
        }

        private static string FormatBoundedOutput(object? raw)
        {
            string text;
            switch (raw)
            {
                case null:
                    return "OK";
                case string s:
                    text = s;
                    break;
                case JsonElement el:
                    text = ExtractFromJsonElement(el);
                    break;
                default:
                    text = JsonSerializer.Serialize(raw);
                    break;
            }

            if (text.Length > MaxMcpOutputChars)
            {
                return text[..MaxMcpOutputChars] +
                       $"\n\n...[TRUNCATED MCP output at {MaxMcpOutputChars} chars]";
            }

            return text;
        }

        private static string ExtractFromJsonElement(JsonElement el)
        {
            if (el.ValueKind == JsonValueKind.Object &&
                el.TryGetProperty("content", out var contentEl) &&
                contentEl.ValueKind == JsonValueKind.Array)
            {
                var isError = el.TryGetProperty("isError", out var errEl) && errEl.ValueKind == JsonValueKind.True;
                var parts = new List<string>();

                foreach (var item in contentEl.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.Object &&
                        item.TryGetProperty("text", out var textEl) &&
                        textEl.ValueKind == JsonValueKind.String)
                    {
                        var partText = textEl.GetString();
                        if (!string.IsNullOrEmpty(partText))
                            parts.Add(partText);
                    }
                    else
                    {
                        parts.Add(item.GetRawText());
                    }
                }

                if (parts.Count > 0)
                {
                    var joined = string.Join("\n", parts);
                    return isError ? $"ERR_MCP_TOOL: {joined}" : joined;
                }
            }

            return el.GetRawText();
        }
    }
}