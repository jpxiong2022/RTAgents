namespace RTAgents.Core.Domain;

public sealed record PlanScore(
    bool HardConstraintsMet,
    double Score,
    int GoalsMet,
    int GoalsTotal,
    IReadOnlyList<string> FailedGoalIds);

/// <summary>
/// Deterministic plan score used by the critic and stopping rules.
/// Hard-constraint failure gates the plan; otherwise a tier-weighted, piecewise-linear
/// credit per goal (in the spirit of a Plan Quality Metric), scaled to 0..100.
/// </summary>
public static class PlanScorer
{
    private static double TierWeight(PriorityTier t) => t switch
    {
        PriorityTier.HardConstraint => 5,
        PriorityTier.TargetCoverage => 4,
        PriorityTier.TargetQuality => 2,
        PriorityTier.OarSparing => 2,
        PriorityTier.LowDoseSpill => 1,
        _ => 1,
    };

    public static PlanScore Score(IReadOnlyList<GoalEvaluation> evals)
    {
        if (evals.Count == 0) return new PlanScore(true, 0, 0, 0, []);

        double total = 0, max = 0;
        foreach (var e in evals)
        {
            double w = TierWeight(e.Tier);
            max += w;
            // Relative margin: +10% of the limit or more earns full credit, a miss of -10% earns none.
            double scale = Math.Max(Math.Abs(e.Target), 1e-6);
            double rel = e.Margin / scale;
            double credit = e.Met ? 0.6 + 0.4 * Math.Clamp(rel / 0.10, 0, 1) : 0.6 * Math.Clamp(1 + rel / 0.10, 0, 1);
            total += w * credit;
        }

        var failed = evals.Where(e => !e.Met).Select(e => e.GoalId).ToList();
        bool hardOk = evals.Where(e => e.Tier == PriorityTier.HardConstraint).All(e => e.Met);
        return new PlanScore(hardOk, Math.Round(100 * total / max, 1), evals.Count - failed.Count, evals.Count, failed);
    }
}
