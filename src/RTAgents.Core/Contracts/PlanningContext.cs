using System.Text.Json;
using System.Text.Json.Serialization;
using RTAgents.Core.Domain;

namespace RTAgents.Core.Contracts;

[JsonConverter(typeof(JsonStringEnumConverter<WorkflowPhase>))]
public enum WorkflowPhase
{
    Intake,
    ProtocolMapping,
    SpecReview,
    StructurePrep,
    BeamSetup,
    Optimization,
    Critique,
    DeterministicQa,
    InstitutionalReports,
    Report,
    HumanReview,
    Completed,
    Failed,
}

/// <summary>One optimizer run as recorded on the blackboard.</summary>
public sealed record OptimizationIteration(
    int Index,
    string SnapshotId,
    ObjectiveSet Objectives,
    IReadOnlyList<GoalEvaluation> Evaluations,
    PlanScore Score,
    double MonitorUnits,
    string Actor,
    DateTimeOffset Timestamp);

public sealed record QaFinding(string CheckId, bool Passed, string Severity, string Message);

/// <summary>
/// The blackboard: single source of truth for one planning job.
/// Persisted after every phase so a job can resume after a crash.
/// </summary>
public sealed class PlanningContext
{
    public required CaseInfo Case { get; init; }
    public WorkflowPhase Phase { get; set; } = WorkflowPhase.Intake;
    public CaseSummary? CaseSummary { get; set; }
    public ProtocolSelection? ProtocolSelection { get; set; }
    public PlanningSpec? Spec { get; set; }
    public List<string> CreatedStructures { get; init; } = [];
    public List<OptimizationIteration> Iterations { get; init; } = [];
    public List<OptimizationResult> OptimizationResults { get; init; } = [];
    public List<Critique> Critiques { get; init; } = [];
    public List<QaFinding> QaFindings { get; set; } = [];

    /// <summary>Institutional reports (PCT, DVH summary, …) for the current draft; files live in the run folder.</summary>
    public List<ExternalReport> ExternalReports { get; set; } = [];
    public PlanReport? Report { get; set; }
    public List<string> HumanComments { get; init; } = [];
    public List<string> PhaseLog { get; init; } = [];
    public string? FailureReason { get; set; }

    [JsonIgnore]
    public OptimizationIteration? BestIteration =>
        Iterations.OrderByDescending(i => i.Score.HardConstraintsMet).ThenByDescending(i => i.Score.Score).FirstOrDefault();

    [JsonIgnore] public OptimizationIteration? LatestIteration => Iterations.LastOrDefault();

    /// <summary>
    /// Index of the iteration that is actually in the TPS after the final restore, when the TPS could not restore
    /// the best iteration exactly (a real optimizer re-run). Null = the best iteration is in the TPS.
    /// </summary>
    public int? PlanInTpsIndex { get; set; }

    /// <summary>The iteration the report, QA and reviewers see: what is actually in the TPS.</summary>
    [JsonIgnore]
    public OptimizationIteration? SelectedIteration =>
        PlanInTpsIndex is int i ? Iterations.FirstOrDefault(x => x.Index == i) ?? BestIteration : BestIteration;

    public void Transition(WorkflowPhase next, string? reason = null)
    {
        PhaseLog.Add($"{DateTimeOffset.UtcNow:O} {Phase} -> {next}{(reason is null ? "" : $" ({reason})")}");
        Phase = next;
    }

    public async Task SaveAsync(string path, CancellationToken ct = default)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        await using var fs = File.Create(path);
        await JsonSerializer.SerializeAsync(fs, this, RtJson.Indented, ct);
    }

    public static async Task<PlanningContext> LoadAsync(string path, CancellationToken ct = default)
    {
        await using var fs = File.OpenRead(path);
        return await JsonSerializer.DeserializeAsync<PlanningContext>(fs, RtJson.Indented, ct)
               ?? throw new InvalidDataException($"Empty checkpoint: {path}");
    }
}
