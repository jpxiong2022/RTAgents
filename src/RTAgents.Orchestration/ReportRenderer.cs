using System.Text;
using RTAgents.Core.Contracts;
using RTAgents.Core.Domain;

namespace RTAgents.Orchestration;

/// <summary>
/// Builds the review report. All numbers come from the blackboard (deterministic);
/// the LLM-written narrative is inserted as its own section.
/// </summary>
public static class ReportRenderer
{
    public static string Render(PlanningContext ctx, string? narrative)
    {
        var sb = new StringBuilder();
        var c = ctx.Case;
        var best = ctx.SelectedIteration;

        sb.AppendLine($"# RTAgents draft plan — job {c.JobId}");
        sb.AppendLine();
        sb.AppendLine("> **DRAFT — not approved for treatment.** Requires physician and physicist review.");
        sb.AppendLine();
        sb.AppendLine($"- Site / technique: {c.DiseaseSite} / {c.Technique}");
        sb.AppendLine($"- Prescription: {c.Prescription.TotalDoseGy} Gy in {c.Prescription.Fractions} fx to {c.Prescription.TargetId}");
        sb.AppendLine($"- Protocol: {ctx.Spec?.ProtocolId ?? "—"}");
        if (best is not null)
        {
            sb.AppendLine($"- Selected iteration: #{best.Index} of {ctx.Iterations.Count} · score {best.Score.Score}/100 · " +
                          $"goals met {best.Score.GoalsMet}/{best.Score.GoalsTotal} · hard constraints {(best.Score.HardConstraintsMet ? "met" : "**NOT met**")} · MU {best.MonitorUnits:F0}");
        }
        sb.AppendLine();

        if (best is not null)
        {
            sb.AppendLine("## Clinical goals");
            sb.AppendLine();
            sb.AppendLine("| Tier | Structure | Metric | Limit | Actual | Margin | Status |");
            sb.AppendLine("|---|---|---|---|---|---|---|");
            foreach (var e in best.Evaluations.OrderBy(e => e.Tier))
            {
                string op = e.Comparator == Comparator.LessOrEqual ? "≤" : "≥";
                sb.AppendLine($"| {e.Tier} | {e.StructureId} | {e.Metric} | {op} {e.Target} {e.Unit} | {e.Actual:F2} {e.Unit} | {e.Margin:+0.00;-0.00} | {(e.Met ? "✅" : "❌")} |");
            }
            sb.AppendLine();

            sb.AppendLine("## Final objectives");
            sb.AppendLine();
            sb.AppendLine("| Structure | Kind | Dose (Gy) | Volume (%) | Priority |");
            sb.AppendLine("|---|---|---|---|---|");
            foreach (var o in best.Objectives.Objectives)
                sb.AppendLine($"| {o.StructureId} | {o.Kind} | {o.DoseGy} | {o.VolumePercent} | {o.Priority} |");
            sb.AppendLine();
        }

        if (ctx.QaFindings.Count > 0)
        {
            sb.AppendLine("## Deterministic QA");
            sb.AppendLine();
            foreach (var f in ctx.QaFindings)
                sb.AppendLine($"- {(f.Passed ? "✅" : f.Severity == "error" ? "❌" : "⚠️")} `{f.CheckId}` — {f.Message}");
            sb.AppendLine();
        }

        if (ctx.ExternalReports.Count > 0)
        {
            sb.AppendLine("## Institutional reports — review required");
            sb.AppendLine();
            sb.AppendLine("Produced by institutional tools on this draft. Their content is not summarized here and was not read by the AI agents.");
            sb.AppendLine();
            foreach (var r in ctx.ExternalReports)
            {
                var mark = r.Status == ExternalReportStatus.Completed ? "📄" : "⚠️";
                var link = r.File is null ? "" : $" — [{r.File}]({r.File.Replace('\\', '/')})";
                var err = r.Error is null ? "" : $" — {r.Error}";
                sb.AppendLine($"- {mark} **{r.Name}** (`{r.Action}`): {r.Status}{link}{err}");
            }
            sb.AppendLine();
        }

        if (ctx.Spec?.Notes.Count > 0 || ctx.CaseSummary?.Issues.Count > 0 || ctx.ProtocolSelection?.Warnings.Count > 0)
        {
            sb.AppendLine("## Notes and warnings");
            sb.AppendLine();
            foreach (var n in (ctx.CaseSummary?.Issues ?? []).Concat(ctx.ProtocolSelection?.Warnings ?? []).Concat(ctx.Spec?.Notes ?? []))
                sb.AppendLine($"- {n}");
            sb.AppendLine();
        }

        if (!string.IsNullOrWhiteSpace(narrative))
        {
            sb.AppendLine("## Planner narrative (AI-generated)");
            sb.AppendLine();
            sb.AppendLine(narrative.Trim());
            sb.AppendLine();
        }

        return sb.ToString();
    }
}
