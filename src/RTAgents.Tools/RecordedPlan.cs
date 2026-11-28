using RTAgents.Core;
using RTAgents.Core.Api;
using RTAgents.Core.Contracts;
using RTAgents.Core.Domain;
using RTAgents.Tps.Abstractions;

namespace RTAgents.Tools;

/// <summary>
/// Read-only <see cref="ITpsSession"/> over what a job recorded (context.json + dvh.json), so the existing read-only
/// tools (case summary, objectives, goal evaluation, DVH metrics) can answer questions after the job — without touching
/// the planning system. Every change is refused.
/// </summary>
public sealed class RecordedPlanSession(PlanningContext context, DvhExport? dvh) : ITpsSession
{
    private readonly Dictionary<string, DvhCurve> _curves = (dvh?.Curves ?? [])
        .Where(c => c.Points.Count >= 2)
        .ToDictionary(c => c.StructureId, c => DvhCurve.FromCumulative(c.StructureId, c.Points.Select(p => (p[0], p[1]))), StringComparer.OrdinalIgnoreCase);

    public string JobId => context.Case.JobId;
    public bool RestoreIsExact => true;

    public Task<CaseInfo> GetCaseAsync(CancellationToken ct = default) => Task.FromResult(context.Case);

    /// <summary>Structures known from the goals, helper structures and DVH export (volumes are not recorded).</summary>
    public Task<IReadOnlyList<StructureInfo>> GetStructuresAsync(CancellationToken ct = default)
    {
        var target = context.Case.Prescription.TargetId;
        var ids = (context.Spec?.Goals.Select(g => g.StructureId) ?? []).Concat(_curves.Keys).Concat(context.CreatedStructures)
            .Distinct(StringComparer.OrdinalIgnoreCase);
        return Task.FromResult<IReadOnlyList<StructureInfo>>(ids.Select(id => new StructureInfo(id,
            context.CreatedStructures.Contains(id) ? StructureRole.Helper : id.Equals(target, StringComparison.OrdinalIgnoreCase) ? StructureRole.Target : StructureRole.Organ,
            0, false, !context.CreatedStructures.Contains(id))).ToList());
    }

    public Task<BeamSetup?> GetBeamSetupAsync(CancellationToken ct = default) => Task.FromResult<BeamSetup?>(null);
    public Task<ObjectiveSet> GetObjectivesAsync(CancellationToken ct = default) =>
        Task.FromResult(context.SelectedIteration?.Objectives ?? ObjectiveSet.Empty);

    public Task<DvhCurve> GetDvhAsync(string structureId, CancellationToken ct = default) =>
        _curves.TryGetValue(structureId, out var c) ? Task.FromResult(c)
            : throw new TpsException($"No recorded DVH for '{structureId}'. Recorded: {string.Join(", ", _curves.Keys)}.");

    public Task<PlanMetrics> GetPlanMetricsAsync(CancellationToken ct = default)
    {
        var it = context.SelectedIteration;
        var max = _curves.Values.Select(c => c.MaxGy).DefaultIfEmpty(0).Max();
        var where = _curves.Values.OrderByDescending(c => c.MaxGy).FirstOrDefault()?.StructureId ?? "";
        var mu = it?.MonitorUnits ?? 0;
        return Task.FromResult(new PlanMetrics(it is not null, mu, mu / context.Case.Prescription.DosePerFractionGy, max, where));
    }

    private static Task<T> ReadOnly<T>() => throw new TpsException("This is the recorded plan: it is read-only. Changes go through 'Request changes'.");
    public Task<StructureInfo> CreateStructureAsync(StructureOperation op, CancellationToken ct = default) => ReadOnly<StructureInfo>();
    public Task ApplyBeamSetupAsync(BeamSetup setup, CancellationToken ct = default) => ReadOnly<bool>();
    public Task SetObjectivesAsync(ObjectiveSet objectives, CancellationToken ct = default) => ReadOnly<bool>();
    public Task<OptimizationRun> OptimizeAsync(OptimizationOptions options, CancellationToken ct = default) => ReadOnly<OptimizationRun>();
    public Task CalculateDoseAsync(CancellationToken ct = default) => ReadOnly<bool>();
    public Task<string> SnapshotAsync(string label, CancellationToken ct = default) => ReadOnly<string>();
    public Task RestoreAsync(string snapshotId, CancellationToken ct = default) => ReadOnly<bool>();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

public sealed record IterationInput(int Iteration);

public sealed class GetIterationDetailsTool : AgentTool<IterationInput>
{
    public override string Name => "get_iteration_details";
    public override string Description =>
        "Full record of one optimization iteration: objectives (structure, kind, dose, volume, priority), every goal evaluation " +
        "(actual, limit, margin, met), score, MU, who ran it and when. Also says whether it is the plan in the TPS now.";
    protected override string SchemaJson => """
        {"type":"object","properties":{"iteration":{"type":"integer"}},"required":["iteration"],"additionalProperties":false}
        """;

    protected override Task<object> ExecuteAsync(IterationInput input, ToolContext ctx, CancellationToken ct)
    {
        var it = ctx.Planning.Iterations.FirstOrDefault(i => i.Index == input.Iteration)
                 ?? throw new ToolValidationException($"No iteration {input.Iteration}. Iterations: {string.Join(", ", ctx.Planning.Iterations.Select(i => i.Index))}.");
        return Task.FromResult<object>(new
        {
            it.Index, it.Actor, it.Timestamp, it.Score, it.MonitorUnits,
            isPlanInTps = ctx.Planning.SelectedIteration?.Index == it.Index,
            objectives = it.Objectives.Objectives,
            goals = it.Evaluations,
        });
    }
}

public sealed record CompareIterationsInput(int From, int To);

public sealed class CompareIterationsTool : AgentTool<CompareIterationsInput>
{
    public override string Name => "compare_iterations";
    public override string Description =>
        "Differences between two iterations: each goal's actual value in both (and the change), objectives added/removed/changed, score and MU.";
    protected override string SchemaJson => """
        {"type":"object","properties":{"from":{"type":"integer"},"to":{"type":"integer"}},"required":["from","to"],"additionalProperties":false}
        """;

    protected override Task<object> ExecuteAsync(CompareIterationsInput input, ToolContext ctx, CancellationToken ct)
    {
        OptimizationIteration Get(int i) => ctx.Planning.Iterations.FirstOrDefault(x => x.Index == i)
                                            ?? throw new ToolValidationException($"No iteration {i}.");
        var a = Get(input.From);
        var b = Get(input.To);
        static string Key(Objective o) => $"{o.StructureId}|{o.Kind}|{o.DoseGy}";
        var oa = a.Objectives.Objectives.ToDictionary(Key);
        var ob = b.Objectives.Objectives.ToDictionary(Key);
        return Task.FromResult<object>(new
        {
            score = new { from = a.Score.Score, to = b.Score.Score },
            goalsMet = new { from = a.Score.GoalsMet, to = b.Score.GoalsMet },
            mu = new { from = a.MonitorUnits, to = b.MonitorUnits },
            goals = a.Evaluations.Join(b.Evaluations, x => x.GoalId, y => y.GoalId, (x, y) => new
            {
                x.StructureId, x.Metric, limit = x.Target, x.Unit, from = x.Actual, to = y.Actual,
                change = Math.Round(y.Actual - x.Actual, 3), metFrom = x.Met, metTo = y.Met,
            }),
            objectivesAdded = ob.Keys.Except(oa.Keys).Select(k => ob[k]),
            objectivesRemoved = oa.Keys.Except(ob.Keys).Select(k => oa[k]),
            objectivesChanged = oa.Keys.Intersect(ob.Keys).Where(k => oa[k] != ob[k]).Select(k => new { from = oa[k], to = ob[k] }),
        });
    }
}
