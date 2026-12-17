using System.Diagnostics;
using System.IO;
using Kestrel.Telemetry;
using Tomlyn;
using Tomlyn.Model;

namespace Kestrel.Host;

/// <summary>
/// Seeds and launches operator-configured helper executables from system/helpers.toml
/// when Kestrel starts. Helpers are launched fire-and-forget and manage their own
/// single-instance / mutex / named-pipe server lifecycle.
/// </summary>
public static class HelperProcessLauncher
{
    public const string HelpersRelativePath = @"system\helpers.toml";

    private const string StarterToml = """
        # Kestrel Helper Launcher Configuration (Read/Write-Protected from Agent Tools)
        # Each [[helpers]] block launches one local program when Kestrel starts.
        # Helpers are fire-and-forget and responsible for their own single-instance
        # (mutex / named-pipe bind) lifecycle.
        #
        # Tips:
        # - Use single quotes '...' for Windows paths so backslashes do not need escaping.
        # - Set hidden = false while debugging a helper console; flip to true once stable.
        # - Use {AGENT_DIR} in args, path, or working_dir to reference this agent's folder.
        #
        # Example:
        #
        # [[helpers]]
        # name = "arduino_pipe_bridge"
        # enabled = true
        # hidden = false
        # path = 'C:\kestrel\helpers\ArduinoBridge\ArduinoBridge.exe'
        # args = '--pipe arduino_bench --port COM4 --baud 115200'
        #
        # [[helpers]]
        # name = "printer_spooler"
        # enabled = true
        # hidden = true
        # path = 'C:\kestrel\helpers\PrintSpooler\PrintSpooler.exe'
        # args = '--pipe kestrel_print --watch "{AGENT_DIR}\outbox"'
        """;

    public static void LaunchConfiguredHelpers(string agentRootPath, ITelemetryBus bus)
    {
        if (string.IsNullOrWhiteSpace(agentRootPath))
            return;

        var helpersPath = Path.Combine(agentRootPath, HelpersRelativePath);
        if (!File.Exists(helpersPath))
        {
            TrySeedStarterFile(helpersPath);
            return;
        }

        TomlTable root;
        try
        {
            var text = File.ReadAllText(helpersPath);
            root = TomlSerializer.Deserialize<TomlTable>(text) ?? new TomlTable();
        }
        catch (Exception ex)
        {
            bus.Emit("HELPER_ERROR", new
            {
                name = "helpers.toml",
                path = helpersPath,
                error = $"Failed to parse helpers.toml: {ex.Message}"
            });
            return;
        }

        var entries = ExtractHelperTables(root);
        foreach (var table in entries)
        {
            LaunchSingleHelper(table, agentRootPath, bus);
        }
    }

    private static void LaunchSingleHelper(TomlTable table, string agentRootPath, ITelemetryBus bus)
    {
        var enabled = GetBool(table, "enabled") ?? true;
        if (!enabled)
            return;

        var rawPath = GetString(table, "path", "filepath", "file_path", "exe");
        var explicitName = GetString(table, "name");

        if (string.IsNullOrWhiteSpace(rawPath))
        {
            bus.Emit("HELPER_ERROR", new
            {
                name = explicitName ?? "(unnamed)",
                error = "Missing 'path' in [[helpers]] entry."
            });
            return;
        }

        var hidden = GetBool(table, "hidden") ?? true;
        var rawArgs = GetString(table, "args", "arguments", "command_line_args") ?? string.Empty;
        var rawWorkingDir = GetString(table, "working_dir", "working_directory", "cwd");

        var resolvedPath = ExpandPlaceholders(rawPath, agentRootPath, expandEnvVars: true).Trim().Trim('"');
        var looksLikeExplicitPath =
            resolvedPath.Contains('\\') ||
            resolvedPath.Contains('/') ||
            resolvedPath.Contains(':');

        if (looksLikeExplicitPath && !Path.IsPathRooted(resolvedPath))
            resolvedPath = Path.GetFullPath(Path.Combine(agentRootPath, resolvedPath));

        var helperName = !string.IsNullOrWhiteSpace(explicitName)
            ? explicitName
            : Path.GetFileNameWithoutExtension(resolvedPath);
        if (string.IsNullOrWhiteSpace(helperName))
            helperName = "helper";

        if (looksLikeExplicitPath && !File.Exists(resolvedPath))
        {
            bus.Emit("HELPER_ERROR", new
            {
                name = helperName,
                path = resolvedPath,
                error = "Helper executable not found."
            });
            return;
        }

        var resolvedArgs = ExpandPlaceholders(rawArgs, agentRootPath, expandEnvVars: false);

        string workingDir;
        if (!string.IsNullOrWhiteSpace(rawWorkingDir))
        {
            var expandedWd = ExpandPlaceholders(rawWorkingDir, agentRootPath, expandEnvVars: true).Trim().Trim('"');
            workingDir = Path.IsPathRooted(expandedWd)
                ? expandedWd
                : Path.GetFullPath(Path.Combine(agentRootPath, expandedWd));
        }
        else if (looksLikeExplicitPath)
        {
            workingDir = Path.GetDirectoryName(resolvedPath) ?? agentRootPath;
        }
        else
        {
            workingDir = agentRootPath;
        }

        if (!Directory.Exists(workingDir))
            workingDir = agentRootPath;

        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = resolvedPath,
                Arguments = resolvedArgs,
                WorkingDirectory = workingDir,
                UseShellExecute = !hidden,
                CreateNoWindow = hidden,
                WindowStyle = hidden ? ProcessWindowStyle.Hidden : ProcessWindowStyle.Normal
            };

            using var proc = Process.Start(psi);
            bus.Emit("HELPER_LAUNCHED", new
            {
                name = helperName,
                pid = proc?.Id,
                hidden,
                path = resolvedPath
            });
        }
        catch (Exception ex)
        {
            bus.Emit("HELPER_ERROR", new
            {
                name = helperName,
                path = resolvedPath,
                error = ex.Message
            });
        }
    }

    private static List<TomlTable> ExtractHelperTables(TomlTable root)
    {
        var list = new List<TomlTable>();
        foreach (var (key, value) in root)
        {
            if (!key.Equals("helpers", StringComparison.OrdinalIgnoreCase) &&
                !key.Equals("helper", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (value is TomlTableArray tableArray)
            {
                foreach (var item in tableArray)
                    list.Add(item);
            }
            else if (value is TomlArray array)
            {
                foreach (var item in array)
                {
                    if (item is TomlTable t)
                        list.Add(t);
                }
            }
            else if (value is TomlTable singleTable)
            {
                list.Add(singleTable);
            }
        }

        return list;
    }

    private static string ExpandPlaceholders(string value, string agentRootPath, bool expandEnvVars)
    {
        var expanded = value.Replace("{AGENT_DIR}", agentRootPath, StringComparison.OrdinalIgnoreCase);
        return expandEnvVars ? Environment.ExpandEnvironmentVariables(expanded) : expanded;
    }

    private static string? GetString(TomlTable table, params string[] candidateNames)
    {
        if (!TryGetValueFlexible(table, candidateNames, out var value) || value is null)
            return null;

        return value.ToString()?.Trim();
    }

    private static bool? GetBool(TomlTable table, params string[] candidateNames)
    {
        if (!TryGetValueFlexible(table, candidateNames, out var value) || value is null)
            return null;

        return value switch
        {
            bool b => b,
            _ when bool.TryParse(value.ToString(), out var parsed) => parsed,
            _ => null
        };
    }

    private static bool TryGetValueFlexible(TomlTable table, string[] candidateNames, out object? value)
    {
        foreach (var (key, val) in table)
        {
            var normalizedKey = key.Replace("_", string.Empty, StringComparison.Ordinal);
            foreach (var candidate in candidateNames)
            {
                var normalizedCandidate = candidate.Replace("_", string.Empty, StringComparison.Ordinal);
                if (normalizedKey.Equals(normalizedCandidate, StringComparison.OrdinalIgnoreCase))
                {
                    value = val;
                    return true;
                }
            }
        }

        value = null;
        return false;
    }

    private static void TrySeedStarterFile(string helpersPath)
    {
        try
        {
            var dir = Path.GetDirectoryName(helpersPath);
            if (!string.IsNullOrWhiteSpace(dir))
                Directory.CreateDirectory(dir);

            var normalized = StarterToml
                .Replace("\r\n", "\n")
                .Replace("\n", Environment.NewLine) + Environment.NewLine;
            File.WriteAllText(helpersPath, normalized);
        }
        catch
        {
        }
    }
}
