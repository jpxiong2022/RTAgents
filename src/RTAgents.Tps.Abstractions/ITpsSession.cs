using RTAgents.Core.Domain;

namespace RTAgents.Tps.Abstractions;

/// <summary>
/// TPS-neutral plan manipulation primitives. Implemented by:
///  - RTAgents.Tps.Simulator  (in-process, for development, tests and CI)
///  - a gRPC client to the ESAPI gateway (net48 process next to Eclipse) — planned
/// Implementations must only ever touch the plan created for this job.
/// </summary>
public interface ITpsSession : IAsyncDisposable
{
    string JobId { get; }

    Task<CaseInfo> GetCaseAsync(CancellationToken ct = default);
    Task<IReadOnlyList<StructureInfo>> GetStructuresAsync(CancellationToken ct = default);

    /// <summary>Create a helper structure. Must never modify clinician-drawn contours.</summary>
    Task<StructureInfo> CreateStructureAsync(StructureOperation op, CancellationToken ct = default);

    Task ApplyBeamSetupAsync(BeamSetup setup, CancellationToken ct = default);
    Task<BeamSetup?> GetBeamSetupAsync(CancellationToken ct = default);

    Task<ObjectiveSet> GetObjectivesAsync(CancellationToken ct = default);
    Task SetObjectivesAsync(ObjectiveSet objectives, CancellationToken ct = default);

    Task<OptimizationRun> OptimizeAsync(OptimizationOptions options, CancellationToken ct = default);
    Task CalculateDoseAsync(CancellationToken ct = default);

    Task<DvhCurve> GetDvhAsync(string structureId, CancellationToken ct = default);
    Task<PlanMetrics> GetPlanMetricsAsync(CancellationToken ct = default);

    /// <summary>Save the current plan state (objectives, beams, dose) and return its id.</summary>
    Task<string> SnapshotAsync(string label, CancellationToken ct = default);
    Task RestoreAsync(string snapshotId, CancellationToken ct = default);

    /// <summary>
    /// False when <see cref="RestoreAsync"/> re-applies objectives and re-optimizes instead of restoring the exact
    /// dose (a real TPS optimizer is not bit-reproducible). The workflow then re-evaluates the restored plan so the
    /// report shows what is actually in the TPS.
    /// </summary>
    bool RestoreIsExact => true;
}

public interface ITpsSessionFactory
{
    Task<ITpsSession> OpenAsync(string jobId, CancellationToken ct = default);
}

public class TpsException(string message) : Exception(message);
