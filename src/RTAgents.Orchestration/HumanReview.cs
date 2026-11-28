using RTAgents.Core.Contracts;

namespace RTAgents.Orchestration;

public sealed record ReviewDecision(bool Approved, string? Comment)
{
    public static ReviewDecision Approve(string? comment = null) => new(true, comment);
    public static ReviewDecision RequestChanges(string comment) => new(false, comment);
}

/// <summary>
/// Human-in-the-loop gates. Production: a UI queue (the workflow checkpoints and waits).
/// "Approved" here means "good enough to hand to the physician/physicist" — never "approved for treatment".
/// </summary>
public interface IHumanReviewGate
{
    Task<ReviewDecision> ReviewSpecAsync(PlanningContext ctx, CancellationToken ct);
    Task<ReviewDecision> ReviewPlanAsync(PlanningContext ctx, string reportMarkdown, CancellationToken ct);
}

/// <summary>Approves everything. For offline runs, benchmarks and tests.</summary>
public sealed class AutoApproveGate : IHumanReviewGate
{
    public Task<ReviewDecision> ReviewSpecAsync(PlanningContext ctx, CancellationToken ct) =>
        Task.FromResult(ReviewDecision.Approve("auto"));

    public Task<ReviewDecision> ReviewPlanAsync(PlanningContext ctx, string reportMarkdown, CancellationToken ct) =>
        Task.FromResult(ReviewDecision.Approve("auto"));
}

/// <summary>Asks on the console.</summary>
public sealed class ConsoleReviewGate(TextReader input, TextWriter output) : IHumanReviewGate
{
    public Task<ReviewDecision> ReviewSpecAsync(PlanningContext ctx, CancellationToken ct)
    {
        output.WriteLine($"\n=== Planning spec ({ctx.Spec!.ProtocolId}) ===");
        foreach (var g in ctx.Spec.Goals)
            output.WriteLine($"  [{g.Tier}] {g.StructureId} {g.Metric} {(g.Comparator == Core.Domain.Comparator.LessOrEqual ? "<=" : ">=")} {g.Value}");
        foreach (var n in ctx.Spec.Notes) output.WriteLine($"  note: {n}");
        return Ask("Approve spec? [Y/n or comment]");
    }

    public Task<ReviewDecision> ReviewPlanAsync(PlanningContext ctx, string reportMarkdown, CancellationToken ct)
    {
        output.WriteLine("\n" + reportMarkdown);
        return Ask("Hand this draft to the physician? [Y/n or a change request, e.g. 'spare rectum more']");
    }

    private Task<ReviewDecision> Ask(string prompt)
    {
        output.Write(prompt + " ");
        var line = input.ReadLine()?.Trim() ?? "";
        if (line.Length == 0 || line.Equals("y", StringComparison.OrdinalIgnoreCase))
            return Task.FromResult(ReviewDecision.Approve());
        return Task.FromResult(ReviewDecision.RequestChanges(line.Equals("n", StringComparison.OrdinalIgnoreCase) ? "Rejected" : line));
    }
}
