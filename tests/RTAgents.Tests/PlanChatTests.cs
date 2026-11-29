using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using RTAgents.Core.Api;
using RTAgents.Core.Contracts;
using RTAgents.Server.Jobs;
using RTAgents.Tools;

namespace RTAgents.Tests;

/// <summary>Fake model endpoint: replays scripted Anthropic responses and records every request it receives.</summary>
public sealed class ScriptedLlm : HttpMessageHandler
{
    private readonly Queue<string> _responses = new();
    public List<string> Requests { get; } = [];
    public void Enqueue(params string[] responses) { foreach (var r in responses) _responses.Enqueue(r); }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var text = request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct);
        lock (Requests) Requests.Add(text);
        string body;
        lock (_responses) body = _responses.Count > 0 ? _responses.Dequeue() : throw new InvalidOperationException("No scripted LLM response left.");
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
    }

    private const string Usage = "\"usage\":{\"input_tokens\":10,\"output_tokens\":5,\"cache_creation_input_tokens\":0,\"cache_read_input_tokens\":0}";

    public static string ToolUse(string id, string tool, object input) =>
        """{"id":"msg_ID","type":"message","role":"assistant","model":"claude-opus-5-5","content":[{"type":"tool_use","id":"toolu_ID","name":"TOOL","input":INPUT}],"stop_reason":"tool_use","stop_sequence":null,USAGE}"""
            .Replace("ID", id).Replace("TOOL", tool).Replace("INPUT", JsonSerializer.Serialize(input)).Replace("USAGE", Usage);

    public static string Final(string id, object answer) =>
        """{"id":"msg_ID","type":"message","role":"assistant","model":"claude-opus-5-5","content":[{"type":"text","text":TEXT}],"stop_reason":"end_turn","stop_sequence":null,USAGE}"""
            .Replace("ID", id).Replace("USAGE", Usage).Replace("TEXT", JsonSerializer.Serialize(JsonSerializer.Serialize(answer)));
}

public sealed class ChatServerFactory : WebApplicationFactory<Program>
{
    public string DataDir { get; } = Path.Combine(Path.GetTempPath(), "rtagents-chat-" + Guid.NewGuid().ToString("N")[..8]);
    public ScriptedLlm Llm { get; } = new();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        Directory.CreateDirectory(DataDir);
        var settings = Path.Combine(DataDir, "ai-settings.json");
        File.WriteAllText(settings, """{ "providers": { "anthropic": { "apiKey": "test-key" } }, "defaultModel": "Claude Opus 5.5" }""");
        builder.UseEnvironment("Development");
        builder.UseSetting("RTAgents:DataDirectory", DataDir);
        builder.UseSetting("RTAgents:LlmSettingsPath", settings);
        builder.ConfigureTestServices(s => s.AddSingleton(new LlmTransport(() => Llm)));
    }

    public HttpClient As(string user, params string[] groups)
    {
        var c = CreateClient();
        c.DefaultRequestHeaders.Add("X-RTAgents-User", user);
        c.DefaultRequestHeaders.Add("X-RTAgents-Groups", string.Join(",", groups));
        return c;
    }
}

public class PlanChatTests : IClassFixture<ChatServerFactory>
{
    private readonly ChatServerFactory _f;
    public PlanChatTests(ChatServerFactory f) => _f = f;

    private async Task<string> JobAwaitingPlanReview()
    {
        var alice = _f.As("alice", "RT-Planners");
        var job = await (await alice.PostAsJsonAsync("/api/jobs", new { label = "chat", mode = "offline" })).Content.ReadFromJsonAsync<JsonObject>();
        var id = job!["id"]!.ToString();
        await WaitFor(alice, id, j => j["job"]!["pendingReview"]?["kind"]?.ToString() == "spec");
        await alice.PostAsJsonAsync($"/api/jobs/{id}/review", new { approve = true });
        await WaitFor(alice, id, j => j["job"]!["pendingReview"]?["kind"]?.ToString() == "plan");
        return id;
    }

    [Fact]
    public async Task Assistant_answers_from_recorded_job_data_with_read_only_tools()
    {
        var id = await JobAwaitingPlanReview();
        var bob = _f.As("bob", "RT-Physics");
        var before = _f.Llm.Requests.Count;
        _f.Llm.Enqueue(
            ScriptedLlm.ToolUse("1", "get_iteration_details", new { iteration = 1 }),
            ScriptedLlm.ToolUse("2", "get_dvh_metrics", new { structureId = "RECTUM", metrics = new[] { "V60Gy", "Dmean" } }),
            ScriptedLlm.Final("3", new
            {
                answer = "Iteration #1 meets all goals; RECTUM V60Gy is the tightest at 14.7 % against 15 %.",
                referencedIterations = new[] { 1 },
                suggestedChangeRequest = "Tighten the zRECTUM_OPT objective at 60 Gy to gain margin on RECTUM V60Gy.",
            }));

        var resp = await bob.PostAsJsonAsync($"/api/jobs/{id}/chat", new { message = "Why is rectum V60Gy so close to the limit?" });
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        var answer = await resp.Content.ReadFromJsonAsync<ChatMessage>(Core.RtJson.Compact);
        Assert.Equal("assistant", answer!.Role);
        Assert.Contains("V60Gy", answer.Text);
        Assert.Equal([1], answer.ReferencedIterations);
        Assert.NotNull(answer.SuggestedChangeRequest);

        // The model saw the question, the read-only toolset only, and real recorded data in the tool results.
        var calls = _f.Llm.Requests.Skip(before).ToList();
        Assert.Equal(3, calls.Count);
        using var first = JsonDocument.Parse(calls[0]);
        var tools = first.RootElement.GetProperty("tools").EnumerateArray().Select(t => t.GetProperty("name").GetString()).ToList();
        Assert.Contains("compare_iterations", tools);
        Assert.Contains("get_review_history", tools);
        Assert.DoesNotContain("set_objectives", tools);
        Assert.DoesNotContain("run_optimization", tools);
        Assert.Contains("Why is rectum V60Gy so close", calls[0]);
        Assert.Contains("\\u0022isPlanInTps\\u0022:true", calls[1].Replace("\\\"", "\\u0022"));   // iteration details came back
        Assert.Contains("V60Gy", calls[2]);                                                         // DVH metric from dvh.json

        // Stored, visible to everyone who can view the job, audited.
        var sam = _f.As("sam", "RT-Therapists-Sim");
        var chat = await sam.GetFromJsonAsync<List<ChatMessage>>($"/api/jobs/{id}/chat", Core.RtJson.Compact);
        Assert.Equal(["user", "assistant"], chat!.Select(m => m.Role));
        Assert.Equal("bob", chat![0].Author);
        var audit = await bob.GetStringAsync($"/api/jobs/{id}/audit");
        Assert.Contains("chat.question", audit);
        Assert.Contains("chat.answer", audit);
    }

    [Fact]
    public async Task Asking_needs_permission_and_identifiers_never_reach_the_model()
    {
        var id = await JobAwaitingPlanReview();
        var before = _f.Llm.Requests.Count;

        var sam = _f.As("sam", "RT-Therapists-Sim");
        Assert.Equal(HttpStatusCode.Forbidden, (await sam.PostAsJsonAsync($"/api/jobs/{id}/chat", new { message = "hello" })).StatusCode);

        var carol = _f.As("carol", "RT-Physicians");
        var phi = await carol.PostAsJsonAsync($"/api/jobs/{id}/chat", new { message = "Is this the plan for MRN 12345678?" });
        Assert.Equal(HttpStatusCode.BadRequest, phi.StatusCode);
        Assert.Contains("identifier", await phi.Content.ReadAsStringAsync());
        Assert.DoesNotContain("12345678", await phi.Content.ReadAsStringAsync());

        Assert.Equal(before, _f.Llm.Requests.Count);                                                // nothing sent
        Assert.Empty(await carol.GetFromJsonAsync<List<ChatMessage>>($"/api/jobs/{id}/chat", Core.RtJson.Compact) ?? []);
        Assert.Equal(HttpStatusCode.BadRequest, (await carol.PostAsJsonAsync($"/api/jobs/{id}/chat", new { message = "  " })).StatusCode);
    }

    private static async Task WaitFor(HttpClient c, string id, Func<JsonObject, bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (DateTime.UtcNow < deadline)
        {
            if (condition((await c.GetFromJsonAsync<JsonObject>($"/api/jobs/{id}"))!)) return;
            await Task.Delay(50);
        }
        Assert.Fail("Timed out.");
    }
}

public class RecordedPlanTests
{
    [Fact]
    public async Task Recorded_plan_serves_dvh_and_refuses_changes()
    {
        var ctx = new PlanningContext { Case = RTAgents.Tps.Simulator.SimulatedCase.Prostate("job-rec").Info };
        var dvh = new DvhExport(null, [new DvhSeries("RECTUM", [[0, 100], [30, 60], [60, 15], [70, 0]])]);
        var tps = new RecordedPlanSession(ctx, dvh);

        var curve = await tps.GetDvhAsync("rectum");
        Assert.InRange(curve.VolumePercentAtDose(60), 14, 16);
        await Assert.ThrowsAsync<RTAgents.Tps.Abstractions.TpsException>(() => tps.SetObjectivesAsync(RTAgents.Core.Domain.ObjectiveSet.Empty));
        await Assert.ThrowsAsync<RTAgents.Tps.Abstractions.TpsException>(() => tps.OptimizeAsync(new RTAgents.Tps.Abstractions.OptimizationOptions()));
        await Assert.ThrowsAsync<RTAgents.Tps.Abstractions.TpsException>(() => tps.GetDvhAsync("bladder"));
    }
}

public class PlanChatWithoutLlmTests : IClassFixture<ServerFactory>
{
    private readonly ServerFactory _f;
    public PlanChatWithoutLlmTests(ServerFactory f) => _f = f;

    [Fact]
    public async Task Missing_llm_settings_give_a_clear_503_not_a_server_error()
    {
        var alice = _f.As("alice", "RT-Planners");
        var job = await (await alice.PostAsJsonAsync("/api/jobs", new { mode = "offline" })).Content.ReadFromJsonAsync<JsonObject>();
        var id = job!["id"]!.ToString();
        var deadline = DateTime.UtcNow.AddSeconds(20);
        while (DateTime.UtcNow < deadline && (await alice.GetFromJsonAsync<JsonObject>($"/api/jobs/{id}"))!["job"]!["pendingReview"] is null)
            await Task.Delay(50);

        var resp = await alice.PostAsJsonAsync($"/api/jobs/{id}/chat", new { message = "What did the critic say?" });
        Assert.Equal(HttpStatusCode.ServiceUnavailable, resp.StatusCode);
        Assert.Contains("LLM provider", await resp.Content.ReadAsStringAsync());

        var llmJob = await alice.PostAsJsonAsync("/api/jobs", new { mode = "llm" });
        Assert.Equal(HttpStatusCode.BadRequest, llmJob.StatusCode);
        Assert.Contains("not available", await llmJob.Content.ReadAsStringAsync());
        await alice.PostAsync($"/api/jobs/{id}/cancel", null);
    }
}
