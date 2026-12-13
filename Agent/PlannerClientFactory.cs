using System.ClientModel;
using Google.GenAI;
using Kestrel.Config;
using Kestrel.Telemetry;
using Microsoft.Extensions.AI;
using OpenAI;

namespace Kestrel.Agent;

public sealed class PlannerClientFactory
{
    private readonly LlmOptions _llm;
    private readonly string _llmCredentialsPath;
    private readonly ITelemetryBus _bus;
    private readonly object _gate = new();
    private IChatClient? _cachedClient;

    public PlannerClientFactory(LoadedConfig config, ITelemetryBus bus)
    {
        _llm = config.Options.Llm;
        _llmCredentialsPath = config.LlmCredentialsPath;
        _bus = bus;
    }

    public IChatClient? GetClient()
    {
        lock (_gate)
        {
            if (_cachedClient is not null)
                return _cachedClient;

            _cachedClient = CreateClientInternal();
            return _cachedClient;
        }
    }

    private IChatClient? CreateClientInternal()
    {
        var apiKey = _llm.ApiKey;
        if (string.IsNullOrWhiteSpace(apiKey) || apiKey == "REPLACE_WITH_YOUR_API_KEY")
        {
            _bus.Emit("AGENT_PLANNER_STATUS", new
            {
                mode = "DISABLED",
                provider = _llm.Provider,
                reason = $"Missing api_key in {_llmCredentialsPath} (or {_llm.ApiKeyEnv} env var)."
            });
            return null;
        }

        if (string.Equals(_llm.Provider, "azure-foundry", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(_llm.Provider, "openai", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                var endpoint = string.IsNullOrWhiteSpace(_llm.Endpoint)
                    ? "https://your-foundry-resource.services.ai.azure.com/models"
                    : _llm.Endpoint;

                var options = new OpenAIClientOptions { Endpoint = new Uri(endpoint) };
                var openAi = new OpenAIClient(new ApiKeyCredential(apiKey), options);
#pragma warning disable OPENAI001
                var responsesClient = openAi.GetResponsesClient();
                var planner = responsesClient.AsIChatClient(_llm.Model);
#pragma warning restore OPENAI001

                _bus.Emit("AGENT_PLANNER_STATUS", new
                {
                    mode = "READY",
                    provider = _llm.Provider,
                    endpoint,
                    model = _llm.Model,
                    strategy = "ResponsesAPI"
                });
                return planner;
            }
            catch (Exception ex)
            {
                _bus.Emit("AGENT_PLANNER_STATUS", new
                {
                    mode = "FAILED",
                    provider = _llm.Provider,
                    reason = ex.Message
                });
                return null;
            }
        }

        if (string.Equals(_llm.Provider, "gemini", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(_llm.Provider, "google", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(_llm.Provider, "google-gemini", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                var googleClient = new Client(vertexAI: false, apiKey: apiKey);
                var planner = googleClient.AsIChatClient(_llm.Model);

                _bus.Emit("AGENT_PLANNER_STATUS", new
                {
                    mode = "READY",
                    provider = _llm.Provider,
                    endpoint = "https://generativelanguage.googleapis.com",
                    model = _llm.Model,
                    strategy = "Google.GenAI"
                });
                return planner;
            }
            catch (Exception ex)
            {
                _bus.Emit("AGENT_PLANNER_STATUS", new
                {
                    mode = "FAILED",
                    provider = _llm.Provider,
                    reason = ex.Message
                });
                return null;
            }
        }

        _bus.Emit("AGENT_PLANNER_STATUS", new
        {
            mode = "DISABLED",
            reason = $"Provider '{_llm.Provider}' is not configured yet (supported: azure-foundry, openai, gemini)."
        });
        return null;
    }
}
