using RTAgents.Agents;
using RTAgents.Agents.Heuristic;
using RTAgents.Core.Audit;
using RTAgents.Core.Contracts;
using RTAgents.Core.Privacy;
using RTAgents.Core.Protocols;
using RTAgents.Llm;
using RTAgents.Llm.Providers;
using RTAgents.Orchestration;
using RTAgents.QA;
using RTAgents.Tools;
using RTAgents.Tps.Abstractions;
using RTAgents.Tps.EsapiService;
using RTAgents.Tps.Simulator;

// Usage:
//   dotnet run --project src/RTAgents.Cli -- [--mode offline|llm] [--settings ai-settings.json]
//          [--model "<profile>"] [--agent-model Critic="<profile>"]... [--seed 42] [--max-opt 12] [--interactive] [--out runs]
//          [--tps simulator|esapi] [--job job.json] [--tps-settings tps-settings.json] [--vault identity-vault.bin] [--probe]
//
//   offline : rule-based agents, no API calls (default). Deterministic.
//   llm     : LLM agents; provider/model per agent from ai-settings.json (Anthropic, Azure OpenAI, OpenAI, Google).
//             Costs API tokens. "claude" is accepted as an alias.
//   --tps esapi : plan in Eclipse through the AIService bridge (job.json names patient/course/plan).
//   --probe     : read-only check of the Eclipse connection and response formats; changes nothing.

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

// ---- TPS: simulator or the Eclipse bridge ------------------------------------------------------------------
ITpsSession tps;
IPlanReportProvider? reportProvider = null;
PhiGuard phiGuard = PhiGuard.Generic();   // simulator: no real patient, generic rules only
string tpsLabel;
if (opts.Tps == "esapi")
{
    if (opts.JobPath is null) { Console.Error.WriteLine("--tps esapi needs --job FILE (see job.example.json)."); return 2; }
    EsapiServiceSettings tpsSettings;
    EsapiJob job;
    try
    {
        tpsSettings = EsapiServiceSettings.Load(opts.TpsSettingsPath);
        job = EsapiJob.Load(opts.JobPath);
        tpsSettings.GetSystem(job.System);
    }
    catch (Exception ex) when (ex is IOException or InvalidDataException or InvalidOperationException or System.Text.Json.JsonException)
    {
        Console.Error.WriteLine($"Eclipse configuration problem: {ex.Message}");
        return 2;
    }
    var system = tpsSettings.GetSystem(job.System);

    // Pseudonym for this patient. Persisted (encrypted) when RTAGENTS_VAULT_KEY is set; otherwise per run only.
    IIdentityVault vault;
    if (Environment.GetEnvironmentVariable("RTAGENTS_VAULT_KEY") is { Length: > 0 })
        vault = new EncryptedFileIdentityVault(opts.VaultPath, EncryptedFileIdentityVault.KeyFromEnvironment());
    else
    {
        Console.WriteLine("Note: RTAGENTS_VAULT_KEY not set — the patient pseudonym is not saved between runs.");
        vault = new InMemoryIdentityVault();
    }
    var identity = new PatientIdentity(job.PatientId, job.PatientFirstName, job.PatientLastName, job.PatientDateOfBirth);
    var entry = await vault.GetOrCreateAsync(identity);
    phiGuard = PhiGuard.Generic().ForPatient(identity);

    var client = new MaiteClient(MaiteClient.CreateHttpClient(system, tpsSettings.RequestTimeoutSec), job.PatientId, entry.Pseudonym);

    if (opts.Probe)
    {
        // Raw responses contain the real patient ID: keep them in runs/ (git-ignored, local).
        var probePath = Path.Combine(opts.OutRoot, $"{DateTime.Now:yyyyMMdd-HHmmss}_probe_{entry.Pseudonym}.json");
        Console.WriteLine($"Probing Eclipse system '{job.System}' ({system.BaseUrl}) — read-only.");
        var steps = await EsapiProbe.RunAsync(client, tpsSettings, job, probePath);
        foreach (var st in steps) Console.WriteLine($"  {(st.Ok ? "✓" : "✗")} {st.Name,-22} {st.Note}");
        Console.WriteLine($"Raw responses: {probePath} (contains the patient ID — keep local).");
        return steps.All(st => st.Ok) ? 0 : 1;
    }
    if (!system.AllowWrites)
    {
        Console.Error.WriteLine($"Eclipse system '{job.System}' is read-only (allowWrites=false). Use --probe, or plan on a system that allows writes.");
        return 2;
    }
    tps = new EsapiServiceTpsSession(client, tpsSettings, job, jobId);
    if (tpsSettings.Reports.Count > 0)
        reportProvider = new AiServiceReportProvider(MaiteClient.CreateHttpClient(system, 120), tpsSettings, job, entry.Pseudonym);
    tpsLabel = $"Eclipse '{job.System}' patient {entry.Pseudonym} plan {job.PlanId}";
}
else
{
    if (opts.Probe) { Console.Error.WriteLine("--probe needs --tps esapi."); return 2; }
    tps = new SimulatorTpsSession(SimulatedCase.Prostate(jobId, opts.Seed));
    tpsLabel = $"simulator prostate case (seed {opts.Seed})";
}

var outDir = Path.Combine(opts.OutRoot, $"{DateTime.Now:yyyyMMdd-HHmmss}_{jobId}");
Directory.CreateDirectory(outDir);

var protocols = ProtocolLibrary.LoadFromDirectory(Path.Combine(AppContext.BaseDirectory, "protocols"));
var registry = ToolRegistry.CreateDefault();
IAuditSink audit = new JsonlAuditSink(Path.Combine(outDir, "audit.jsonl"));

AgentSet agents = llm is null
    ? HeuristicAgentSet.Create(registry)
    : AgentCatalog.CreateLlmAgentSet(LlmRunnerFactory.Create(llm, registry, audit, phiGuard, jobId), llm.ResolveForAgent);

IHumanReviewGate gate = opts.Interactive ? new ConsoleReviewGate(Console.In, Console.Out, outDir) : new AutoApproveGate();
var workflow = new PlanningWorkflow(agents, protocols, new QaEngine(), gate, audit,
    new WorkflowOptions(MaxOptimizations: opts.MaxOptimizations, OutputDirectory: outDir, Reports: reportProvider));
workflow.Progress += msg => Console.WriteLine($"[{DateTime.Now:HH:mm:ss}] {msg}");

Console.WriteLine($"RTAgents — job {jobId} — mode {opts.Mode} — {tpsLabel}");
using var cts = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };

WorkflowResult result;
await using (tps) result = await workflow.RunAsync(tps, cts.Token);

Console.WriteLine();
if (!opts.Interactive && result.ReportMarkdown.Length > 0) Console.WriteLine(result.ReportMarkdown);
Console.WriteLine(result.Succeeded ? "✓ Draft plan ready for review." : $"✗ Workflow failed: {result.Context.FailureReason}");
Console.WriteLine($"Artifacts: {outDir} (report.md, context.json, audit.jsonl{(result.Context.ExternalReports.Count > 0 ? ", reports/" : "")})");
foreach (var r in result.Context.ExternalReports)
    Console.WriteLine($"  {(r.Status == ExternalReportStatus.Completed ? "📄" : "⚠️")} {r.Name}: {r.Status}{(r.File is null ? "" : $" — {Path.Combine(outDir, r.File)}")} — review before sign-off");
return result.Succeeded ? 0 : 1;

internal sealed record CliOptions(
    string Mode, int Seed, int MaxOptimizations, bool Interactive, string OutRoot,
    string? SettingsPath, string? Model, IReadOnlyList<(string Agent, string Profile)> AgentModels,
    string Tps, string? JobPath, string? TpsSettingsPath, string VaultPath, bool Probe)
{
    public static CliOptions Parse(string[] args)
    {
        string mode = "offline", outRoot = "runs", tps = "simulator", vault = "identity-vault.bin";
        string? settings = null, model = null, job = null, tpsSettings = null;
        int seed = 42, maxOpt = 12;
        bool interactive = false, probe = false;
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
                case "--tps": tps = args[++i].ToLowerInvariant(); break;
                case "--job": job = args[++i]; break;
                case "--tps-settings": tpsSettings = args[++i]; break;
                case "--vault": vault = args[++i]; break;
                case "--probe": probe = true; break;
                default: throw new ArgumentException($"Unknown argument '{args[i]}'.");
            }
        }
        if (mode == "claude") mode = "llm";
        if (mode is not ("offline" or "llm")) throw new ArgumentException($"Unknown mode '{mode}'. Use offline or llm.");
        if (tps is not ("simulator" or "esapi")) throw new ArgumentException($"Unknown TPS '{tps}'. Use simulator or esapi.");
        return new CliOptions(mode, seed, maxOpt, interactive, outRoot, settings, model, agentModels, tps, job, tpsSettings, vault, probe);
    }
}
