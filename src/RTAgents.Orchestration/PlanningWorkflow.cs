using RTAgents.Agents;
using RTAgents.Core;
using RTAgents.Core.Audit;
using RTAgents.Core.Contracts;
using RTAgents.Core.Protocols;
using RTAgents.QA;
using RTAgents.Tools;
using RTAgents.Tps.Abstractions;

namespace RTAgents.Orchestration;

public sealed record WorkflowOptions(
    int MaxOptimizations = 12,
    int MaxCritiqueRounds = 2,
    int MaxHumanRevisionRounds = 2,
    string? OutputDirectory = null,
    // Institutional reports (PCT, DVHSummary, …) run on every draft before the report and human review.
    IPlanReportProvider? Reports = null);

public sealed record WorkflowResult(PlanningContext Context, string ReportMarkdown, bool Succeeded);

/// <summary>
/// Deterministic state machine that drives the agents. No LLM here: phase order, budgets,
/// checkpoints, human gates and failure handling are plain code.
/// </summary>
public sealed class PlanningWorkflow(
    AgentSet agents,
    ProtocolLibrary protocols,
    QaEngine qa,
    IHumanReviewGate gate,
    IAuditSink audit,
    WorkflowOptions options)
{
    public event Action<string>? Progress;

    public async Task<WorkflowResult> RunAsync(ITpsSession tps, CancellationToken ct = default)
    {
        var ctx = new PlanningContext { Case = await tps.GetCaseAsync(ct) };
        var budget = new ToolBudget(options.MaxOptimizations);
        ToolContext Tools(string actor) => new(tps, ctx, protocols, budget, audit, actor);
        string report = "";

        try
        {
            // 1. Intake -------------------------------------------------------------------------------
            await Enter(ctx, WorkflowPhase.Intake, ct);
            ctx.CaseSummary = await agents.Intake.RunAsync(Brief.Intake(ctx), Tools(agents.Intake.Name), ct);
            if (!ctx.CaseSummary.ReadyForPlanning)
                return await Fail(ctx, "Intake: case not ready for planning — " + string.Join("; ", ctx.CaseSummary.Issues), ct);

            // 2. Protocol → spec (LLM picks the protocol; numbers resolved in C#) ------------------------
            await Enter(ctx, WorkflowPhase.ProtocolMapping, ct);
            ctx.ProtocolSelection = await agents.Protocol.RunAsync(Brief.Protocol(ctx), Tools(agents.Protocol.Name), ct);
            if (!protocols.TryGet(ctx.ProtocolSelection.ProtocolId, out var protocol))
                return await Fail(ctx, $"Protocol agent chose unknown protocol '{ctx.ProtocolSelection.ProtocolId}'.", ct);
            var (spec, startingObjectives) = PlanningSpecBuilder.Build(protocol!, ctx.Case, ctx.CaseSummary);
            ctx.Spec = spec;
            if (spec.Goals.Count == 0) return await Fail(ctx, "No goals could be resolved for this case.", ct);

            // 3. Spec review gate ------------------------------------------------------------------------
            await Enter(ctx, WorkflowPhase.SpecReview, ct);
            var specDecision = await gate.ReviewSpecAsync(ctx, ct);
            await audit.LogAsync(ctx.Case.JobId, "human.spec_review", "human", specDecision, ct);
            if (!specDecision.Approved) return await Fail(ctx, $"Spec rejected: {specDecision.Comment}", ct);
            if (specDecision.Comment is { Length: > 0 } c1 && c1 != "auto") ctx.HumanComments.Add(c1);

            // 4–5. Structures and beams ------------------------------------------------------------------
            await Enter(ctx, WorkflowPhase.StructurePrep, ct);
            await tps.SetObjectivesAsync(startingObjectives, ct);
            await agents.StructurePrep.RunAsync(Brief.StructurePrep(ctx, startingObjectives), Tools(agents.StructurePrep.Name), ct);

            await Enter(ctx, WorkflowPhase.BeamSetup, ct);
            await agents.BeamGeometry.RunAsync(Brief.Beam(ctx), Tools(agents.BeamGeometry.Name), ct);

            // 6–10. Optimize ⇄ critique, QA, report, human review ----------------------------------------
            for (int humanRound = 0; ; humanRound++)
            {
                await OptimizeWithCritiqueAsync(ctx, tps, budget, Tools, ct);

                await Enter(ctx, WorkflowPhase.DeterministicQa, ct);
                ctx.QaFindings = (await qa.RunAsync(tps, ctx, ct)).ToList();

                if (options.Reports is { } reports)
                {
                    await Enter(ctx, WorkflowPhase.InstitutionalReports, ct);
                    var dir = Path.Combine(options.OutputDirectory ?? Path.GetTempPath(), "reports");
                    ctx.ExternalReports = (await reports.RunAsync(dir, $"round{humanRound + 1}_", ct)).ToList();
                    foreach (var r in ctx.ExternalReports)
                        Report($"{r.Name}: {r.Status}{(r.File is null ? "" : $" → {r.File}")}");
                    await audit.LogAsync(ctx.Case.JobId, "reports.institutional", "orchestrator",
                        ctx.ExternalReports.Select(r => new { r.Name, r.Action, r.Status, r.File }), ct);
                }

                await WriteDvhAsync(ctx, tps, ct);

                await Enter(ctx, WorkflowPhase.Report, ct);
                var narrative = await agents.Reporter.RunAsync(Brief.Report(ctx), Tools(agents.Reporter.Name), ct);
                ctx.Report = narrative;
                report = ReportRenderer.Render(ctx, narrative.Markdown);
                await WriteArtifactsAsync(ctx, report, ct);

                await Enter(ctx, WorkflowPhase.HumanReview, ct);
                var decision = await gate.ReviewPlanAsync(ctx, report, ct);
                await audit.LogAsync(ctx.Case.JobId, "human.plan_review", "human", decision, ct);
                if (decision.Approved) break;

                ctx.HumanComments.Add(decision.Comment ?? "Changes requested");
                if (humanRound + 1 >= options.MaxHumanRevisionRounds || budget.Remaining == 0)
                    return await Fail(ctx, "Reviewer requested changes but the revision budget is exhausted.", ct, report);
            }

            await Enter(ctx, WorkflowPhase.Completed, ct);
            await WriteArtifactsAsync(ctx, report, ct);
            return new WorkflowResult(ctx, report, true);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            await audit.LogAsync(ctx.Case.JobId, "workflow.error", "orchestrator", new { ex.GetType().Name, ex.Message }, ct);
            return await Fail(ctx, $"{ex.GetType().Name}: {ex.Message}", ct, report);
        }
    }

    private async Task OptimizeWithCritiqueAsync(PlanningContext ctx, ITpsSession tps, ToolBudget budget,
        Func<string, ToolContext> tools, CancellationToken ct)
    {
        ctx.PlanInTpsIndex = null;
        for (int round = 0; round <= options.MaxCritiqueRounds; round++)
        {
            await Enter(ctx, WorkflowPhase.Optimization, ct, $"round {round + 1}, {budget.Remaining} runs left");
            var result = await agents.Optimizer.RunAsync(Brief.Optimization(ctx, budget), tools(agents.Optimizer.Name), ct);
            ctx.OptimizationResults.Add(result);

            await Enter(ctx, WorkflowPhase.Critique, ct);
            var critique = await agents.Critic.RunAsync(Brief.Critique(ctx), tools(agents.Critic.Name), ct);
            ctx.Critiques.Add(critique);
            Report($"Critic: {critique.Verdict} — {critique.Summary}");
            if (critique.Verdict == CritiqueVerdict.Accept || budget.Remaining == 0) break;
        }

        // Whatever the agents did last, the plan handed on is the best recorded iteration.
        var best = ctx.BestIteration ?? throw new InvalidOperationException("Optimization produced no iterations.");
        if (best.Index != ctx.LatestIteration!.Index)
        {
            await tps.RestoreAsync(best.SnapshotId, ct);
            Report($"Restored best iteration #{best.Index}.");
            if (!tps.RestoreIsExact) await RecordRestoredPlanAsync(ctx, tps, best, ct);
        }
    }

    /// <summary>
    /// The TPS re-optimized to restore the best iteration, so its dose may differ slightly from what was recorded.
    /// Evaluate what is really there and make that the selected iteration.
    /// </summary>
    private async Task RecordRestoredPlanAsync(PlanningContext ctx, ITpsSession tps, OptimizationIteration best, CancellationToken ct)
    {
        var eval = await PlanEvaluation.EvaluateAsync(tps, ctx.Spec!, ct);
        var snap = await tps.SnapshotAsync($"restored-{best.Index}", ct);
        var restored = new OptimizationIteration(ctx.Iterations.Count, snap, await tps.GetObjectivesAsync(ct),
            eval.Evaluations, eval.Score, eval.Metrics.MonitorUnits, "orchestrator", DateTimeOffset.UtcNow);
        ctx.Iterations.Add(restored);
        ctx.PlanInTpsIndex = restored.Index;
        Report($"Re-evaluated restored plan as iteration #{restored.Index} (score {eval.Score.Score:F1}; recorded best was {best.Score.Score:F1}).");
        await audit.LogAsync(ctx.Case.JobId, "optimization.restored", "orchestrator",
            new { from = best.Index, restored.Index, restored.Score }, ct);
    }

    /// <summary>
    /// Saves cumulative DVH curves of the plan in the TPS (goal structures) as dvh.json, for review UIs.
    /// 0.25 Gy dose steps up to the structure's max dose.
    /// </summary>
    private async Task WriteDvhAsync(PlanningContext ctx, ITpsSession tps, CancellationToken ct)
    {
        if (options.OutputDirectory is null || ctx.Spec is null) return;
        var series = new List<Core.Api.DvhSeries>();
        foreach (var sid in ctx.Spec.Goals.Select(g => g.StructureId).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                var c = await tps.GetDvhAsync(sid, ct);
                var pts = new List<double[]>();
                for (double d = 0; d <= c.MaxGy + 0.25; d += 0.25)
                    pts.Add([Math.Round(d, 2), Math.Round(c.VolumePercentAtDose(d), 3)]);
                series.Add(new Core.Api.DvhSeries(sid, pts));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Report($"DVH export skipped for {sid}: {ex.Message}");
            }
        }
        Directory.CreateDirectory(options.OutputDirectory);
        await AtomicFile.WriteAllTextAsync(Path.Combine(options.OutputDirectory, "dvh.json"),
            RtJson.Serialize(new Core.Api.DvhExport(ctx.SelectedIteration?.Index, series)), ct);
    }

    private async Task Enter(PlanningContext ctx, WorkflowPhase phase, CancellationToken ct, string? detail = null)
    {
        ctx.Transition(phase, detail);
        Report($"→ {phase}{(detail is null ? "" : $" ({detail})")}");
        await audit.LogAsync(ctx.Case.JobId, "workflow.phase", "orchestrator", new { phase, detail }, ct);
        await CheckpointAsync(ctx, ct);
    }

    private async Task<WorkflowResult> Fail(PlanningContext ctx, string reason, CancellationToken ct, string report = "")
    {
        ctx.FailureReason = reason;
        ctx.Transition(WorkflowPhase.Failed, reason);
        Report($"✗ Failed: {reason}");
        await CheckpointAsync(ctx, ct);
        return new WorkflowResult(ctx, report, false);
    }

    private async Task CheckpointAsync(PlanningContext ctx, CancellationToken ct)
    {
        if (options.OutputDirectory is null) return;
        await ctx.SaveAsync(Path.Combine(options.OutputDirectory, "context.json"), ct);
    }

    private async Task WriteArtifactsAsync(PlanningContext ctx, string report, CancellationToken ct)
    {
        if (options.OutputDirectory is null) return;
        Directory.CreateDirectory(options.OutputDirectory);
        await AtomicFile.WriteAllTextAsync(Path.Combine(options.OutputDirectory, "report.md"), report, ct);
        await CheckpointAsync(ctx, ct);
    }

    private void Report(string message) => Progress?.Invoke(message);

    /// <summary>Briefs: what each agent is told. Only the slice of the blackboard it needs.</summary>
    private static class Brief
    {
        public static string Intake(PlanningContext ctx) =>
            $"Normalize the structures for job {ctx.Case.JobId} and report any issues.";

        public static string Protocol(PlanningContext ctx) =>
            "Select the protocol for this case.\nCase:\n" + RtJson.Serialize(ctx.Case, true) +
            "\nIntake structure mapping:\n" + RtJson.Serialize(ctx.CaseSummary, true);

        public static string StructurePrep(PlanningContext ctx, Core.Domain.ObjectiveSet starting) =>
            "Create the helper structures needed for optimization.\nPlanning spec:\n" + RtJson.Serialize(ctx.Spec, true) +
            "\nStarting objectives from the protocol:\n" + RtJson.Serialize(starting, true);

        public static string Beam(PlanningContext ctx) =>
            "Set up beams for this case.\nCase:\n" + RtJson.Serialize(ctx.Case, true);

        public static string Optimization(PlanningContext ctx, ToolBudget budget)
        {
            var text = $"Optimize the plan to meet the clinical goals. Optimization runs remaining: {budget.Remaining}.\n" +
                       "Planning spec:\n" + RtJson.Serialize(ctx.Spec, true) +
                       "\nHelper structures available: " + (ctx.CreatedStructures.Count == 0 ? "none" : string.Join(", ", ctx.CreatedStructures));
            if (ctx.Critiques.LastOrDefault() is { Verdict: CritiqueVerdict.Revise } c)
                text += "\n\nIndependent critic feedback on the current plan (address it):\n" + RtJson.Serialize(c, true);
            var qaErrors = ctx.QaFindings.Where(f => !f.Passed).ToList();
            if (qaErrors.Count > 0) text += "\n\nQA findings to fix:\n" + RtJson.Serialize(qaErrors, true);
            if (ctx.HumanComments.Count > 0)
                text += "\n\nReviewer requests (highest priority after hard constraints):\n- " + string.Join("\n- ", ctx.HumanComments);
            return text;
        }

        // Deliberately excludes the optimizer's own summary/trade-off narrative: the critic judges the plan, not the story.
        public static string Critique(PlanningContext ctx) =>
            "Review the current plan independently.\nPlanning spec:\n" + RtJson.Serialize(ctx.Spec, true);

        public static string Report(PlanningContext ctx) => "Write the narrative for the reviewer.\n" + RtJson.Serialize(new
        {
            ctx.Case,
            ctx.CreatedStructures,
            iterations = ctx.Iterations.Count,
            best = ctx.SelectedIteration is { } b ? new { b.Index, b.Score, b.MonitorUnits, failing = b.Evaluations.Where(e => !e.Met), tight = b.Evaluations.Where(e => e.Met && Math.Abs(e.Margin) < 0.05 * Math.Abs(e.Target)) } : null,
            optimizer = ctx.OptimizationResults.LastOrDefault(),
            critique = ctx.Critiques.LastOrDefault(),
            qa = ctx.QaFindings.Where(f => !f.Passed),
            // Status only: report content can contain identifiers and is never sent to a model.
            institutionalReports = ctx.ExternalReports.Select(r => new { r.Name, r.Status }),
            notes = (ctx.CaseSummary?.Issues ?? []).Concat(ctx.ProtocolSelection?.Warnings ?? []).Concat(ctx.Spec?.Notes ?? []),
            ctx.HumanComments,
        }, true);
    }
}
