using System.Globalization;
using System.IO;
using System.Text.Json;
using Tomlyn;
using Tomlyn.Model;

namespace Kestrel.Config;

public static class KestrelConfigLoader
{
    public const string DefaultAgentRoot = @"C:\kestrel\agents\default";
    public const string ConfigRelativePath = @"system\kestrel.toml";
    public const string LlmCredentialsRelativePath = @"system\llmcredentials.toml";

    private static readonly TomlSerializerOptions TomlOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower
    };

    public static string ResolveAgentRoot(string[]? startupArgs)
    {
        var cliArg = ExtractAgentDirArg(startupArgs);
        return ResolveAgentRoot(cliArg);
    }

    public static string ResolveAgentRoot(string? cliOverride)
    {
        var raw = string.IsNullOrWhiteSpace(cliOverride)
            ? DefaultAgentRoot
            : Environment.ExpandEnvironmentVariables(cliOverride.Trim().Trim('"'));

        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(raw));
    }

    private static string? ExtractAgentDirArg(string[]? startupArgs)
    {
        if (startupArgs is null || startupArgs.Length == 0)
            return null;

        for (int i = 0; i < startupArgs.Length; i++)
        {
            var arg = startupArgs[i];
            if (string.IsNullOrWhiteSpace(arg))
                continue;

            if ((arg.Equals("--agent", StringComparison.OrdinalIgnoreCase) ||
                 arg.Equals("-a", StringComparison.OrdinalIgnoreCase)) &&
                i + 1 < startupArgs.Length &&
                !string.IsNullOrWhiteSpace(startupArgs[i + 1]))
            {
                return startupArgs[i + 1];
            }

            if (arg.StartsWith("--agent=", StringComparison.OrdinalIgnoreCase))
            {
                var value = arg["--agent=".Length..];
                if (!string.IsNullOrWhiteSpace(value))
                    return value;
            }

            if (!arg.StartsWith('-'))
                return arg;
        }

        return null;
    }

    public static LoadedConfig LoadOrCreate(string? agentDirArg = null)
    {
        var resolvedAgentRoot = ResolveAgentRoot(agentDirArg);
        Directory.CreateDirectory(resolvedAgentRoot);

        var configPath = Path.Combine(resolvedAgentRoot, ConfigRelativePath);
        var llmCredentialsPath = Path.Combine(resolvedAgentRoot, LlmCredentialsRelativePath);
        EnsureParentDirectory(configPath);

        KestrelOptions options;
        if (!File.Exists(configPath))
        {
            options = new KestrelOptions();
            options.System.SandboxRoot = resolvedAgentRoot;
            options.Agents.Add(new AgentProfileOptions());
            File.WriteAllText(configPath, TomlSerializer.Serialize(options, TomlOptions));
        }
        else
        {
            var text = File.ReadAllText(configPath);
            options = TomlSerializer.Deserialize<KestrelOptions>(text, TomlOptions) ?? new KestrelOptions();
        }

        options.Llm = LoadOrCreateLlmCredentials(llmCredentialsPath, options.Llm);
        NormalizeChrono(options.Chrono);

        // Always bind SandboxRoot to the active agent folder so cloned folders never point back to an old path.
        options.System.SandboxRoot = resolvedAgentRoot;

        return new LoadedConfig(configPath, llmCredentialsPath, resolvedAgentRoot, options);
    }

    private static LlmOptions LoadOrCreateLlmCredentials(string credentialsPath, LlmOptions fallbackFromMainConfig)
    {
        EnsureParentDirectory(credentialsPath);
        var defaults = CreateDefaultAzureFoundryLlm();

        if (!File.Exists(credentialsPath))
        {
            WriteLlmCredentials(credentialsPath, defaults);
            return ResolveApiKeyFromEnvIfNeeded(defaults);
        }

        try
        {
            var text = File.ReadAllText(credentialsPath);
            var root = TomlSerializer.Deserialize<TomlTable>(text) ?? new TomlTable();
            var llmTable = FindSectionCaseInsensitive(root, "llm") ?? root;

            var parsed = new LlmOptions
            {
                Provider = GetString(llmTable, "provider") ?? fallbackFromMainConfig.Provider,
                Endpoint = GetString(llmTable, "endpoint") ?? fallbackFromMainConfig.Endpoint,
                Model = GetString(llmTable, "model") ?? fallbackFromMainConfig.Model,
                ApiKey = GetString(llmTable, "api_key", "apikey") ?? fallbackFromMainConfig.ApiKey,
                ApiKeyEnv = GetString(llmTable, "api_key_env", "apikey_env") ?? fallbackFromMainConfig.ApiKeyEnv,
                Temperature = GetDouble(llmTable, "temperature") ?? fallbackFromMainConfig.Temperature,
                MaxContextMessages = GetInt(llmTable, "max_context_messages") ?? fallbackFromMainConfig.MaxContextMessages,
                MaxContextTokens = GetInt(llmTable, "max_context_tokens") ?? fallbackFromMainConfig.MaxContextTokens,
                MaxWakeTokens = GetInt(llmTable, "max_wake_tokens") ?? fallbackFromMainConfig.MaxWakeTokens,
                WrapUpSteps = GetInt(llmTable, "wrap_up_steps") ?? fallbackFromMainConfig.WrapUpSteps
            };

            var normalized = NormalizeLlm(parsed, defaults);
            return ResolveApiKeyFromEnvIfNeeded(normalized);
        }
        catch
        {
            // Never overwrite an existing credentials file on parse issues.
            return ResolveApiKeyFromEnvIfNeeded(NormalizeLlm(fallbackFromMainConfig, defaults));
        }
    }

    private static TomlTable? FindSectionCaseInsensitive(TomlTable root, string sectionName)
    {
        foreach (var (key, value) in root)
        {
            if (key.Equals(sectionName, StringComparison.OrdinalIgnoreCase) && value is TomlTable table)
                return table;
        }
        return null;
    }

    private static string? GetString(TomlTable table, params string[] candidateNames)
    {
        if (!TryGetValueFlexible(table, candidateNames, out var value) || value is null)
            return null;

        var s = value.ToString()?.Trim();
        return string.IsNullOrWhiteSpace(s) ? null : s;
    }

    private static double? GetDouble(TomlTable table, params string[] candidateNames)
    {
        if (!TryGetValueFlexible(table, candidateNames, out var value) || value is null)
            return null;

        return value switch
        {
            double d => d,
            float f => f,
            long l => l,
            int i => i,
            _ when double.TryParse(value.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) => parsed,
            _ => null
        };
    }

    private static int? GetInt(TomlTable table, params string[] candidateNames)
    {
        if (!TryGetValueFlexible(table, candidateNames, out var value) || value is null)
            return null;

        return value switch
        {
            int i => i,
            long l => (int)l,
            double d => (int)d,
            _ when int.TryParse(value.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) => parsed,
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

    private static void WriteLlmCredentials(string credentialsPath, LlmOptions llm)
    {
        var doc = new LlmCredentialsDocument { Llm = llm };
        File.WriteAllText(credentialsPath, TomlSerializer.Serialize(doc, TomlOptions));
    }

    private static LlmOptions NormalizeLlm(LlmOptions llm, LlmOptions defaults)
    {
        llm.Provider = string.IsNullOrWhiteSpace(llm.Provider) ? defaults.Provider : llm.Provider.Trim();
        llm.Endpoint = string.IsNullOrWhiteSpace(llm.Endpoint) ? defaults.Endpoint : llm.Endpoint.Trim();
        llm.Model = string.IsNullOrWhiteSpace(llm.Model) ? defaults.Model : llm.Model.Trim();
        llm.ApiKeyEnv = string.IsNullOrWhiteSpace(llm.ApiKeyEnv) ? defaults.ApiKeyEnv : llm.ApiKeyEnv.Trim();
        llm.Temperature = llm.Temperature < 0 ? defaults.Temperature : llm.Temperature;
        llm.MaxContextMessages = llm.MaxContextMessages <= 0 ? defaults.MaxContextMessages : llm.MaxContextMessages;
        llm.MaxContextTokens = Math.Max(0, llm.MaxContextTokens);
        llm.MaxWakeTokens = Math.Max(0, llm.MaxWakeTokens);
        llm.WrapUpSteps = llm.WrapUpSteps <= 0 ? defaults.WrapUpSteps : Math.Clamp(llm.WrapUpSteps, 1, 20);
        return llm;
    }

    private static LlmOptions ResolveApiKeyFromEnvIfNeeded(LlmOptions llm)
    {
        if ((string.IsNullOrWhiteSpace(llm.ApiKey) || llm.ApiKey == "REPLACE_WITH_YOUR_API_KEY") &&
            !string.IsNullOrWhiteSpace(llm.ApiKeyEnv))
        {
            var envKey = Environment.GetEnvironmentVariable(llm.ApiKeyEnv);
            if (!string.IsNullOrWhiteSpace(envKey))
                llm.ApiKey = envKey.Trim();
        }
        return llm;
    }

    private static void NormalizeChrono(ChronoOptions chrono)
    {
        if (chrono.MinSleepMinutes <= 0) chrono.MinSleepMinutes = 1.0;
        if (chrono.MaxSleepMinutes < chrono.MinSleepMinutes) chrono.MaxSleepMinutes = chrono.MinSleepMinutes;
    }

    private static void EnsureParentDirectory(string filePath)
    {
        var dir = Path.GetDirectoryName(filePath);
        if (!string.IsNullOrWhiteSpace(dir))
            Directory.CreateDirectory(dir);
    }

    private static LlmOptions CreateDefaultAzureFoundryLlm() => new()
    {
        Provider = "azure-foundry",
        Endpoint = "https://your-foundry-resource.services.ai.azure.com/models",
        Model = "gpt-6-sol",
        ApiKey = "REPLACE_WITH_YOUR_API_KEY",
        ApiKeyEnv = "KESTREL_LLM_KEY",
        Temperature = 0.2,
        MaxContextMessages = 40,
        MaxContextTokens = 45_000,
        MaxWakeTokens = 300_000,
        WrapUpSteps = 5
    };

    private sealed class LlmCredentialsDocument
    {
        public LlmOptions Llm { get; set; } = new();
    }
}

public sealed record LoadedConfig(
    string ConfigPath,
    string LlmCredentialsPath,
    string SandboxRootPath,
    KestrelOptions Options);
