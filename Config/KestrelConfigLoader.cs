using System.Globalization;
using System.IO;
using System.Text.Json;
using Tomlyn;
using Tomlyn.Model;

namespace Kestrel.Config;

public static class KestrelConfigLoader
{
    public const string DefaultConfigPath = @"C:\kestrel\kestrel.toml";
    public const string DefaultLlmCredentialsPath = @"C:\kestrel\llmcredentials.toml";
    public const string DefaultSandboxRoot = @"C:\kestrel\agents\default";

    private static readonly TomlSerializerOptions TomlOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower
    };

    public static LoadedConfig LoadOrCreate(
        string? sandboxArgOverride = null,
        string configPath = DefaultConfigPath,
        string llmCredentialsPath = DefaultLlmCredentialsPath)
    {
        EnsureParentDirectory(configPath);

        KestrelOptions options;
        if (!File.Exists(configPath))
        {
            options = new KestrelOptions();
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
        var resolvedSandbox = ResolveSandboxRoot(sandboxArgOverride, options.System.SandboxRoot, configPath);
        options.System.SandboxRoot = resolvedSandbox;
        Directory.CreateDirectory(resolvedSandbox);

        return new LoadedConfig(configPath, llmCredentialsPath, resolvedSandbox, options);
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
                MaxContextMessages = GetInt(llmTable, "max_context_messages") ?? fallbackFromMainConfig.MaxContextMessages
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

    private static string ResolveSandboxRoot(string? cliOverride, string? configuredSandbox, string configPath)
    {
        if (!string.IsNullOrWhiteSpace(cliOverride))
            return Path.GetFullPath(Environment.ExpandEnvironmentVariables(cliOverride.Trim().Trim('"')));

        if (!string.IsNullOrWhiteSpace(configuredSandbox))
        {
            var expanded = Environment.ExpandEnvironmentVariables(configuredSandbox.Trim().Trim('"'));
            if (Path.IsPathRooted(expanded))
                return Path.GetFullPath(expanded);

            var configDir = Path.GetDirectoryName(Path.GetFullPath(configPath)) ?? AppContext.BaseDirectory;
            return Path.GetFullPath(Path.Combine(configDir, expanded));
        }

        return Path.GetFullPath(DefaultSandboxRoot);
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
        MaxContextMessages = 40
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