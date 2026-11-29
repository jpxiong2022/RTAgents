using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Options;
using RTAgents.Agents;
using RTAgents.Core;
using RTAgents.Core.Api;
using RTAgents.Core.Audit;
using RTAgents.Core.Contracts;
using RTAgents.Core.Privacy;
using RTAgents.Core.Protocols;
using RTAgents.Llm;
using RTAgents.Llm.Providers;
using RTAgents.Server.Security;
using RTAgents.Tools;

namespace RTAgents.Server.Jobs;

/// <summary>Replaces the LLM network transport (tests). Null in production.</summary>
public sealed class LlmTransport(Func<HttpMessageHandler>? handler = null)
{
    public Func<HttpMessageHandler>? Handler { get; } = handler;
}

public sealed class PlanChatException(int statusCode, string message) : Exception(message)
{
    public int StatusCode { get; } = statusCode;
}

/// <summary>
/// "Ask about this plan": answers reviewers' questions with the PlanAssistant agent, which only has read-only tools over
/// the job's recorded data (context.json, dvh.json, reviews, activity). Questions and answers are stored, audited and
/// pushed to other viewers. Model calls go through the same PHI guard as planning.
/// </summary>
public sealed class PlanChatService(
    JobStore store, IOptions<ServerOptions> options, AccessResolver access, LlmTransport transport,
    IHubContext<JobsHub> hub, ILogger<PlanChatService> log)
{
    private const int HistoryMessages = 10;
    private const int MaxQuestionLength = 2000;
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _locks = new();
    private readonly ProtocolLibrary _protocols = ProtocolLibrary.LoadFromDirectory(Path.Combine(AppContext.BaseDirectory, "protocols"));

    public async Task<ChatMessage> AskAsync(string jobId, UserAccess user, string question, CancellationToken ct)
    {
        question = question.Trim();
        if (question.Length == 0) throw new PlanChatException(400, "Ask a question.");
        if (question.Length > MaxQuestionLength) throw new PlanChatException(400, $"Questions are limited to {MaxQuestionLength} characters.");
        var job = store.Get(jobId) ?? throw new PlanChatException(404, "Job not found.");

        // The question goes to an external model: refuse identifiers before anything is stored or sent.
        var guard = PhiGuard.Generic();
        if (guard.Scan(question) is { } finding)
            throw new PlanChatException(400, $"Your question contains a {finding.Kind}. Patient identifiers must not be sent to the AI; rephrase without it.");

        var (llm, llmError) = LlmConfig.Load(options.Value.LlmSettingsPath, [AgentCatalog.PlanAssistantName]);
        if (llm is null) throw new PlanChatException(503, "Plan chat needs an LLM provider. " + llmError);

        var sem = _locks.GetOrAdd(jobId, _ => new SemaphoreSlim(1, 1));
        await sem.WaitAsync(ct);
        try
        {
            var context = await ReadAsync<PlanningContext>(Path.Combine(job.RunDirectory, "context.json"), ct)
                          ?? throw new PlanChatException(409, "This job has no recorded plan data yet; try again once intake has finished.");
            var dvh = await ReadAsync<DvhExport>(Path.Combine(job.RunDirectory, "dvh.json"), ct);
            var history = store.Chat(jobId);
            var asked = store.AddChat(jobId, "user", user.Name, question, [], null);
            Notify(jobId, $"{user.Name} asked the plan assistant.");

            IAuditSink audit = new JsonlAuditSink(Path.Combine(job.RunDirectory, "audit.jsonl"));
            await audit.LogAsync(jobId, "chat.question", user.Name, new { asked.Id, question }, ct);

            var registry = ToolRegistry.CreateDefault().With(
                new ReviewHistoryTool(store.Reviews(jobId), access.Options.ApprovalChain),
                new ActivityLogTool(store.Events(jobId)));
            var runner = LlmRunnerFactory.Create(llm, registry, audit, guard, jobId, transport.Handler?.Invoke());
            var agent = AgentCatalog.PlanAssistant(llm.ResolveForAgent(AgentCatalog.PlanAssistantName));
            var tools = new ToolContext(new RecordedPlanSession(context, dvh), context, _protocols, new ToolBudget(0), audit, AgentCatalog.PlanAssistantName);

            PlanAnswer answer;
            try
            {
                var result = await runner.RunAsync(agent, BuildInput(job, context, history, question), tools, ct);
                answer = RtJson.Deserialize<PlanAnswer>(result.FinalJson);
            }
            catch (Exception ex) when (FindPhi(ex) is { } leak)
            {
                // A tool result or history carried an identifier: nothing was sent. Tell the user without repeating it.
                log.LogWarning("Plan chat for {job} blocked by PHI guard ({kind}).", jobId, leak.Kind);
                answer = new PlanAnswer($"I can't answer that: the request to the AI was blocked because it would have contained a {leak.Kind}.", [], null);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log.LogError(ex, "Plan chat for {job} failed", jobId);
                answer = new PlanAnswer($"The plan assistant could not answer ({ex.GetType().Name}: {ex.Message}).", [], null);
            }

            var reply = store.AddChat(jobId, "assistant", AgentCatalog.PlanAssistantName, answer.Answer,
                answer.ReferencedIterations, string.IsNullOrWhiteSpace(answer.SuggestedChangeRequest) ? null : answer.SuggestedChangeRequest);
            await audit.LogAsync(jobId, "chat.answer", AgentCatalog.PlanAssistantName,
                new { reply.Id, answer.Answer, answer.ReferencedIterations, answer.SuggestedChangeRequest }, ct);
            Notify(jobId, "The plan assistant answered.");
            return reply;
        }
        finally { sem.Release(); }
    }

    private static string BuildInput(JobRecord job, PlanningContext ctx, IReadOnlyList<ChatMessage> history, string question)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"Job {job.Id}: status {job.Status}, phase {job.Phase}. {ctx.Iterations.Count} optimization iteration(s); " +
                      $"plan in the TPS now: iteration #{ctx.SelectedIteration?.Index.ToString() ?? "none"}.");
        if (ctx.HumanComments.Count > 0) sb.AppendLine("Reviewer change requests so far: " + string.Join(" | ", ctx.HumanComments));
        var recent = history.TakeLast(HistoryMessages).ToList();
        if (recent.Count > 0)
        {
            sb.AppendLine("\nConversation so far:");
            foreach (var m in recent) sb.AppendLine($"[{(m.Role == "user" ? $"{m.Author} (reviewer)" : "assistant")}] {m.Text}");
        }
        sb.AppendLine($"\nQuestion: {question}");
        return sb.ToString();
    }

    private static async Task<T?> ReadAsync<T>(string path, CancellationToken ct) where T : class
    {
        // The workflow may be rewriting the file (checkpoint); retry briefly on a partial read.
        for (int attempt = 0; ; attempt++)
        {
            if (!File.Exists(path)) return null;
            try { return RtJson.Deserialize<T>(await AtomicFile.ReadAllTextAsync(path, ct)); }
            catch (Exception) when (attempt < 3) { await Task.Delay(100, ct); }
        }
    }

    private static PhiLeakException? FindPhi(Exception? e)
    {
        for (; e is not null; e = e.InnerException) if (e is PhiLeakException p) return p;
        return null;
    }

    private void Notify(string jobId, string message)
    {
        var id = store.AddEvent(jobId, "chat", "plan-chat", message);
        var j = store.Get(jobId);
        _ = hub.Clients.All.SendAsync("jobEvent", new JobEventMessage(id, jobId, "chat", "plan-chat", message, j?.Status, j?.Phase));
    }
}

/// <summary>Reviews (who approved / requested changes, when, with what comment) — data held by the server.</summary>
public sealed class ReviewHistoryTool(IReadOnlyList<ReviewRecord> reviews, IReadOnlyList<string> chain) : AgentTool<NoInput>
{
    public override string Name => "get_review_history";
    public override string Description =>
        "Human review decisions on this job (spec approval, each approval-chain step, change requests with comments), plus the " +
        "approval chain order, critic verdicts, deterministic QA findings and institutional report statuses.";
    protected override string SchemaJson => """{"type":"object","properties":{},"required":[],"additionalProperties":false}""";

    protected override Task<object> ExecuteAsync(NoInput input, ToolContext ctx, CancellationToken ct) =>
        Task.FromResult<object>(new
        {
            approvalChain = chain,
            reviews = reviews.Select(r => new { r.Kind, r.Round, r.Step, r.Role, r.User, r.Approved, r.Comment, r.Utc }),
            critiques = ctx.Planning.Critiques,
            qa = ctx.Planning.QaFindings,
            institutionalReports = ctx.Planning.ExternalReports.Select(r => new { r.Name, r.Status }),
            reviewerRequests = ctx.Planning.HumanComments,
        });
}

public sealed record ActivityInput(int Last);

/// <summary>The job's progress log (phases, optimization rounds, critic verdicts, review events).</summary>
public sealed class ActivityLogTool(IReadOnlyList<JobEvent> events) : AgentTool<ActivityInput>
{
    public override string Name => "get_activity_log";
    public override string Description => "The job's most recent progress events (phase changes, critic verdicts, review events), oldest first.";
    protected override string SchemaJson => """
        {"type":"object","properties":{"last":{"type":"integer","description":"How many recent events (1-200)"}},"required":["last"],"additionalProperties":false}
        """;

    protected override Task<object> ExecuteAsync(ActivityInput input, ToolContext ctx, CancellationToken ct) =>
        Task.FromResult<object>(events.Where(e => e.Kind != "chat").TakeLast(Math.Clamp(input.Last, 1, 200))
            .Select(e => new { e.Utc, e.Kind, e.Actor, e.Message }));
}
