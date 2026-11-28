using System.Text.Json.Serialization;

namespace RTAgents.Core.Api;

// Request/response types of the RTAgents.Server API, shared by the server and every client (RTAgents.Client →
// Blazor web, Avalonia desktop), so both sides always agree on the wire format.

[JsonConverter(typeof(JsonStringEnumConverter<JobStatus>))]
public enum JobStatus { Queued, Running, AwaitingReview, Completed, Failed, Cancelled, Interrupted }

/// <summary>A review the workflow is waiting for. <see cref="Role"/> is set for plan-review steps of the approval chain.</summary>
public sealed record PendingReview(string Kind, int Step, int TotalSteps, string? Role, string RequiredPermission, DateTimeOffset Since);

public sealed record JobRecord(
    string Id, string Label, string CreatedBy, DateTimeOffset CreatedUtc, DateTimeOffset UpdatedUtc,
    JobStatus Status, string Phase, string Mode, string Tps, PendingReview? PendingReview,
    string? FailureReason, string RunDirectory)
{
    [JsonIgnore] public bool IsActive => Status is JobStatus.Queued or JobStatus.Running or JobStatus.AwaitingReview;
}

public sealed record JobEvent(long Id, string JobId, DateTimeOffset Utc, string Kind, string Actor, string Message);

public sealed record ReviewRecord(string JobId, int Round, string Kind, int Step, string? Role, string User,
    bool Approved, string? Comment, DateTimeOffset Utc);

public sealed record JobDetail(JobRecord Job, IReadOnlyList<ReviewRecord> Reviews, IReadOnlyList<string> ApprovalChain);

public sealed record StartJobRequest(string? Label = null, string Mode = "offline", string Tps = "simulator", int Seed = 42, int MaxOptimizations = 12);

public sealed record ReviewRequest(bool Approve, string? Comment);

public sealed record WidgetInfo(string Id, string Title);

public sealed record MeResponse(string Name, IReadOnlyList<string> Roles, IReadOnlyList<string> Permissions, IReadOnlyList<WidgetInfo> Dashboard);

public sealed record AuthModeResponse(string Mode);

/// <summary>Live update pushed on the SignalR hub <c>/hubs/jobs</c> as "jobEvent".</summary>
public sealed record JobEventMessage(long Id, string JobId, string Kind, string Actor, string Message, JobStatus? Status, string? Phase);

/// <summary>Cumulative DVH curves of the plan in the TPS (points are [dose Gy, volume %]).</summary>
public sealed record DvhExport(int? IterationIndex, IReadOnlyList<DvhSeries> Curves);

public sealed record DvhSeries(string StructureId, IReadOnlyList<double[]> Points);

// ---- Plan chat ("Ask about this plan") --------------------------------------------------------------------------

/// <summary>One message in a job's plan conversation. Role: "user" (a reviewer) or "assistant" (the read-only plan assistant).</summary>
public sealed record ChatMessage(
    long Id, string JobId, string Role, string Author, string Text,
    IReadOnlyList<int> ReferencedIterations, string? SuggestedChangeRequest, DateTimeOffset Utc);

public sealed record AskRequest(string Message);
