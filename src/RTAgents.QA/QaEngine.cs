using RTAgents.Core.Contracts;
using RTAgents.Core.Domain;
using RTAgents.Tps.Abstractions;

namespace RTAgents.QA;

public sealed record QaThresholds(
    double MaxGlobalHotspotFraction = 1.07,
    double MaxMuPerFractionGy = 400,
    string HelperPrefix = "z");

/// <summary>
/// Deterministic plan checks (no LLM). Severity: "error" blocks the plan from going to review;
/// "warning" is reported to the reviewer.
/// </summary>
public sealed class QaEngine(QaThresholds? thresholds = null)
{
    private readonly QaThresholds _t = thresholds ?? new QaThresholds();

    public async Task<IReadOnlyList<QaFinding>> RunAsync(ITpsSession tps, PlanningContext ctx, CancellationToken ct = default)
    {
        var findings = new List<QaFinding>();
        var spec = ctx.Spec;
        var metrics = await tps.GetPlanMetricsAsync(ct);

        findings.Add(Check("dose.calculated", metrics.DoseCalculated, "error", "Dose is calculated on the final plan."));
        if (!metrics.DoseCalculated || spec is null) return findings;

        double rx = spec.Prescription.TotalDoseGy;
        findings.Add(Check("hotspot.magnitude", metrics.GlobalMaxGy <= _t.MaxGlobalHotspotFraction * rx, "error",
            $"Global max {metrics.GlobalMaxGy:F2} Gy ({100 * metrics.GlobalMaxGy / rx:F1}% of Rx), limit {100 * _t.MaxGlobalHotspotFraction:F0}%."));
        findings.Add(Check("hotspot.location",
            metrics.GlobalMaxLocationStructure.Equals(spec.Prescription.TargetId, StringComparison.OrdinalIgnoreCase), "warning",
            $"Global max located in '{metrics.GlobalMaxLocationStructure}' (expected inside {spec.Prescription.TargetId})."));
        findings.Add(Check("modulation.mu", metrics.MuPerFractionGy <= _t.MaxMuPerFractionGy, "warning",
            $"{metrics.MonitorUnits:F0} MU/fx = {metrics.MuPerFractionGy:F0} MU per fraction-Gy, limit {_t.MaxMuPerFractionGy:F0}."));

        var latest = ctx.LatestIteration;
        if (latest is null)
        {
            findings.Add(new QaFinding("plan.iterations", false, "error", "No optimization iteration recorded."));
        }
        else
        {
            var hardFails = latest.Evaluations.Where(e => e.Tier == PriorityTier.HardConstraint && !e.Met).Select(e => e.GoalId).ToList();
            findings.Add(Check("goals.hard", hardFails.Count == 0, "error",
                hardFails.Count == 0 ? "All hard constraints met." : $"Hard constraints violated: {string.Join(", ", hardFails)}."));
        }

        var structures = await tps.GetStructuresAsync(ct);
        var badHelpers = structures.Where(s => !s.IsClinicianContour && !s.Id.StartsWith(_t.HelperPrefix, StringComparison.Ordinal))
            .Select(s => s.Id).ToList();
        findings.Add(Check("naming.helpers", badHelpers.Count == 0, "warning",
            badHelpers.Count == 0 ? "Helper structures follow naming convention." : $"Helper structures without '{_t.HelperPrefix}' prefix: {string.Join(", ", badHelpers)}."));

        var empty = structures.Where(s => s.IsEmpty).Select(s => s.Id).ToList();
        findings.Add(Check("structures.empty", empty.Count == 0, "warning",
            empty.Count == 0 ? "No empty structures." : $"Empty structures: {string.Join(", ", empty)}."));

        return findings;
    }

    private static QaFinding Check(string id, bool passed, string severity, string message) =>
        new(id, passed, passed ? "info" : severity, message);
}
