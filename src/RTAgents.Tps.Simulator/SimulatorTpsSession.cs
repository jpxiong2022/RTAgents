using RTAgents.Core.Domain;
using RTAgents.Tps.Abstractions;

namespace RTAgents.Tps.Simulator;

/// <summary>
/// In-process fake TPS. The "optimizer" converts objectives into a few pressure parameters and the
/// "dose engine" maps those to per-voxel dose with a parametric model:
/// <list type="bullet">
/// <item>OAR voxels outside the target: D = Rx·exp(−d/λ), λ shrinks with that organ's sparing pressure.</item>
/// <item>OAR∩target overlap voxels: under-dosed in proportion to OAR pressure vs. target protection
///       (this is where coverage is traded for sparing).</item>
/// <item>Pure target voxels: Rx·1.02 with heterogeneity that grows with total pressure unless the
///       target has an upper (hot-spot) objective.</item>
/// <item>MU grows with total modulation pressure.</item>
/// </list>
/// Deterministic for a given case seed and objective set.
/// </summary>
public sealed class SimulatorTpsSession : ITpsSession
{
    private readonly SimulatedCase _case;
    private readonly Dictionary<string, (StructureRole Role, int[] Voxels, bool Clinician)> _structures;
    private readonly Dictionary<string, PlanState> _snapshots = new();
    private PlanState _state = new(ObjectiveSet.Empty, null, null, null);
    private int _snapshotCounter;

    /// <param name="Organ">Sparing pressure on each OAR's voxels outside the target.</param>
    /// <param name="OrganOverlap">Pressure on each OAR's voxels inside the target (only from objectives on structures
    /// that include the overlap — OAR-minus-target helpers avoid it, as in a real TPS).</param>
    private sealed record Pressures(double[] Organ, double[] OrganOverlap, double Spill, double TargetProtection, double HotspotControl)
    {
        public double Total => Organ.Sum() + Spill;
    }

    private sealed record PlanState(ObjectiveSet Objectives, BeamSetup? Beams, Pressures? Pressures, double[]? Dose);

    public SimulatorTpsSession(SimulatedCase simulatedCase)
    {
        _case = simulatedCase;
        _structures = new(simulatedCase.Structures, StringComparer.OrdinalIgnoreCase);
    }

    public string JobId => _case.Info.JobId;
    private double Rx => _case.Info.Prescription.TotalDoseGy;

    public Task<CaseInfo> GetCaseAsync(CancellationToken ct = default) => Task.FromResult(_case.Info);

    public Task<IReadOnlyList<StructureInfo>> GetStructuresAsync(CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<StructureInfo>>(_structures
            .Select(kv => ToInfo(kv.Key, kv.Value.Role, kv.Value.Voxels, kv.Value.Clinician))
            .OrderBy(s => s.Role).ThenBy(s => s.Id).ToList());

    public Task<StructureInfo> CreateStructureAsync(StructureOperation op, CancellationToken ct = default)
    {
        if (_structures.ContainsKey(op.NewId))
            throw new TpsException($"Structure '{op.NewId}' already exists; choose a new id.");
        var source = GetStructure(op.SourceId);
        var vox = _case.Voxels;
        IEnumerable<int> result;

        switch (op.Kind)
        {
            case StructureOperationKind.Margin:
                RequireTarget(op.SourceId, source.Role);
                double m = (op.MarginMm ?? throw new TpsException("Margin requires marginMm.")) / 10.0;
                result = source.Voxels.Concat(Enumerable.Range(0, vox.Length)
                    .Where(i => !vox[i].InTarget && vox[i].DistToTargetCm > 0 && vox[i].DistToTargetCm <= m));
                break;
            case StructureOperationKind.Ring:
                RequireTarget(op.SourceId, source.Role);
                double inner = (op.InnerMm ?? 0) / 10.0;
                double outer = (op.OuterMm ?? throw new TpsException("Ring requires outerMm.")) / 10.0;
                if (outer <= inner) throw new TpsException("outerMm must be greater than innerMm.");
                result = Enumerable.Range(0, vox.Length)
                    .Where(i => !vox[i].InTarget && vox[i].DistToTargetCm > inner && vox[i].DistToTargetCm <= outer);
                break;
            case StructureOperationKind.Subtract:
            case StructureOperationKind.Intersect:
            case StructureOperationKind.Union:
                var other = GetStructure(op.OtherId ?? throw new TpsException($"{op.Kind} requires otherId."));
                var otherSet = other.Voxels.ToHashSet();
                result = op.Kind switch
                {
                    StructureOperationKind.Subtract => source.Voxels.Where(i => !otherSet.Contains(i)),
                    StructureOperationKind.Intersect => source.Voxels.Where(otherSet.Contains),
                    _ => source.Voxels.Union(other.Voxels),
                };
                break;
            default:
                throw new TpsException($"Unsupported operation {op.Kind}.");
        }

        var arr = result.Distinct().ToArray();
        if (arr.Length == 0) throw new TpsException($"Operation produced an empty structure '{op.NewId}'.");
        _structures[op.NewId] = (StructureRole.Helper, arr, false);
        InvalidateDose();
        return Task.FromResult(ToInfo(op.NewId, StructureRole.Helper, arr, false));
    }

    public Task ApplyBeamSetupAsync(BeamSetup setup, CancellationToken ct = default)
    {
        if (setup.Arcs.Count == 0) throw new TpsException("Beam setup needs at least one arc/field.");
        _state = _state with { Beams = setup };
        InvalidateDose();
        return Task.CompletedTask;
    }

    public Task<BeamSetup?> GetBeamSetupAsync(CancellationToken ct = default) => Task.FromResult(_state.Beams);

    public Task<ObjectiveSet> GetObjectivesAsync(CancellationToken ct = default) => Task.FromResult(_state.Objectives);

    public Task SetObjectivesAsync(ObjectiveSet objectives, CancellationToken ct = default)
    {
        foreach (var o in objectives.Objectives) GetStructure(o.StructureId);
        _state = _state with { Objectives = objectives };
        return Task.CompletedTask;
    }

    public Task<OptimizationRun> OptimizeAsync(OptimizationOptions options, CancellationToken ct = default)
    {
        if (_state.Beams is null) throw new TpsException("No beams. Apply a beam setup before optimizing.");
        if (!_state.Objectives.Objectives.Any(o => o.Kind == ObjectiveKind.Lower &&
                                                   Composition(o.StructureId).TargetFrac > 0.5))
            throw new TpsException("No lower objective on a target structure; the optimizer would not cover the target.");

        _state = _state with { Pressures = ComputePressures(_state.Objectives), Dose = null };
        return Task.FromResult(new OptimizationRun(true, Math.Min(options.MaxIterations, 100), "Optimization converged."));
    }

    public Task CalculateDoseAsync(CancellationToken ct = default)
    {
        var p = _state.Pressures ?? throw new TpsException("Plan has not been optimized.");
        var beams = _state.Beams!;
        double lambda0 = beams.Technique == Technique.ThreeD ? 3.5 : 3.0 / (1 + 0.1 * (beams.Arcs.Count - 1));
        double sigma = 0.010 + 0.003 * p.Total / (1 + p.HotspotControl);
        double organSum = p.Organ.Sum();

        var vox = _case.Voxels;
        var dose = new double[vox.Length];
        for (int i = 0; i < vox.Length; i++)
        {
            var v = vox[i];
            if (v.InTarget)
            {
                if (v.OrganIndex >= 0)
                {
                    double s = p.OrganOverlap[v.OrganIndex];
                    double r = s <= 0 ? 0 : 0.08 * s / (s + 2 * p.TargetProtection);
                    dose[i] = Rx * (1 - r) * (1 + 0.005 * v.Noise);
                }
                else dose[i] = Rx * 1.02 * (1 + sigma * v.Noise);
            }
            else
            {
                double pressure = v.OrganIndex >= 0 ? p.Organ[v.OrganIndex] + 0.5 * p.Spill : 0.5 * p.Spill + 0.05 * organSum;
                double lambda = lambda0 / (1 + pressure);
                // Outside the target dose never exceeds Rx in this surrogate (hot spots belong in the target).
                dose[i] = Math.Clamp(Rx * Math.Exp(-v.DistToTargetCm / lambda) * (1 + 0.02 * v.Noise), 0, Rx);
            }
        }
        _state = _state with { Dose = dose };
        return Task.CompletedTask;
    }

    public Task<DvhCurve> GetDvhAsync(string structureId, CancellationToken ct = default)
    {
        var dose = _state.Dose ?? throw new TpsException("Dose is not calculated.");
        var s = GetStructure(structureId);
        return Task.FromResult(new DvhCurve(structureId, s.Voxels.Select(i => dose[i])));
    }

    public Task<PlanMetrics> GetPlanMetricsAsync(CancellationToken ct = default)
    {
        if (_state.Dose is null || _state.Pressures is null)
            return Task.FromResult(new PlanMetrics(false, 0, 0, 0, ""));
        var p = _state.Pressures;
        double mu = 350 + 90 * p.Total + 40 * p.HotspotControl;
        int argMax = 0;
        for (int i = 1; i < _state.Dose.Length; i++) if (_state.Dose[i] > _state.Dose[argMax]) argMax = i;
        var v = _case.Voxels[argMax];
        string where = v.InTarget ? _case.Info.Prescription.TargetId : v.OrganIndex >= 0 ? _case.OrganNames[v.OrganIndex] : "BODY";
        double fx = _case.Info.Prescription.DosePerFractionGy;
        return Task.FromResult(new PlanMetrics(true, Math.Round(mu, 1), Math.Round(mu / fx, 1),
            Math.Round(_state.Dose[argMax], 2), where));
    }

    public Task<string> SnapshotAsync(string label, CancellationToken ct = default)
    {
        var id = $"snap-{++_snapshotCounter:D3}-{label}";
        _snapshots[id] = _state;
        return Task.FromResult(id);
    }

    public Task RestoreAsync(string snapshotId, CancellationToken ct = default)
    {
        _state = _snapshots.TryGetValue(snapshotId, out var s) ? s : throw new TpsException($"Unknown snapshot '{snapshotId}'.");
        return Task.CompletedTask;
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    // ---------------------------------------------------------------------------------------------

    private Pressures ComputePressures(ObjectiveSet set)
    {
        var organ = new double[_case.OrganNames.Count];
        var overlap = new double[_case.OrganNames.Count];
        double spill = 0, protection = 0, hotspot = 0;

        foreach (var o in set.Objectives)
        {
            var c = Composition(o.StructureId);
            double w = o.Priority / 100.0;
            double doseFrac = o.DoseGy / Rx;
            switch (o.Kind)
            {
                case ObjectiveKind.Lower:
                    protection += w * c.TargetFrac;
                    break;
                case ObjectiveKind.Upper when doseFrac >= 0.95:
                    hotspot += w * c.TargetFrac;
                    break;
                case ObjectiveKind.Upper:
                case ObjectiveKind.Mean:
                    double strength = w * Math.Max(0, 1.2 - doseFrac) *
                                      (o.Kind == ObjectiveKind.Mean ? 0.8 : 1.5 - o.VolumePercent / 100.0);
                    for (int k = 0; k < organ.Length; k++)
                    {
                        organ[k] += strength * c.OrganFrac[k];
                        if (c.HasOverlap[k]) overlap[k] += strength * c.OrganFrac[k];
                    }
                    spill += strength * c.NormalFrac;
                    break;
            }
        }

        for (int k = 0; k < organ.Length; k++) { organ[k] = Math.Min(organ[k], 4.0); overlap[k] = Math.Min(overlap[k], 4.0); }
        return new Pressures(organ, overlap, Math.Min(spill, 4.0), Math.Max(protection, 0.3), hotspot);
    }

    private (double TargetFrac, double[] OrganFrac, bool[] HasOverlap, double NormalFrac) Composition(string structureId)
    {
        var s = GetStructure(structureId);
        var organFrac = new double[_case.OrganNames.Count];
        var hasOverlap = new bool[_case.OrganNames.Count];
        int target = 0, normal = 0;
        foreach (var i in s.Voxels)
        {
            var v = _case.Voxels[i];
            if (v.InTarget) target++;
            if (v.OrganIndex >= 0) { organFrac[v.OrganIndex]++; if (v.InTarget) hasOverlap[v.OrganIndex] = true; }
            else if (!v.InTarget) normal++;
        }
        double n = s.Voxels.Length;
        for (int k = 0; k < organFrac.Length; k++) organFrac[k] /= n;
        return (target / n, organFrac, hasOverlap, normal / n);
    }

    private (StructureRole Role, int[] Voxels, bool Clinician) GetStructure(string id) =>
        _structures.TryGetValue(id, out var s) ? s : throw new TpsException($"Unknown structure '{id}'.");

    private static void RequireTarget(string id, StructureRole role)
    {
        if (role != StructureRole.Target)
            throw new TpsException($"Margin/Ring are only supported around target structures in the simulator ('{id}' is {role}).");
    }

    private void InvalidateDose() => _state = _state with { Pressures = null, Dose = null };

    private static StructureInfo ToInfo(string id, StructureRole role, int[] voxels, bool clinician) =>
        new(id, role, Math.Round(voxels.Length * SimulatedCase.VoxelCc, 1), voxels.Length == 0, clinician);
}

public sealed class SimulatorTpsSessionFactory(Func<string, SimulatedCase> caseProvider) : ITpsSessionFactory
{
    public Task<ITpsSession> OpenAsync(string jobId, CancellationToken ct = default) =>
        Task.FromResult<ITpsSession>(new SimulatorTpsSession(caseProvider(jobId)));
}
