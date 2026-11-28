using System.Text.Json.Serialization;

namespace RTAgents.Core.Domain;

/// <summary>Lower number = more important. Used for ranking trade-offs and scoring.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<PriorityTier>))]
public enum PriorityTier
{
    HardConstraint = 1,
    TargetCoverage = 2,
    TargetQuality = 3,
    OarSparing = 4,
    LowDoseSpill = 5,
}

[JsonConverter(typeof(JsonStringEnumConverter<Comparator>))]
public enum Comparator { LessOrEqual, GreaterOrEqual }

/// <summary>A clinical goal, e.g. Rectum V65Gy &lt;= 17 (%), tier HardConstraint.</summary>
public sealed record ClinicalGoal(
    string Id,
    string StructureId,
    string Metric,
    Comparator Comparator,
    double Value,
    PriorityTier Tier,
    double? AchievableEstimate = null,
    string? Note = null)
{
    [JsonIgnore] public DvhMetric ParsedMetric => DvhMetric.Parse(Metric);
}

public sealed record GoalEvaluation(
    string GoalId,
    string StructureId,
    string Metric,
    Comparator Comparator,
    double Target,
    double Actual,
    string Unit,
    PriorityTier Tier,
    bool Met,
    double Margin); // signed distance to the limit; positive = satisfied with room to spare

/// <summary>The machine-readable intent for one plan: prescription + prioritized goals.</summary>
public sealed record PlanningSpec(
    string ProtocolId,
    Prescription Prescription,
    IReadOnlyList<ClinicalGoal> Goals,
    IReadOnlyList<string> Notes);

public static class GoalEvaluator
{
    public static GoalEvaluation Evaluate(ClinicalGoal goal, DvhCurve dvh)
    {
        var metric = goal.ParsedMetric;
        double actual = dvh.Evaluate(metric);
        double margin = goal.Comparator == Comparator.LessOrEqual ? goal.Value - actual : actual - goal.Value;
        return new GoalEvaluation(goal.Id, goal.StructureId, goal.Metric, goal.Comparator, goal.Value,
            Math.Round(actual, 3), metric.ResultUnit, goal.Tier, margin >= -1e-9, Math.Round(margin, 3));
    }

    public static IReadOnlyList<GoalEvaluation> EvaluateAll(
        IEnumerable<ClinicalGoal> goals, IReadOnlyDictionary<string, DvhCurve> dvhs)
    {
        var results = new List<GoalEvaluation>();
        foreach (var g in goals)
        {
            if (!dvhs.TryGetValue(g.StructureId, out var dvh))
                throw new KeyNotFoundException($"No DVH for structure '{g.StructureId}' (goal {g.Id}).");
            results.Add(Evaluate(g, dvh));
        }
        return results;
    }
}
