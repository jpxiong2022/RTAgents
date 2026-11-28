using System.Text.Json;
using RTAgents.Core;
using RTAgents.Core.Contracts;
using RTAgents.Core.Domain;
using RTAgents.Core.Knowledge;
using RTAgents.Tools;

namespace RTAgents.Agents.Heuristic;

// Rule-based stand-ins for every agent. Uses:
//  1. run the full pipeline offline (no API key, deterministic) for development and CI;
//  2. a baseline to benchmark the LLM agents against.
// They go through the same tools as the LLM agents, so budgets, validation and audit apply equally.

internal static class ToolCall
{
    public static async Task<JsonElement> InvokeAsync(ToolContext ctx, IAgentTool tool, object input, CancellationToken ct)
    {
        var outcome = await tool.InvokeAsync(JsonSerializer.SerializeToElement(input, RtJson.Compact), ctx, ct);
        if (outcome.IsError) throw new InvalidOperationException($"{tool.Name} failed: {outcome.Json}");
        return JsonDocument.Parse(outcome.Json).RootElement.Clone();
    }
}

public sealed class HeuristicIntakeAgent : IPlanningAgent<CaseSummary>
{
    public string Name => "Intake(heuristic)";

    public async Task<CaseSummary> RunAsync(string brief, ToolContext ctx, CancellationToken ct = default)
    {
        var info = await ctx.Tps.GetCaseAsync(ct);
        var structures = await ctx.Tps.GetStructuresAsync(ct);
        var mappings = new List<StructureMapping>();
        var issues = new List<string>();

        foreach (var s in structures.Where(s => s.IsClinicianContour))
        {
            if (s.IsEmpty) issues.Add($"Structure '{s.Id}' is empty.");
            if (s.Role == StructureRole.Target)
            {
                var std = s.Id.Equals(info.Prescription.TargetId, StringComparison.OrdinalIgnoreCase) ? "PTV" : s.Id;
                mappings.Add(new StructureMapping(s.Id, std, s.Role, 1.0));
                continue;
            }
            var hit = Tg263.Lookup(s.Id).FirstOrDefault();
            if (hit.StandardName is null) { issues.Add($"No TG-263 match for '{s.Id}'."); continue; }
            mappings.Add(new StructureMapping(s.Id, hit.StandardName, s.Role, hit.Confidence));
        }

        bool targetOk = structures.Any(s => s.Id.Equals(info.Prescription.TargetId, StringComparison.OrdinalIgnoreCase) && !s.IsEmpty);
        if (!targetOk) issues.Add($"Prescription target '{info.Prescription.TargetId}' missing or empty.");
        return new CaseSummary(mappings, issues, targetOk);
    }
}

public sealed class HeuristicProtocolAgent : IPlanningAgent<ProtocolSelection>
{
    public string Name => "Protocol(heuristic)";

    public async Task<ProtocolSelection> RunAsync(string brief, ToolContext ctx, CancellationToken ct = default)
    {
        var info = await ctx.Tps.GetCaseAsync(ct);
        var rx = info.Prescription;
        var candidates = ctx.Protocols.Search(info.DiseaseSite, info.Technique).ToList();
        if (candidates.Count == 0) candidates = ctx.Protocols.Search(info.DiseaseSite, null).ToList();
        if (candidates.Count == 0) throw new InvalidOperationException($"No protocol for site '{info.DiseaseSite}'.");

        var best = candidates.OrderBy(p => Math.Abs(p.TotalDoseGy - rx.TotalDoseGy) + Math.Abs(p.Fractions - rx.Fractions)).First();
        var warnings = new List<string>();
        if (Math.Abs(best.TotalDoseGy - rx.TotalDoseGy) > 1e-6 || best.Fractions != rx.Fractions)
            warnings.Add($"Closest protocol is {best.TotalDoseGy} Gy/{best.Fractions} fx; case is {rx.TotalDoseGy} Gy/{rx.Fractions} fx.");
        return new ProtocolSelection(best.Id, $"Best match for {info.DiseaseSite} {info.Technique} {rx.TotalDoseGy} Gy/{rx.Fractions} fx.", warnings);
    }
}

public sealed class HeuristicStructurePrepAgent(ToolRegistry tools) : IPlanningAgent<SetupResult>
{
    public string Name => "StructurePrep(heuristic)";

    public async Task<SetupResult> RunAsync(string brief, ToolContext ctx, CancellationToken ct = default)
    {
        var spec = ctx.Planning.Spec ?? throw new InvalidOperationException("No spec.");
        var target = spec.Prescription.TargetId;
        var create = tools.Get("create_structure");
        var actions = new List<string>();

        // OAR minus target for OARs with high-dose goals (those that typically abut/overlap the target).
        double rx = spec.Prescription.TotalDoseGy;
        var highDoseOars = spec.Goals
            .Where(g => g.StructureId != target && g.ParsedMetric is { Kind: DvhMetricKind.VolumeAtDose, Parameter: >= 0 } m && m.Parameter >= 0.8 * rx)
            .Select(g => g.StructureId).Distinct();
        foreach (var oar in highDoseOars)
        {
            var newId = $"z{oar}_OPT";
            try
            {
                await ToolCall.InvokeAsync(ctx, create, new
                {
                    kind = "Subtract", newId, sourceId = oar, otherId = target,
                    marginMm = (double?)null, innerMm = (double?)null, outerMm = (double?)null,
                    rationale = $"{oar} outside {target} for OAR objectives",
                }, ct);
                actions.Add($"Created {newId} = {oar} − {target}");
            }
            catch (InvalidOperationException) { /* e.g. identical to OAR or empty: skip */ }
        }

        await ToolCall.InvokeAsync(ctx, create, new
        {
            kind = "Ring", newId = "zRing_10_30", sourceId = target, otherId = (string?)null,
            marginMm = (double?)null, innerMm = 10.0, outerMm = 30.0, rationale = "Dose fall-off control",
        }, ct);
        actions.Add("Created zRing_10_30 (10–30 mm ring around target)");

        return new SetupResult($"Created {actions.Count} helper structures.", actions);
    }
}

public sealed class HeuristicBeamGeometryAgent(ToolRegistry tools) : IPlanningAgent<SetupResult>
{
    public string Name => "BeamGeometry(heuristic)";

    public async Task<SetupResult> RunAsync(string brief, ToolContext ctx, CancellationToken ct = default)
    {
        await ToolCall.InvokeAsync(ctx, tools.Get("apply_beam_template"),
            new { templateId = "vmat_2arc", rationale = "Default two full coplanar arcs" }, ct);
        return new SetupResult("Applied vmat_2arc.", ["apply_beam_template vmat_2arc"]);
    }
}

/// <summary>
/// Rule-based objective tuning: for each failing goal, add or strengthen the matching objective.
/// Intentionally simple — it is the baseline the LLM optimizer must beat.
/// </summary>
public sealed class HeuristicOptimizationAgent(ToolRegistry tools) : IPlanningAgent<OptimizationResult>
{
    public string Name => "Optimization(heuristic)";

    public async Task<OptimizationResult> RunAsync(string brief, ToolContext ctx, CancellationToken ct = default)
    {
        var spec = ctx.Planning.Spec ?? throw new InvalidOperationException("No spec.");
        double rx = spec.Prescription.TotalDoseGy;
        string target = spec.Prescription.TargetId;
        var structures = (await ctx.Tps.GetStructuresAsync(ct)).Select(s => s.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        string Helper(string sid) => structures.Contains($"z{sid}_OPT") ? $"z{sid}_OPT" : sid;

        var objectives = (await ctx.Tps.GetObjectivesAsync(ct)).Objectives
            .Select(o => o.StructureId == target ? o : o with { StructureId = Helper(o.StructureId) }).ToList();
        var ring = structures.FirstOrDefault(s => s.StartsWith("zRing", StringComparison.Ordinal));
        if (ring is not null && objectives.All(o => o.StructureId != ring))
            objectives.Add(new Objective(ring, ObjectiveKind.Upper, Math.Round(0.6 * rx, 1), 0, 60));

        var setObj = tools.Get("set_objectives");
        var run = tools.Get("run_optimization");
        double bestScore = double.MinValue;
        int stall = 0, round = 0;

        while (ctx.Budget.Remaining > 0)
        {
            round++;
            await ToolCall.InvokeAsync(ctx, setObj, new { objectives, rationale = $"heuristic round {round}" }, ct);
            await ToolCall.InvokeAsync(ctx, run, new { label = $"h{round}" }, ct);
            var it = ctx.Planning.LatestIteration!;

            if (it.Score.Score > bestScore + 0.1) { bestScore = it.Score.Score; stall = 0; } else stall++;
            var failed = it.Evaluations.Where(e => !e.Met).ToList();
            if (failed.Count == 0 || stall >= 2) break;

            foreach (var e in failed.OrderBy(e => e.Tier))
                objectives = Adjust(objectives, e, spec, target, rx, Helper);
        }

        var best = ctx.Planning.BestIteration!;
        if (best.Index != ctx.Planning.LatestIteration!.Index)
            await ToolCall.InvokeAsync(ctx, tools.Get("revert_to_iteration"), new { iteration = best.Index, reason = "best score" }, ct);

        var unresolved = best.Evaluations.Where(e => !e.Met).Select(e => e.GoalId).ToList();
        var tradeOffs = unresolved.Select(id => new TradeOff(id, "higher-tier goals",
            "Not met after heuristic tuning; rule-based optimizer does not reason about trade-offs.")).ToList();
        return new OptimizationResult(
            $"Heuristic optimizer: {ctx.Planning.Iterations.Count} iterations, best #{best.Index} score {best.Score.Score}.",
            tradeOffs, unresolved);
    }

    private static List<Objective> Adjust(List<Objective> objs, GoalEvaluation e, PlanningSpec spec, string target, double rx,
        Func<string, string> helper)
    {
        var goal = spec.Goals.First(g => g.Id == e.GoalId);
        var metric = goal.ParsedMetric;
        var list = objs.ToList();

        static double Bump(double p, double f) => Math.Min(1000, Math.Round(p * f));

        if (e.StructureId == target)
        {
            if (goal.Comparator == Comparator.GreaterOrEqual)
            {
                for (int i = 0; i < list.Count; i++)
                    if (list[i].StructureId == target && list[i].Kind == ObjectiveKind.Lower)
                        list[i] = list[i] with { Priority = Bump(list[i].Priority, 1.3) };
            }
            else
            {
                int i = list.FindIndex(o => o.StructureId == target && o.Kind == ObjectiveKind.Upper);
                if (i < 0) list.Add(new Objective(target, ObjectiveKind.Upper, Math.Round(1.03 * rx, 1), 0, 80));
                else list[i] = list[i] with { Priority = Bump(list[i].Priority, 1.4), DoseGy = Math.Max(Math.Round(list[i].DoseGy - 0.3, 1), Math.Round(1.01 * rx, 1)) };
            }
            return list;
        }

        string sid = helper(e.StructureId);
        Objective proposal = metric.Kind switch
        {
            DvhMetricKind.VolumeAtDose => new(sid, ObjectiveKind.Upper, metric.Parameter!.Value, Math.Max(goal.Value - 3, 0), 80),
            DvhMetricKind.Mean => new(sid, ObjectiveKind.Mean, Math.Max(goal.Value - 2, 0), 0, 70),
            _ => new(sid, ObjectiveKind.Upper, Math.Max(goal.Value - 1, 0), 0, 80),
        };
        int idx = list.FindIndex(o => o.StructureId == sid && o.Kind == proposal.Kind && Math.Abs(o.DoseGy - proposal.DoseGy) <= 2);
        if (idx < 0) list.Add(proposal);
        else list[idx] = list[idx] with { Priority = Bump(list[idx].Priority, 1.5), VolumePercent = Math.Min(list[idx].VolumePercent, proposal.VolumePercent) };
        return list;
    }
}

public sealed class HeuristicCriticAgent : IPlanningAgent<Critique>
{
    public string Name => "Critic(heuristic)";

    public Task<Critique> RunAsync(string brief, ToolContext ctx, CancellationToken ct = default)
    {
        var best = ctx.Planning.BestIteration ?? throw new InvalidOperationException("No iterations.");
        var blocking = best.Evaluations
            .Where(e => !e.Met && e.Tier is PriorityTier.HardConstraint or PriorityTier.TargetCoverage).ToList();
        if (blocking.Count == 0)
            return Task.FromResult(new Critique(CritiqueVerdict.Accept,
                $"Hard constraints and coverage met (score {best.Score.Score}).", []));

        return Task.FromResult(new Critique(CritiqueVerdict.Revise,
            $"{blocking.Count} hard/coverage goal(s) failing.",
            blocking.Select(e => new CritiqueSuggestion(e.StructureId,
                $"{e.Metric} is {e.Actual}{e.Unit} vs limit {e.Target}{e.Unit}; strengthen the corresponding objective.",
                "Meet the failing goal")).ToList()));
    }
}

public sealed class HeuristicReportAgent : IPlanningAgent<PlanReport>
{
    public string Name => "Report(heuristic)";

    public Task<PlanReport> RunAsync(string brief, ToolContext ctx, CancellationToken ct = default)
    {
        var p = ctx.Planning;
        var best = p.BestIteration;
        var lines = new List<string>
        {
            "### Narrative (heuristic)",
            $"- Helper structures: {(p.CreatedStructures.Count == 0 ? "none" : string.Join(", ", p.CreatedStructures))}.",
            $"- Optimization iterations: {p.Iterations.Count}; selected iteration #{best?.Index} (score {best?.Score.Score}).",
        };
        foreach (var r in p.OptimizationResults.TakeLast(1))
            foreach (var t in r.TradeOffs) lines.Add($"- Trade-off: {t.Sacrificed} in favor of {t.InFavorOf} — {t.Reason}");
        var critique = p.Critiques.LastOrDefault();
        if (critique is not null) lines.Add($"- Critic: {critique.Verdict} — {critique.Summary}");
        return Task.FromResult(new PlanReport(string.Join("\n", lines)));
    }
}

public static class HeuristicAgentSet
{
    public static AgentSet Create(ToolRegistry tools) => new(
        new HeuristicIntakeAgent(),
        new HeuristicProtocolAgent(),
        new HeuristicStructurePrepAgent(tools),
        new HeuristicBeamGeometryAgent(tools),
        new HeuristicOptimizationAgent(tools),
        new HeuristicCriticAgent(),
        new HeuristicReportAgent());
}
