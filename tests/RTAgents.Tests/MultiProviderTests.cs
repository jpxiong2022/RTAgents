using System.Net;
using System.Text;
using System.Text.Json;
using RTAgents.Agents;
using RTAgents.Core.Audit;
using RTAgents.Core.Contracts;
using RTAgents.Core.Privacy;
using RTAgents.Llm;
using RTAgents.Llm.Providers;
using RTAgents.Tools;

namespace RTAgents.Tests;

/// <summary>Records requests and replays canned HTTP responses, so provider loops are tested without network or keys.</summary>
internal sealed class FakeHttpHandler(params string[] responses) : HttpMessageHandler
{
    private readonly Queue<string> _responses = new(responses);
    public List<(HttpRequestMessage Request, string Body)> Requests { get; } = [];

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct);
        Requests.Add((request, body));
        if (_responses.Count == 0) throw new InvalidOperationException("No more canned responses.");
        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(_responses.Dequeue(), Encoding.UTF8, "application/json"),
        };
    }
}

public class LlmSettingsTests
{
    [Fact]
    public void Example_settings_file_parses_and_resolves_agents()
    {
        var s = LlmSettings.Load(Path.Combine(AppContext.BaseDirectory, "ai-settings.example.json"));
        Assert.Equal("Claude Opus 5.5", s.DefaultModel);
        Assert.Equal(LlmProvider.AzureOpenAI, s.GetProfile("GPT-4o (Azure)").Provider);
        Assert.Equal("gpt-4o", s.GetProfile("gpt-4o (azure)").Model); // case-insensitive names
        Assert.All(AgentCatalog.AgentNames, a => Assert.Equal(LlmProvider.Anthropic, s.ResolveForAgent(a).Provider));
    }

    [Fact]
    public void Per_agent_override_wins_over_default()
    {
        var s = LlmSettings.Parse("""
            { "models": { "A": { "provider": "Anthropic", "model": "claude-opus-5-5" },
                          "B": { "provider": "AzureOpenAI", "model": "my-gpt4o-deployment" } },
              "defaultModel": "A", "agentModels": { "critic": "B" } }
            """);
        Assert.Equal("my-gpt4o-deployment", s.ResolveForAgent("Critic").Model);
        Assert.Equal(LlmProvider.Anthropic, s.ResolveForAgent("Optimization").Provider);
    }

    [Fact]
    public void Validate_reports_unknown_profiles_and_missing_endpoint()
    {
        var s = LlmSettings.Parse("""
            { "providers": { "azureOpenAI": { "endpoint": "", "apiKey": "k" } },
              "models": { "B": { "provider": "AzureOpenAI", "model": "gpt-4o" } },
              "defaultModel": "B", "agentModels": { "Critic": "Nope" } }
            """);
        var errors = s.Validate(AgentCatalog.AgentNames);
        Assert.Contains(errors, e => e.Contains("'Nope'"));
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("AZURE_OPENAI_ENDPOINT")))
            Assert.Contains(errors, e => e.Contains("endpoint"));
    }

    [Fact]
    public void Validate_reports_missing_anthropic_key_unless_env_provides_one()
    {
        var s = LlmSettings.Parse("""
            { "providers": { "anthropic": { "apiKey": "" } },
              "models": { "C": { "provider": "Anthropic", "model": "claude-opus-5-5" } }, "defaultModel": "C" }
            """);
        var envHasCreds = !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("ANTHROPIC_API_KEY"))
                          || !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("ANTHROPIC_AUTH_TOKEN"));
        Assert.Equal(!envHasCreds, s.Validate(AgentCatalog.AgentNames).Any(e => e.StartsWith("Anthropic:")));

        s.Providers.Anthropic.ApiKey = "sk-test";
        Assert.DoesNotContain(s.Validate(AgentCatalog.AgentNames), e => e.StartsWith("Anthropic:"));
    }

    [Theory]
    [InlineData("https://res.openai.azure.com", "https://res.openai.azure.com/openai/v1/")]
    [InlineData("https://res.openai.azure.com/", "https://res.openai.azure.com/openai/v1/")]
    [InlineData("https://res.openai.azure.com/openai/v1/", "https://res.openai.azure.com/openai/v1/")]
    public void Azure_endpoint_is_normalized_to_v1(string input, string expected) =>
        Assert.Equal(expected, LlmRunnerFactory.AzureV1Endpoint(input).ToString());
}

public class ProviderRunnerTests
{
    private const string FinalCritique =
        """{"verdict":"Accept","summary":"Looks fine.","suggestions":[]}""";

    private static AgentDefinition CriticOn(ModelProfile m) => AgentCatalog.Critic(m) with { ToolNames = ["get_objectives"] };

    [Fact]
    public async Task Azure_openai_runner_executes_tools_and_returns_structured_answer()
    {
        var toolCallResponse = """
            {"id":"c1","object":"chat.completion","created":1,"model":"gpt-4o",
             "choices":[{"index":0,"finish_reason":"tool_calls","message":{"role":"assistant","content":null,
               "tool_calls":[{"id":"call_1","type":"function","function":{"name":"get_objectives","arguments":"{}"}}]}}],
             "usage":{"prompt_tokens":100,"completion_tokens":10,"total_tokens":110}}
            """;
        var finalResponse = """
            {"id":"c2","object":"chat.completion","created":2,"model":"gpt-4o",
             "choices":[{"index":0,"finish_reason":"stop","message":{"role":"assistant","content":__FINAL__}}],
             "usage":{"prompt_tokens":150,"completion_tokens":20,"total_tokens":170}}
            """.Replace("__FINAL__", JsonSerializer.Serialize(FinalCritique));
        var http = new FakeHttpHandler(toolCallResponse, finalResponse);
        var settings = LlmSettings.Parse("""{ "providers": { "azureOpenAI": { "endpoint": "https://unit-test.openai.azure.com", "apiKey": "test-key" } } }""");
        var (ctx, registry) = ToolTests.Setup();
        var runner = LlmRunnerFactory.Create(settings, registry, NullAuditSink.Instance, PhiGuard.Generic(), "job-test", http);

        var result = await runner.RunAsync(CriticOn(new ModelProfile(LlmProvider.AzureOpenAI, "my-gpt4o")), "Review.", ctx);

        Assert.Equal(FinalCritique, result.FinalJson);
        Assert.Equal(1, result.ToolCalls);
        Assert.Equal(250, result.InputTokens);

        Assert.Equal(2, http.Requests.Count);
        var (req1, body1) = http.Requests[0];
        Assert.Equal("https://unit-test.openai.azure.com/openai/v1/chat/completions", req1.RequestUri!.ToString());
        using var j1 = JsonDocument.Parse(body1);
        Assert.Equal("my-gpt4o", j1.RootElement.GetProperty("model").GetString());           // deployment name
        Assert.True(j1.RootElement.GetProperty("tools")[0].GetProperty("function").GetProperty("strict").GetBoolean());
        Assert.Equal("json_schema", j1.RootElement.GetProperty("response_format").GetProperty("type").GetString());
        Assert.False(j1.RootElement.TryGetProperty("reasoning_effort", out _));              // not sent for gpt-4o profile

        using var j2 = JsonDocument.Parse(http.Requests[1].Body);
        var toolMsg = j2.RootElement.GetProperty("messages").EnumerateArray().Last();
        Assert.Equal("tool", toolMsg.GetProperty("role").GetString());
        Assert.Equal("call_1", toolMsg.GetProperty("tool_call_id").GetString());
    }

    [Fact]
    public async Task Openai_runner_sends_reasoning_effort_only_when_profile_sets_it()
    {
        var finalResponse = """
            {"id":"c","object":"chat.completion","created":1,"model":"o3",
             "choices":[{"index":0,"finish_reason":"stop","message":{"role":"assistant","content":__FINAL__}}]}
            """.Replace("__FINAL__", JsonSerializer.Serialize(FinalCritique));
        var http = new FakeHttpHandler(finalResponse);
        var settings = LlmSettings.Parse("""{ "providers": { "openAI": { "apiKey": "test-key" } } }""");
        var (ctx, registry) = ToolTests.Setup();
        var runner = LlmRunnerFactory.Create(settings, registry, NullAuditSink.Instance, PhiGuard.Generic(), "job-test", http);

        await runner.RunAsync(CriticOn(new ModelProfile(LlmProvider.OpenAI, "o3", "medium")), "Review.", ctx);

        using var j = JsonDocument.Parse(http.Requests[0].Body);
        Assert.Equal("medium", j.RootElement.GetProperty("reasoning_effort").GetString());
        Assert.StartsWith("https://api.openai.com/", http.Requests[0].Request.RequestUri!.ToString());
    }

    [Fact]
    public async Task Openai_runner_surfaces_content_filter_as_agent_error()
    {
        var filtered = """
            {"id":"c","object":"chat.completion","created":1,"model":"gpt-4o",
             "choices":[{"index":0,"finish_reason":"content_filter","message":{"role":"assistant","content":null}}]}
            """;
        var settings = LlmSettings.Parse("""{ "providers": { "azureOpenAI": { "endpoint": "https://x.openai.azure.com", "apiKey": "k" } } }""");
        var (ctx, registry) = ToolTests.Setup();
        var runner = LlmRunnerFactory.Create(settings, registry, NullAuditSink.Instance, PhiGuard.Generic(), "job-test", new FakeHttpHandler(filtered));

        var ex = await Assert.ThrowsAsync<AgentException>(() =>
            runner.RunAsync(CriticOn(new ModelProfile(LlmProvider.AzureOpenAI, "gpt-4o")), "Review.", ctx));
        Assert.Contains("content filter", ex.Message);
    }

    [Fact]
    public async Task Claude_runner_executes_tools_and_returns_structured_answer()
    {
        var toolUse = """
            {"id":"msg_1","type":"message","role":"assistant","model":"claude-opus-5-5",
             "content":[{"type":"tool_use","id":"toolu_1","name":"get_objectives","input":{}}],
             "stop_reason":"tool_use","stop_sequence":null,
             "usage":{"input_tokens":100,"output_tokens":10,"cache_creation_input_tokens":0,"cache_read_input_tokens":0}}
            """;
        var final = """
            {"id":"msg_2","type":"message","role":"assistant","model":"claude-opus-5-5",
             "content":[{"type":"text","text":__FINAL__}],
             "stop_reason":"end_turn","stop_sequence":null,
             "usage":{"input_tokens":150,"output_tokens":20,"cache_creation_input_tokens":0,"cache_read_input_tokens":90}}
            """.Replace("__FINAL__", JsonSerializer.Serialize(FinalCritique));
        var http = new FakeHttpHandler(toolUse, final);
        var settings = LlmSettings.Parse("""{ "providers": { "anthropic": { "apiKey": "test-key" } } }""");
        var (ctx, registry) = ToolTests.Setup();
        var runner = LlmRunnerFactory.Create(settings, registry, NullAuditSink.Instance, PhiGuard.Generic(), "job-test", http);

        var result = await runner.RunAsync(CriticOn(new ModelProfile(LlmProvider.Anthropic, "claude-opus-5-5", "high")), "Review.", ctx);

        Assert.Equal(FinalCritique, result.FinalJson);
        Assert.Equal(1, result.ToolCalls);
        Assert.Equal(90, result.CacheReadTokens);

        using var j1 = JsonDocument.Parse(http.Requests[0].Body);
        Assert.Equal("claude-opus-5-5", j1.RootElement.GetProperty("model").GetString());
        Assert.Equal("high", j1.RootElement.GetProperty("output_config").GetProperty("effort").GetString());
        Assert.True(j1.RootElement.GetProperty("tools")[0].GetProperty("strict").GetBoolean());

        using var j2 = JsonDocument.Parse(http.Requests[1].Body);
        var last = j2.RootElement.GetProperty("messages").EnumerateArray().Last();
        Assert.Equal("user", last.GetProperty("role").GetString());
        Assert.Equal("toolu_1", last.GetProperty("content")[0].GetProperty("tool_use_id").GetString());
    }

    private sealed class RecordingRunner(string tag, List<string> log) : IAgentRunner
    {
        public Task<AgentRunResult> RunAsync(AgentDefinition agent, string userInput, ToolContext ctx, CancellationToken ct = default)
        {
            log.Add($"{tag}:{agent.Name}");
            return Task.FromResult(new AgentRunResult(FinalCritique, 1, 0, 0, 0, 0));
        }
    }

    [Fact]
    public async Task Routing_runner_sends_each_agent_to_its_provider()
    {
        var log = new List<string>();
        var created = new List<LlmProvider>();
        var router = new RoutingAgentRunner(p => { created.Add(p); return new RecordingRunner(p.ToString(), log); });
        var (ctx, _) = ToolTests.Setup();

        await router.RunAsync(CriticOn(new ModelProfile(LlmProvider.AzureOpenAI, "gpt-4o")), "x", ctx);
        await router.RunAsync(AgentCatalog.Report(new ModelProfile(LlmProvider.Anthropic, "claude-opus-5-5")), "x", ctx);
        await router.RunAsync(CriticOn(new ModelProfile(LlmProvider.AzureOpenAI, "gpt-4o-mini")), "x", ctx);

        Assert.Equal(["AzureOpenAI:Critic", "Anthropic:Report", "AzureOpenAI:Critic"], log);
        Assert.Equal([LlmProvider.AzureOpenAI, LlmProvider.Anthropic], created); // one runner per provider, created lazily
    }

    [Fact]
    public void Openai_tool_mapping_is_strict_and_keeps_schema()
    {
        var tool = OpenAiAgentRunner.ToChatTool(ToolRegistry.CreateDefault().Get("set_objectives"));
        Assert.Equal("set_objectives", tool.FunctionName);
        Assert.True(tool.FunctionSchemaIsStrict);
        using var schema = JsonDocument.Parse(tool.FunctionParameters.ToString());
        SchemaAssert.StrictObject(schema.RootElement, "set_objectives(openai)");
    }

    [Fact]
    public async Task Mixed_provider_agent_set_wires_models_from_settings()
    {
        var s = LlmSettings.Parse("""
            { "models": { "A": { "provider": "Anthropic", "model": "claude-opus-5-5" },
                          "B": { "provider": "AzureOpenAI", "model": "gpt-4o" } },
              "defaultModel": "A", "agentModels": { "Critic": "B" } }
            """);
        var log = new List<string>();
        var set = AgentCatalog.CreateLlmAgentSet(new RoutingAgentRunner(p => new RecordingRunner(p.ToString(), log)), s.ResolveForAgent);
        var (ctx, _) = ToolTests.Setup();

        var critique = await set.Critic.RunAsync("x", ctx);

        Assert.Equal(CritiqueVerdict.Accept, critique.Verdict);
        Assert.Equal(["AzureOpenAI:Critic"], log);
        Assert.Contains("AzureOpenAI:gpt-4o", set.Critic.Name);
        Assert.Contains("Anthropic:claude-opus-5-5", set.Optimizer.Name);
    }
}
