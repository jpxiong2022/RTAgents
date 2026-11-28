using RTAgents.Core.Audit;
using RTAgents.Core.Contracts;
using RTAgents.Core.Domain;
using RTAgents.Core.Knowledge;
using RTAgents.Tps.Abstractions;

namespace RTAgents.Tools;

// Coarse, domain-level tools. Schemas are strict-mode compatible: every property is required,
// optional values are nullable, additionalProperties is false.

public sealed class GetCaseSummaryTool : AgentTool<NoInput>
{
    public override string Name => "get_case_summary";
    public override string Description =>
        "Returns the de-identified case: disease site, technique, prescription, clinical notes, all structures " +
        "(id, role, volume, empty flag, whether clinician-drawn), the planning spec if one exists, and the beam setup.";
    protected override string SchemaJson => """{"type":"object","properties":{},"required":[],"additionalProperties":false}""";

    protected override async Task<object> ExecuteAsync(NoInput input, ToolContext ctx, CancellationToken ct) => new
    {
        @case = await ctx.Tps.GetCaseAsync(ct),
        structures = await ctx.Tps.GetStructuresAsync(ct),
        spec = ctx.Planning.Spec,
        beams = await ctx.Tps.GetBeamSetupAsync(ct),
    };
}

public sealed record LookupTg263Input(string LocalName);

public sealed class LookupTg263Tool : AgentTool<LookupTg263Input>
{
    public override string Name => "lookup_tg263";
    public override string Description =>
        "Looks up AAPM TG-263 standard structure names for a local structure name. Returns candidates with confidence " +
        "(1.0 = known synonym, 0.6 = partial match). An empty list means no match in the local table.";
    protected override string SchemaJson => """
        {"type":"object","properties":{"localName":{"type":"string","description":"Structure id as named in the TPS"}},
         "required":["localName"],"additionalProperties":false}
        """;

    protected override Task<object> ExecuteAsync(LookupTg263Input input, ToolContext ctx, CancellationToken ct) =>
        Task.FromResult<object>(new
        {
            input.LocalName,
            candidates = Tg263.Lookup(input.LocalName).Select(c => new { standardName = c.StandardName, confidence = c.Confidence }),
        });
}

public sealed record ListProtocolsInput(string? DiseaseSite, string? Technique);

public sealed class ListProtocolsTool : AgentTool<ListProtocolsInput>
{
    public override string Name => "list_protocols";
    public override string Description => "Lists institutional protocols, optionally filtered by disease site and/or technique.";
    protected override string SchemaJson => """
        {"type":"object","properties":{
           "diseaseSite":{"type":["string","null"]},
           "technique":{"type":["string","null"]}},
         "required":["diseaseSite","technique"],"additionalProperties":false}
        """;

    protected override Task<object> ExecuteAsync(ListProtocolsInput input, ToolContext ctx, CancellationToken ct) =>
        Task.FromResult<object>(ctx.Protocols.Search(input.DiseaseSite, input.Technique)
            .Select(p => new { p.Id, p.Name, p.DiseaseSite, p.Technique, p.TotalDoseGy, p.Fractions, goalCount = p.Goals.Count })
            .ToList());
}

public sealed record GetProtocolInput(string ProtocolId);

public sealed class GetProtocolTool : AgentTool<GetProtocolInput>
{
    public override string Name => "get_protocol";
    public override string Description =>
        "Returns a protocol's full clinical goals (TG-263 structure names; 'PTV' = prescription target) and starting objectives.";
    protected override string SchemaJson => """
        {"type":"object","properties":{"protocolId":{"type":"string"}},"required":["protocolId"],"additionalProperties":false}
        """;

    protected override Task<object> ExecuteAsync(GetProtocolInput input, ToolContext ctx, CancellationToken ct) =>
        Task.FromResult<object>(ctx.Protocols.Get(input.ProtocolId));
}

public sealed record CreateStructureInput(
    StructureOperationKind Kind, string NewId, string SourceId, string? OtherId,
    double? MarginMm, double? InnerMm, double? OuterMm, string Rationale);

public sealed class CreateStructureTool : AgentTool<CreateStructureInput>
{
    public const string HelperPrefix = "z";

    public override string Name => "create_structure";
    public override bool Mutating => true;
    public override string Description =>
        "Creates an optimization helper structure. newId must start with 'z' (e.g. zPTV_OPT, zRing_1_3cm, zRectum_OPT). " +
        "Kinds: Margin (target + marginMm), Ring (shell around a target from innerMm to outerMm), " +
        "Subtract (source minus other), Intersect, Union. Never modifies existing structures.";
    protected override string SchemaJson => """
        {"type":"object","properties":{
           "kind":{"type":"string","enum":["Margin","Ring","Subtract","Intersect","Union"]},
           "newId":{"type":"string"},
           "sourceId":{"type":"string"},
           "otherId":{"type":["string","null"]},
           "marginMm":{"type":["number","null"]},
           "innerMm":{"type":["number","null"]},
           "outerMm":{"type":["number","null"]},
           "rationale":{"type":"string","description":"One line: why this structure is needed"}},
         "required":["kind","newId","sourceId","otherId","marginMm","innerMm","outerMm","rationale"],
         "additionalProperties":false}
        """;

    protected override async Task<object> ExecuteAsync(CreateStructureInput input, ToolContext ctx, CancellationToken ct)
    {
        if (!input.NewId.StartsWith(HelperPrefix, StringComparison.Ordinal))
            throw new ToolValidationException($"Helper structure ids must start with '{HelperPrefix}'.");
        var info = await ctx.Tps.CreateStructureAsync(new StructureOperation(
            input.Kind, input.NewId, input.SourceId, input.OtherId, input.MarginMm, input.InnerMm, input.OuterMm), ct);
        ctx.Planning.CreatedStructures.Add(info.Id);
        return info;
    }
}

public sealed record ApplyBeamTemplateInput(string TemplateId, string Rationale);

public sealed class ApplyBeamTemplateTool : AgentTool<ApplyBeamTemplateInput>
{
    public override string Name => "apply_beam_template";
    public override bool Mutating => true;
    public override string Description =>
        "Applies a beam template to the plan (isocenter at target center). Templates: " + string.Join(", ", BeamTemplates.All.Keys) + ".";
    protected override string SchemaJson => """
        {"type":"object","properties":{
           "templateId":{"type":"string"},
           "rationale":{"type":"string"}},
         "required":["templateId","rationale"],"additionalProperties":false}
        """;

    protected override async Task<object> ExecuteAsync(ApplyBeamTemplateInput input, ToolContext ctx, CancellationToken ct)
    {
        if (!BeamTemplates.All.TryGetValue(input.TemplateId, out var setup))
            throw new ToolValidationException($"Unknown template '{input.TemplateId}'. Options: {string.Join(", ", BeamTemplates.All.Keys)}");
        await ctx.Tps.ApplyBeamSetupAsync(setup, ct);
        return setup;
    }
}

public sealed class GetObjectivesTool : AgentTool<NoInput>
{
    public override string Name => "get_objectives";
    public override string Description => "Returns the optimization objectives currently set on the plan.";
    protected override string SchemaJson => """{"type":"object","properties":{},"required":[],"additionalProperties":false}""";

    protected override async Task<object> ExecuteAsync(NoInput input, ToolContext ctx, CancellationToken ct) =>
        await ctx.Tps.GetObjectivesAsync(ct);
}

public sealed record SetObjectivesInput(IReadOnlyList<Objective> Objectives, string Rationale);

public sealed class SetObjectivesTool : AgentTool<SetObjectivesInput>
{
    public override string Name => "set_objectives";
    public override bool Mutating => true;
    public override string Description =>
        "Replaces the full optimization objective set (send every objective you want to keep). " +
        "Kinds: Upper (no more than volumePercent above doseGy), Lower (at least volumePercent at doseGy), Mean (mean <= doseGy). " +
        "Priority 0-1000. Must keep a Lower objective >= 95% of prescription on the target. " +
        "Does not optimize — call run_optimization afterwards.";
    protected override string SchemaJson => """
        {"type":"object","properties":{
           "objectives":{"type":"array","items":{"type":"object","properties":{
               "structureId":{"type":"string"},
               "kind":{"type":"string","enum":["Upper","Lower","Mean"]},
               "doseGy":{"type":"number"},
               "volumePercent":{"type":"number"},
               "priority":{"type":"number"}},
             "required":["structureId","kind","doseGy","volumePercent","priority"],"additionalProperties":false}},
           "rationale":{"type":"string","description":"What changed vs. the previous set and why"}},
         "required":["objectives","rationale"],"additionalProperties":false}
        """;

    protected override async Task<object> ExecuteAsync(SetObjectivesInput input, ToolContext ctx, CancellationToken ct)
    {
        var spec = ctx.Planning.Spec ?? throw new ToolValidationException("No planning spec yet.");
        var set = new ObjectiveSet(input.Objectives);
        ObjectivePolicy.Validate(set, spec, await ctx.Tps.GetStructuresAsync(ct));
        await ctx.Tps.SetObjectivesAsync(set, ct);
        return new { accepted = true, count = set.Objectives.Count };
    }
}

public sealed record RunOptimizationInput(string Label);

public sealed class RunOptimizationTool : AgentTool<RunOptimizationInput>
{
    public override string Name => "run_optimization";
    public override bool Mutating => true;
    public override string Description =>
        "Optimizes with the current objectives, calculates dose, evaluates all clinical goals, and records the result as a " +
        "new iteration (restorable with revert_to_iteration). Returns goal evaluations, plan score, MU, the change vs. the " +
        "best previous iteration, and the remaining optimization budget. This is slow and budgeted: change several objectives per run.";
    protected override string SchemaJson => """
        {"type":"object","properties":{"label":{"type":"string","description":"Short label for this iteration, e.g. 'rectum push'"}},
         "required":["label"],"additionalProperties":false}
        """;

    protected override async Task<object> ExecuteAsync(RunOptimizationInput input, ToolContext ctx, CancellationToken ct)
    {
        var spec = ctx.Planning.Spec ?? throw new ToolValidationException("No planning spec yet.");
        ctx.Budget.ConsumeOptimization();
        var previousBest = ctx.Planning.BestIteration;

        var run = await ctx.Tps.OptimizeAsync(new OptimizationOptions(), ct);
        await ctx.Tps.CalculateDoseAsync(ct);
        var eval = await PlanEvaluation.EvaluateAsync(ctx.Tps, spec, ct);
        var label = new string(input.Label.Where(c => char.IsLetterOrDigit(c) || c is '-' or '_').Take(24).ToArray());
        var snap = await ctx.Tps.SnapshotAsync(label, ct);

        var iteration = new OptimizationIteration(ctx.Planning.Iterations.Count, snap, await ctx.Tps.GetObjectivesAsync(ct),
            eval.Evaluations, eval.Score, eval.Metrics.MonitorUnits, ctx.Actor, DateTimeOffset.UtcNow);
        ctx.Planning.Iterations.Add(iteration);
        await ctx.Audit.LogAsync(ctx.Tps.JobId, "optimization.iteration", ctx.Actor,
            new { iteration.Index, input.Label, iteration.Score, iteration.MonitorUnits }, ct);

        return new
        {
            iteration = iteration.Index,
            optimizer = run.Message,
            score = eval.Score,
            metrics = eval.Metrics,
            goals = eval.Evaluations,
            comparedToBest = previousBest is null ? null : new
            {
                bestIteration = previousBest.Index,
                bestScore = previousBest.Score.Score,
                scoreDelta = Math.Round(eval.Score.Score - previousBest.Score.Score, 1),
                newlyFailed = eval.Score.FailedGoalIds.Except(previousBest.Score.FailedGoalIds).ToList(),
                newlyMet = previousBest.Score.FailedGoalIds.Except(eval.Score.FailedGoalIds).ToList(),
            },
            optimizationsRemaining = ctx.Budget.Remaining,
        };
    }
}

public sealed class EvaluateGoalsTool : AgentTool<NoInput>
{
    public override string Name => "evaluate_goals";
    public override string Description =>
        "Evaluates every clinical goal on the current dose: actual value, limit, unit, pass/fail, signed margin " +
        "(positive = room to spare), tier, plus plan score and MU. Requires calculated dose.";
    protected override string SchemaJson => """{"type":"object","properties":{},"required":[],"additionalProperties":false}""";

    protected override async Task<object> ExecuteAsync(NoInput input, ToolContext ctx, CancellationToken ct)
    {
        var spec = ctx.Planning.Spec ?? throw new ToolValidationException("No planning spec yet.");
        return await PlanEvaluation.EvaluateAsync(ctx.Tps, spec, ct);
    }
}

public sealed record GetDvhMetricsInput(string StructureId, IReadOnlyList<string> Metrics);

public sealed class GetDvhMetricsTool : AgentTool<GetDvhMetricsInput>
{
    public override string Name => "get_dvh_metrics";
    public override string Description =>
        "Returns DVH metrics for one structure on the current dose. Metric syntax: D95% (Gy), V65Gy (%), Dmax, Dmin, Dmean (Gy).";
    protected override string SchemaJson => """
        {"type":"object","properties":{
           "structureId":{"type":"string"},
           "metrics":{"type":"array","items":{"type":"string"}}},
         "required":["structureId","metrics"],"additionalProperties":false}
        """;

    protected override async Task<object> ExecuteAsync(GetDvhMetricsInput input, ToolContext ctx, CancellationToken ct)
    {
        var dvh = await ctx.Tps.GetDvhAsync(input.StructureId, ct);
        return new
        {
            input.StructureId,
            values = input.Metrics.Select(m =>
            {
                var metric = DvhMetric.Parse(m);
                return new { metric = m, value = Math.Round(dvh.Evaluate(metric), 2), unit = metric.ResultUnit };
            }).ToList(),
        };
    }
}

public sealed class GetOptimizationHistoryTool : AgentTool<NoInput>
{
    public override string Name => "get_optimization_history";
    public override string Description =>
        "Summarizes every optimization iteration so far: index, actor, score, hard constraints met, failed goals, MU, objective count.";
    protected override string SchemaJson => """{"type":"object","properties":{},"required":[],"additionalProperties":false}""";

    protected override Task<object> ExecuteAsync(NoInput input, ToolContext ctx, CancellationToken ct) =>
        Task.FromResult<object>(ctx.Planning.Iterations.Select(i => new
        {
            i.Index, i.Actor, score = i.Score.Score, i.Score.HardConstraintsMet, failed = i.Score.FailedGoalIds,
            i.MonitorUnits, objectiveCount = i.Objectives.Objectives.Count,
        }).ToList());
}

public sealed record RevertToIterationInput(int Iteration, string Reason);

public sealed class RevertToIterationTool : AgentTool<RevertToIterationInput>
{
    public override string Name => "revert_to_iteration";
    public override bool Mutating => true;
    public override string Description =>
        "Restores the plan (objectives and dose) to a previous iteration. Use when a change made the plan worse.";
    protected override string SchemaJson => """
        {"type":"object","properties":{
           "iteration":{"type":"integer"},
           "reason":{"type":"string"}},
         "required":["iteration","reason"],"additionalProperties":false}
        """;

    protected override async Task<object> ExecuteAsync(RevertToIterationInput input, ToolContext ctx, CancellationToken ct)
    {
        var it = ctx.Planning.Iterations.FirstOrDefault(i => i.Index == input.Iteration)
                 ?? throw new ToolValidationException($"No iteration {input.Iteration}.");
        await ctx.Tps.RestoreAsync(it.SnapshotId, ct);
        return new { restored = it.Index, score = it.Score.Score, objectives = it.Objectives };
    }
}
