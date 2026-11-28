using RTAgents.Core.Domain;
using RTAgents.Core.Knowledge;

namespace RTAgents.Tests;

public class DvhTests
{
    // 10 equal voxels: 10, 20, ..., 100 Gy
    private static DvhCurve Curve() => new("S", Enumerable.Range(1, 10).Select(i => i * 10.0));

    [Theory]
    [InlineData("D95%", DvhMetricKind.DoseAtVolume, 95.0)]
    [InlineData("d2%", DvhMetricKind.DoseAtVolume, 2.0)]
    [InlineData("V65Gy", DvhMetricKind.VolumeAtDose, 65.0)]
    [InlineData("V20.5Gy", DvhMetricKind.VolumeAtDose, 20.5)]
    [InlineData("Dmax", DvhMetricKind.Max, null)]
    [InlineData("Dmean", DvhMetricKind.Mean, null)]
    public void Parses_supported_metrics(string text, DvhMetricKind kind, double? parameter)
    {
        var m = DvhMetric.Parse(text);
        Assert.Equal(kind, m.Kind);
        Assert.Equal(parameter, m.Parameter);
    }

    [Theory]
    [InlineData("D95")]
    [InlineData("V65")]
    [InlineData("D0.03cc")]
    public void Rejects_unsupported_metrics(string text) => Assert.Throws<FormatException>(() => DvhMetric.Parse(text));

    [Fact]
    public void Computes_dose_and_volume_metrics()
    {
        var c = Curve();
        Assert.Equal(100, c.MaxGy);
        Assert.Equal(10, c.MinGy);
        Assert.Equal(55, c.MeanGy);
        Assert.Equal(100, c.DoseAtVolumePercent(10)); // hottest 10% = 1 voxel
        Assert.Equal(60, c.DoseAtVolumePercent(50));
        Assert.Equal(10, c.DoseAtVolumePercent(100));
        Assert.Equal(50, c.VolumePercentAtDose(60));
        Assert.Equal(0, c.VolumePercentAtDose(101));
    }

    [Fact]
    public void Goal_margin_is_positive_when_satisfied()
    {
        var c = Curve();
        var upper = new ClinicalGoal("g1", "S", "V60Gy", Comparator.LessOrEqual, 55, PriorityTier.HardConstraint);
        var lower = new ClinicalGoal("g2", "S", "D90%", Comparator.GreaterOrEqual, 25, PriorityTier.TargetCoverage);

        var e1 = GoalEvaluator.Evaluate(upper, c);
        var e2 = GoalEvaluator.Evaluate(lower, c);

        Assert.True(e1.Met); Assert.Equal(5, e1.Margin, 3); Assert.Equal("%", e1.Unit);
        Assert.False(e2.Met); Assert.Equal(-5, e2.Margin, 3); Assert.Equal("Gy", e2.Unit);
    }

    [Fact]
    public void Score_is_gated_by_hard_constraints()
    {
        GoalEvaluation Eval(PriorityTier tier, bool met) =>
            new("id" + tier, "S", "Dmax", Comparator.LessOrEqual, 50, met ? 45 : 55, "Gy", tier, met, met ? 5 : -5);

        var good = PlanScorer.Score([Eval(PriorityTier.HardConstraint, true), Eval(PriorityTier.OarSparing, true)]);
        var bad = PlanScorer.Score([Eval(PriorityTier.HardConstraint, false), Eval(PriorityTier.OarSparing, true)]);

        Assert.True(good.HardConstraintsMet);
        Assert.False(bad.HardConstraintsMet);
        Assert.True(good.Score > bad.Score);
        Assert.Equal(["idHardConstraint"], bad.FailedGoalIds);
    }

    [Theory]
    [InlineData("RECTUM", "Rectum")]
    [InlineData("FemHead_Lt", "Femur_Head_L")]
    [InlineData("Penile_Bulb", "PenileBulb")]
    [InlineData("BODY", "External")]
    public void Tg263_maps_common_synonyms(string local, string expected) =>
        Assert.Equal(expected, Tg263.Lookup(local).First().StandardName);
}
