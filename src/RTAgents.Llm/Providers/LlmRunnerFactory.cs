using System.ClientModel;
using System.ClientModel.Primitives;
using System.Collections.Concurrent;
using Anthropic;
using Azure.Identity;
using OpenAI;
using OpenAI.Chat;
using RTAgents.Core.Audit;
using RTAgents.Core.Privacy;
using RTAgents.Tools;

namespace RTAgents.Llm.Providers;

/// <summary>
/// Dispatches each agent to the runner for its <see cref="ModelProfile.Provider"/>.
/// Runners are created lazily, so credentials are only needed for providers actually in use.
/// </summary>
public sealed class RoutingAgentRunner(Func<LlmProvider, IAgentRunner> runnerFactory) : IAgentRunner
{
    private readonly ConcurrentDictionary<LlmProvider, IAgentRunner> _runners = new();

    public Task<AgentRunResult> RunAsync(AgentDefinition agent, string userInput, ToolContext ctx, CancellationToken ct = default) =>
        _runners.GetOrAdd(agent.Model.Provider, runnerFactory).RunAsync(agent, userInput, ctx, ct);
}

/// <summary>Builds provider SDK clients from <see cref="LlmSettings"/>.</summary>
public static class LlmRunnerFactory
{
    /// <summary>
    /// Every provider client sends through a <see cref="PhiGuardHandler"/>: requests containing a patient identifier
    /// are blocked before they leave the machine. The guard is required so no caller can forget it.
    /// <paramref name="handler"/> replaces the network transport (tests); the guard still runs on top of it.
    /// </summary>
    public static IAgentRunner Create(LlmSettings settings, ToolRegistry registry, IAuditSink audit,
        PhiGuard phiGuard, string jobId, HttpMessageHandler? handler = null)
    {
        var http = new Lazy<HttpClient>(() => new HttpClient(
            new PhiGuardHandler(phiGuard, audit, jobId, handler ?? new SocketsHttpHandler()), disposeHandler: true)
        {
            // The SDKs apply their own per-request timeouts; this is only an outer bound.
            Timeout = TimeSpan.FromMinutes(15),
        });
        return new RoutingAgentRunner(provider => provider switch
        {
            LlmProvider.Anthropic => new ClaudeAgentRunner(CreateAnthropicClient(settings, http.Value), registry, audit),
            _ => new OpenAiAgentRunner(CreateChatClientFactory(settings, provider, http.Value), registry, audit),
        });
    }

    private static AnthropicClient CreateAnthropicClient(LlmSettings settings, HttpClient http)
    {
        var key = Credentials.AnthropicKey(settings);
        // Empty key: let the SDK pick up ANTHROPIC_AUTH_TOKEN itself.
        return string.IsNullOrWhiteSpace(key)
            ? new AnthropicClient { HttpClient = http }
            : new AnthropicClient { ApiKey = key, HttpClient = http };
    }

    /// <summary>
    /// One <see cref="ChatClient"/> per model/deployment, all on the official OpenAI SDK:
    ///  - Azure OpenAI: the v1 endpoint (https://&lt;resource&gt;.openai.azure.com/openai/v1/), API key or Entra ID.
    ///    The profile's Model is the Azure <b>deployment name</b>.
    ///  - OpenAI: api.openai.com (or a custom OpenAI-compatible endpoint).
    ///  - Google: Gemini's OpenAI-compatible endpoint.
    /// </summary>
    public static Func<ModelProfile, ChatClient> CreateChatClientFactory(LlmSettings settings, LlmProvider provider, HttpClient httpClient)
    {
        var cache = new ConcurrentDictionary<string, ChatClient>();
        var transport = new HttpClientPipelineTransport(httpClient);

        return profile => cache.GetOrAdd(profile.Model, model =>
        {
            switch (provider)
            {
                case LlmProvider.AzureOpenAI:
                {
                    var az = settings.Providers.AzureOpenAI;
                    var endpoint = AzureV1Endpoint(Credentials.AzureEndpoint(settings));
                    var options = new OpenAIClientOptions { Endpoint = endpoint, Transport = transport };
                    if (az.UseEntraId)
                    {
                        var tokenPolicy = new BearerTokenPolicy(new DefaultAzureCredential(), "https://cognitiveservices.azure.com/.default");
                        return new ChatClient(model, tokenPolicy, options);
                    }
                    return new ChatClient(model, new ApiKeyCredential(Credentials.AzureKey(settings)), options);
                }
                case LlmProvider.OpenAI:
                {
                    var ep = settings.Providers.OpenAI.Endpoint;
                    var options = new OpenAIClientOptions { Transport = transport };
                    if (!string.IsNullOrWhiteSpace(ep)) options.Endpoint = new Uri(ep);
                    return new ChatClient(model, new ApiKeyCredential(Credentials.OpenAiKey(settings)), options);
                }
                case LlmProvider.Google:
                {
                    var options = new OpenAIClientOptions { Endpoint = new Uri(settings.Providers.Google.Endpoint), Transport = transport };
                    return new ChatClient(model, new ApiKeyCredential(Credentials.GoogleKey(settings)), options);
                }
                default:
                    throw new NotSupportedException($"{provider} is not an OpenAI-compatible provider.");
            }
        });
    }

    /// <summary>Accepts "https://res.openai.azure.com", ".../", or ".../openai/v1/" and returns the v1 base URL.</summary>
    public static Uri AzureV1Endpoint(string endpoint)
    {
        if (string.IsNullOrWhiteSpace(endpoint)) throw new InvalidOperationException("Azure OpenAI endpoint is not configured.");
        var e = endpoint.Trim().TrimEnd('/');
        if (!e.EndsWith("/openai/v1", StringComparison.OrdinalIgnoreCase)) e += "/openai/v1";
        return new Uri(e + "/");
    }
}
