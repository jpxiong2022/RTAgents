using RTAgents.Core.Contracts;
using RTAgents.Core.Domain;
using RTAgents.Tps.Abstractions;

namespace RTAgents.Tools;

public sealed record PlanEvaluationResult(
    IReadOnlyList<GoalEvaluation> Evaluations,
    PlanScore Score,
    PlanMetrics Metrics);

/// <summary>Deterministic evaluation of the current plan against the spec. The only source of plan numbers.</summary>
public static class PlanEvaluation
{
    public static async Task<PlanEvaluationResult> EvaluateAsync(ITpsSession tps, PlanningSpec spec, CancellationToken ct)
    {
        var dvhs = new Dictionary<string, DvhCurve>(StringComparer.OrdinalIgnoreCase);
        foreach (var sid in spec.Goals.Select(g => g.StructureId).Distinct(StringComparer.OrdinalIgnoreCase))
            dvhs[sid] = await tps.GetDvhAsync(sid, ct);
        var evals = GoalEvaluator.EvaluateAll(spec.Goals, dvhs);
        return new PlanEvaluationResult(evals, PlanScorer.Score(evals), await tps.GetPlanMetricsAsync(ct));
    }
}

/// <summary>
/// Guard rails on objective sets proposed by an LLM. Rejections are returned to the model as tool errors
/// so it can correct itself.
/// </summary>
public static class ObjectivePolicy
{
    public const int MaxObjectives = 40;
    public const double MaxPriority = 1000;

    public static void Validate(ObjectiveSet set, PlanningSpec spec, IReadOnlyCollection<StructureInfo> structures)
    {
        var errors = new List<string>();
        var ids = structures.ToDictionary(s => s.Id, StringComparer.OrdinalIgnoreCase);
        double rx = spec.Prescription.TotalDoseGy;

        if (set.Objectives.Count == 0) errors.Add("Objective set is empty.");
        if (set.Objectives.Count > MaxObjectives) errors.Add($"Too many objectives ({set.Objectives.Count} > {MaxObjectives}).");

        foreach (var o in set.Objectives)
        {
            string tag = $"[{o.StructureId} {o.Kind} {o.DoseGy}Gy {o.VolumePercent}%]";
            if (!ids.TryGetValue(o.StructureId, out var s)) { errors.Add($"{tag} unknown structure."); continue; }
            if (s.IsEmpty) errors.Add($"{tag} structure is empty.");
            if (o.DoseGy < 0 || o.DoseGy > 1.2 * rx) errors.Add($"{tag} dose must be within 0..{1.2 * rx:F1} Gy.");
            if (o.VolumePercent is < 0 or > 100) errors.Add($"{tag} volume must be within 0..100 %.");
            if (o.Priority is < 0 or > MaxPriority) errors.Add($"{tag} priority must be within 0..{MaxPriority}.");
        }

        bool hasTargetLower = set.Objectives.Any(o =>
            o.Kind == ObjectiveKind.Lower &&
            (o.StructureId.Equals(spec.Prescription.TargetId, StringComparison.OrdinalIgnoreCase) ||
             (ids.TryGetValue(o.StructureId, out var s) && s.Role is StructureRole.Target or StructureRole.Helper)) &&
            o.DoseGy >= 0.95 * rx);
        if (!hasTargetLower)
            errors.Add($"There must be a lower objective at >= {0.95 * rx:F1} Gy on the target (or a target-derived helper).");

        if (errors.Count > 0) throw new ToolValidationException("Objective set rejected:\n- " + string.Join("\n- ", errors));
    }
}

public static class BeamTemplates
{
    public static IReadOnlyDictionary<string, BeamSetup> All { get; } = new Dictionary<string, BeamSetup>
    {
        ["vmat_1arc"] = new(Technique.Vmat, 6, "TargetCenter", [new Arc(181, 179, true, 30, 0)]),
        ["vmat_2arc"] = new(Technique.Vmat, 6, "TargetCenter",
            [new Arc(181, 179, true, 30, 0), new Arc(179, 181, false, 330, 0)]),
        ["vmat_3arc"] = new(Technique.Vmat, 6, "TargetCenter",
            [new Arc(181, 179, true, 30, 0), new Arc(179, 181, false, 330, 0), new Arc(181, 179, true, 90, 0)]),
    };
}
