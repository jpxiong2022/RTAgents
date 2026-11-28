using RTAgents.Agents;
using RTAgents.Agents.Heuristic;
using RTAgents.Core.Audit;
using RTAgents.Core.Privacy;
using RTAgents.Core.Protocols;
using RTAgents.Llm;
using RTAgents.Llm.Providers;
using RTAgents.Orchestration;
using RTAgents.QA;
using RTAgents.Tools;
using RTAgents.Tps.Simulator;

// Usage:
//   dotnet run --project src/RTAgents.Cli -- [--mode offline|llm] [--settings ai-settings.json]
//          [--model "<profile>"] [--agent-model Critic="<profile>"]... [--seed 42] [--max-opt 12] [--interactive] [--out runs]
//
//   offline : rule-based agents, no API calls (default). Deterministic.
//   llm     : LLM agents; provider/model per agent from ai-settings.json (Anthropic, Azure OpenAI, OpenAI, Google).
//             Costs API tokens. "claude" is accepted as an alias.

var opts = CliOptions.Parse(args);

LlmSettings? llm = null;
if (opts.Mode == "llm")
{
    llm = LlmSettings.Load(opts.SettingsPath);
    if (opts.Model is not null) llm.DefaultModel = opts.Model;
    foreach (var (agent, profile) in opts.AgentModels) llm.AgentModels[agent] = profile;

    var errors = llm.Validate(AgentCatalog.AgentNames);
    if (errors.Count > 0)
    {
        Console.Error.WriteLine("LLM configuration problems:\n  - " + string.Join("\n  - ", errors));
        Console.Error.WriteLine($"Copy ai-settings.example.json to {LlmSettings.DefaultFileName} and fill it in, or set the environment variables.");
        return 2;
    }
    Console.WriteLine("Agent models:");
    foreach (var a in AgentCatalog.AgentNames) Console.WriteLine($"  {a,-14} {llm.ResolveForAgent(a).Describe()}");
}

// The job id is sent to the model, so it is random and has no long digit runs (which the PHI guard would
// treat as an MRN). The local folder name carries the timestamp instead.
var jobId = "job-" + Pseudonyms.New()[3..];
var outDir = Path.Combine(opts.OutRoot, $"{DateTime.Now:yyyyMMdd-HHmmss}_{jobId}");
Directory.CreateDirectory(outDir);

var protocols = ProtocolLibrary.LoadFromDirectory(Path.Combine(AppContext.BaseDirectory, "protocols"));
var registry = ToolRegistry.CreateDefault();
IAuditSink audit = new JsonlAuditSink(Path.Combine(outDir, "audit.jsonl"));

AgentSet agents = llm is null
    ? HeuristicAgentSet.Create(registry)
    // Generic PHI rules only: the simulator case has no real patient. With the ESAPI gateway, use
    // PhiGuard.Generic().ForPatient(identity) with the identity from the vault.
    : AgentCatalog.CreateLlmAgentSet(LlmRunnerFactory.Create(llm, registry, audit, PhiGuard.Generic(), jobId), llm.ResolveForAgent);

IHumanReviewGate gate = opts.Interactive ? new ConsoleReviewGate(Console.In, Console.Out) : new AutoApproveGate();
var workflow = new PlanningWorkflow(agents, protocols, new QaEngine(), gate, audit,
    new WorkflowOptions(MaxOptimizations: opts.MaxOptimizations, OutputDirectory: outDir));
workflow.Progress += msg => Console.WriteLine($"[{DateTime.Now:HH:mm:ss}] {msg}");

Console.WriteLine($"RTAgents — job {jobId} — mode {opts.Mode} — simulator prostate case (seed {opts.Seed})");
await using var tps = new SimulatorTpsSession(SimulatedCase.Prostate(jobId, opts.Seed));
using var cts = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };

var result = await workflow.RunAsync(tps, cts.Token);

Console.WriteLine();
if (!opts.Interactive && result.ReportMarkdown.Length > 0) Console.WriteLine(result.ReportMarkdown);
Console.WriteLine(result.Succeeded ? "✓ Draft plan ready for review." : $"✗ Workflow failed: {result.Context.FailureReason}");
Console.WriteLine($"Artifacts: {outDir} (report.md, context.json, audit.jsonl)");
return result.Succeeded ? 0 : 1;

internal sealed record CliOptions(
    string Mode, int Seed, int MaxOptimizations, bool Interactive, string OutRoot,
    string? SettingsPath, string? Model, IReadOnlyList<(string Agent, string Profile)> AgentModels)
{
    public static CliOptions Parse(string[] args)
    {
        string mode = "offline", outRoot = "runs";
        string? settings = null, model = null;
        int seed = 42, maxOpt = 12;
        bool interactive = false;
        var agentModels = new List<(string, string)>();
        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--mode": mode = args[++i].ToLowerInvariant(); break;
                case "--settings": settings = args[++i]; break;
                case "--model": model = args[++i]; break;
                case "--agent-model":
                    var kv = args[++i].Split('=', 2);
                    if (kv.Length != 2) throw new ArgumentException("--agent-model expects Agent=\"Profile name\"");
                    agentModels.Add((kv[0].Trim(), kv[1].Trim().Trim('"')));
                    break;
                case "--seed": seed = int.Parse(args[++i]); break;
                case "--max-opt": maxOpt = int.Parse(args[++i]); break;
                case "--interactive": interactive = true; break;
                case "--out": outRoot = args[++i]; break;
                default: throw new ArgumentException($"Unknown argument '{args[i]}'.");
            }
        }
        if (mode == "claude") mode = "llm";
        if (mode is not ("offline" or "llm")) throw new ArgumentException($"Unknown mode '{mode}'. Use offline or llm.");
        return new CliOptions(mode, seed, maxOpt, interactive, outRoot, settings, model, agentModels);
    }
}
