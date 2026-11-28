using RTAgents.Core.Api;
using RTAgents.Core.Contracts;
using RTAgents.Orchestration;
using RTAgents.Server.Security;

namespace RTAgents.Server.Jobs;

public enum ReviewSubmitResult { Accepted, NoPendingReview, Forbidden, Invalid }

/// <summary>
/// <see cref="IHumanReviewGate"/> answered from the UI. The workflow awaits; an API call supplies the decision.
/// Plan review walks the configured approval chain (e.g. Planner → PlanChecker → Physician): each step must be approved
/// by someone holding that role; any step can send the plan back, which starts another optimization round and,
/// after it, the chain again from the first step.
/// </summary>
public sealed class WebReviewGate(string jobId, JobStore store, AccessOptions access, Action<PendingReview?> onPendingChanged) : IHumanReviewGate
{
    private readonly object _gate = new();
    private TaskCompletionSource<ReviewDecision>? _waiting;
    private PendingReview? _pending;
    private int _planRound;
    private readonly HashSet<string> _approversThisRound = new(StringComparer.OrdinalIgnoreCase);

    public PendingReview? Pending { get { lock (_gate) return _pending; } }

    public Task<ReviewDecision> ReviewSpecAsync(PlanningContext ctx, CancellationToken ct) =>
        WaitAsync(new PendingReview("spec", 1, 1, null, Permissions.SpecApprove, DateTimeOffset.UtcNow), ct);

    public async Task<ReviewDecision> ReviewPlanAsync(PlanningContext ctx, string reportMarkdown, CancellationToken ct)
    {
        lock (_gate) { _planRound++; _approversThisRound.Clear(); }
        var chain = access.ApprovalChain.Count > 0 ? access.ApprovalChain : [null!];
        for (int i = 0; i < chain.Count; i++)
        {
            var decision = await WaitAsync(
                new PendingReview("plan", i + 1, chain.Count, chain[i], Permissions.PlanReview, DateTimeOffset.UtcNow), ct);
            if (!decision.Approved) return decision;
        }
        return ReviewDecision.Approve($"Approved by {chain.Count} step(s)");
    }

    /// <summary>Called by the API on behalf of a signed-in user.</summary>
    public (ReviewSubmitResult Result, string Message) Submit(UserAccess user, bool approve, string? comment)
    {
        TaskCompletionSource<ReviewDecision> waiting;
        PendingReview pending;
        lock (_gate)
        {
            if (_waiting is null || _pending is null) return (ReviewSubmitResult.NoPendingReview, "Nothing is awaiting review.");
            pending = _pending;
            if (!user.Has(pending.RequiredPermission))
                return (ReviewSubmitResult.Forbidden, $"Requires permission '{pending.RequiredPermission}'.");
            if (pending.Role is { } role && !user.InRole(role))
                return (ReviewSubmitResult.Forbidden, $"This step must be reviewed by role '{role}'.");
            if (pending.Kind == "plan" && approve && access.RequireDistinctApprovers && _approversThisRound.Contains(user.Name))
                return (ReviewSubmitResult.Forbidden, "You already approved an earlier step of this plan review (four-eyes rule).");
            if (!approve && string.IsNullOrWhiteSpace(comment))
                return (ReviewSubmitResult.Invalid, "A comment is required when requesting changes.");

            if (pending.Kind == "plan" && approve) _approversThisRound.Add(user.Name);
            waiting = _waiting;
            _waiting = null;
            _pending = null;
        }

        store.AddReview(new ReviewRecord(jobId, pending.Kind == "plan" ? _planRound : 0, pending.Kind, pending.Step, pending.Role,
            user.Name, approve, comment, DateTimeOffset.UtcNow));
        onPendingChanged(null);
        waiting.TrySetResult(approve ? ReviewDecision.Approve(comment) : ReviewDecision.RequestChanges(comment!));
        return (ReviewSubmitResult.Accepted, approve ? "Approved." : "Changes requested.");
    }

    private Task<ReviewDecision> WaitAsync(PendingReview pending, CancellationToken ct)
    {
        var tcs = new TaskCompletionSource<ReviewDecision>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_gate)
        {
            _waiting = tcs;
            _pending = pending;
        }
        ct.Register(() => tcs.TrySetCanceled(ct));
        onPendingChanged(pending);
        return tcs.Task;
    }
}
