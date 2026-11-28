using System.Collections.Concurrent;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Options;
using RTAgents.Agents;
using RTAgents.Agents.Heuristic;
using RTAgents.Core.Api;
using RTAgents.Core.Audit;
using RTAgents.Core.Privacy;
using RTAgents.Core.Protocols;
using RTAgents.Llm;
using RTAgents.Llm.Providers;
using RTAgents.Orchestration;
using RTAgents.QA;
using RTAgents.Server.Security;
using RTAgents.Tools;
using RTAgents.Tps.Simulator;

namespace RTAgents.Server.Jobs;

/// <summary>Bound from <c>RTAgents</c> in appsettings.</summary>
public sealed class ServerOptions
{
    /// <summary>Holds jobs.db and one run folder per job (report.md, context.json, audit.jsonl, reports/).</summary>
    public string DataDirectory { get; set; } = "data";
    public string? LlmSettingsPath { get; set; }
    public int MaxConcurrentJobs { get; set; } = 2;
    public AuthOptions Auth { get; set; } = new();
}

public sealed class AuthOptions
{
    /// <summary>"Negotiate" (Windows sign-in, production) or "Development" (header sign-in, refused outside Development).</summary>
    public string Mode { get; set; } = "Negotiate";
}

public sealed class JobsHub : Hub;

/// <summary>
/// Starts planning workflows in the background and keeps the live ones in memory (their review gates, cancellation).
/// Durable state goes to <see cref="JobStore"/>; live updates go to SignalR clients as "jobEvent".
/// </summary>
public sealed class JobRunner
{
    private sealed record Live(WebReviewGate Gate, CancellationTokenSource Cts, Task Task);

    private readonly JobStore _store;
    private readonly ServerOptions _options;
    private readonly AccessResolver _access;
    private readonly IHubContext<JobsHub> _hub;
    private readonly ILogger<JobRunner> _log;
    private readonly ProtocolLibrary _protocols;
    private readonly SemaphoreSlim _slots;
    private readonly ConcurrentDictionary<string, Live> _live = new();

    public JobRunner(JobStore store, IOptions<ServerOptions> options, AccessResolver access, IHubContext<JobsHub> hub, ILogger<JobRunner> log)
    {
        _store = store;
        _options = options.Value;
        _access = access;
        _hub = hub;
        _log = log;
        _protocols = ProtocolLibrary.LoadFromDirectory(Path.Combine(AppContext.BaseDirectory, "protocols"));
        _slots = new SemaphoreSlim(Math.Max(1, _options.MaxConcurrentJobs));
        var interrupted = store.MarkUnfinishedAsInterrupted();
        if (interrupted > 0) log.LogWarning("{n} job(s) were running when the server stopped; marked Interrupted.", interrupted);
    }

    public WebReviewGate? GateFor(string jobId) => _live.TryGetValue(jobId, out var l) ? l.Gate : null;

    public (JobRecord? Job, string? Error) Start(StartJobRequest req, string user)
    {
        var mode = req.Mode.ToLowerInvariant();
        if (mode is not ("offline" or "llm")) return (null, "mode must be 'offline' or 'llm'.");
        if (!req.Tps.Equals("simulator", StringComparison.OrdinalIgnoreCase))
            return (null, "The server runs simulator jobs for now; Eclipse jobs (tps 'esapi') come with patient selection in the UI. Use the CLI for Eclipse.");
        if (req.MaxOptimizations is < 1 or > 50) return (null, "maxOptimizations must be 1–50.");

        LlmSettings? llm = null;
        if (mode == "llm")
        {
            llm = LlmSettings.Load(_options.LlmSettingsPath);
            var errors = llm.Validate(AgentCatalog.AgentNames);
            if (errors.Count > 0) return (null, "LLM configuration problems: " + string.Join("; ", errors));
        }

        var id = "job-" + Pseudonyms.New()[3..];
        var runDir = Path.Combine(Path.GetFullPath(_options.DataDirectory), "runs", id);
        Directory.CreateDirectory(runDir);
        var now = DateTimeOffset.UtcNow;
        var job = new JobRecord(id, string.IsNullOrWhiteSpace(req.Label) ? $"Simulator prostate (seed {req.Seed})" : req.Label!.Trim(),
            user, now, now, JobStatus.Queued, "Queued", mode, "simulator", null, null, runDir);
        _store.Insert(job);
        Event(id, "created", user, $"Job created ({mode}, simulator seed {req.Seed}).");

        var gate = new WebReviewGate(id, _store, _access.Options, pending =>
        {
            _store.Update(id, status: pending is null ? JobStatus.Running : JobStatus.AwaitingReview, pending: pending, clearPending: pending is null);
            Event(id, pending is null ? "review.done" : "review.pending", "orchestrator",
                pending is null ? "Review decision received." : $"Awaiting {pending.Kind} review step {pending.Step}/{pending.TotalSteps}{(pending.Role is null ? "" : $" ({pending.Role})")}.");
        });
        var cts = new CancellationTokenSource();
        var task = Task.Run(() => RunAsync(job, req, llm, gate, cts.Token));
        _live[id] = new Live(gate, cts, task);
        return (job, null);
    }

    public bool Cancel(string jobId, string user)
    {
        if (!_live.TryGetValue(jobId, out var l)) return false;
        Event(jobId, "cancel", user, "Cancellation requested.");
        l.Cts.Cancel();
        return true;
    }

    /// <summary>For tests and graceful shutdown.</summary>
    public Task WhenFinished(string jobId) => _live.TryGetValue(jobId, out var l) ? l.Task : Task.CompletedTask;

    private async Task RunAsync(JobRecord job, StartJobRequest req, LlmSettings? llm, WebReviewGate gate, CancellationToken ct)
    {
        try
        {
            await _slots.WaitAsync(ct);
            try
            {
                _store.Update(job.Id, status: JobStatus.Running, phase: "Starting");
                var registry = ToolRegistry.CreateDefault();
                IAuditSink audit = new JsonlAuditSink(Path.Combine(job.RunDirectory, "audit.jsonl"));
                await audit.LogAsync(job.Id, "job.start", job.CreatedBy, new { req.Mode, req.Seed, req.MaxOptimizations }, ct);

                AgentSet agents = llm is null
                    ? HeuristicAgentSet.Create(registry)
                    : AgentCatalog.CreateLlmAgentSet(LlmRunnerFactory.Create(llm, registry, audit, PhiGuard.Generic(), job.Id), llm.ResolveForAgent);

                var workflow = new PlanningWorkflow(agents, _protocols, new QaEngine(), gate, audit,
                    new WorkflowOptions(MaxOptimizations: req.MaxOptimizations, OutputDirectory: job.RunDirectory));
                workflow.Progress += msg =>
                {
                    var phase = msg.StartsWith("→ ") ? msg[2..].Split(' ')[0] : null;
                    if (phase is not null) _store.Update(job.Id, phase: phase);
                    Event(job.Id, "progress", "orchestrator", msg);
                };

                await using var tps = new SimulatorTpsSession(SimulatedCase.Prostate(job.Id, req.Seed));
                var result = await workflow.RunAsync(tps, ct);
                _store.Update(job.Id, status: result.Succeeded ? JobStatus.Completed : JobStatus.Failed,
                    phase: result.Context.Phase.ToString(), clearPending: true, failure: result.Context.FailureReason);
                Event(job.Id, result.Succeeded ? "completed" : "failed", "orchestrator",
                    result.Succeeded ? "Draft plan ready." : $"Failed: {result.Context.FailureReason}");
            }
            finally { _slots.Release(); }
        }
        catch (OperationCanceledException)
        {
            _store.Update(job.Id, status: JobStatus.Cancelled, clearPending: true, failure: "Cancelled.");
            Event(job.Id, "cancelled", "orchestrator", "Job cancelled.");
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "Job {id} crashed", job.Id);
            _store.Update(job.Id, status: JobStatus.Failed, clearPending: true, failure: $"{ex.GetType().Name}: {ex.Message}");
            Event(job.Id, "failed", "orchestrator", $"{ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            _live.TryRemove(job.Id, out _);
        }
    }

    private void Event(string jobId, string kind, string actor, string message)
    {
        var id = _store.AddEvent(jobId, kind, actor, message);
        var j = _store.Get(jobId);
        _ = _hub.Clients.All.SendAsync("jobEvent", new JobEventMessage(id, jobId, kind, actor, message, j?.Status, j?.Phase));
    }
}
