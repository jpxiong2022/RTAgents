using System.Text.Json;
using RTAgents.Core.Domain;
using RTAgents.Tps.Abstractions;

namespace RTAgents.Tps.EsapiService;

/// <summary>
/// <see cref="ITpsSession"/> over the AIService Eclipse bridge (MAITE.Agent.exe → ESAPI).
/// <list type="bullet">
/// <item><b>Identity:</b> the real patient ID is used only in requests to the bridge. Everything returned to the
/// workflow (CaseInfo, errors) carries the job ID / pseudonym instead.</item>
/// <item><b>Write protection:</b> mutating calls are refused unless the system allows writes and the plan ID starts
/// with the RTAgents prefix. Helper structures are only created, never edited; clinician structures are never touched.</item>
/// <item><b>Speed:</b> each bridge call costs ~5–15 s of ESAPI start-up, so DVH curves for all structures are fetched
/// in one call and cached until the plan changes.</item>
/// <item><b>Snapshots:</b> objectives and beams are kept client-side; restore re-applies them and re-optimizes
/// (<see cref="RestoreIsExact"/> = false).</item>
/// </list>
/// </summary>
public sealed class EsapiServiceTpsSession : ITpsSession
{
    private readonly MaiteClient _client;
    private readonly EsapiServiceSettings _settings;
    private readonly EclipseSystem _system;
    private readonly EsapiJob _job;
    private readonly CaseInfo _case;
    private readonly HashSet<string> _createdStructures = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<string> _createdBeams = [];
    private readonly Dictionary<string, (ObjectiveSet Objectives, BeamSetup? Beams)> _snapshots = new();

    private IReadOnlyList<StructureInfo>? _structures;
    private Dictionary<string, DvhCurve>? _dvhCache;
    private PlanMetrics? _metricsCache;
    private ObjectiveSet _objectives = ObjectiveSet.Empty;
    private BeamSetup? _beams;
    private bool _optimized, _doseCalculated;
    private int _snapshotCounter;

    public EsapiServiceTpsSession(MaiteClient client, EsapiServiceSettings settings, EsapiJob job, string jobId)
    {
        job.Validate();
        _client = client;
        _settings = settings;
        _system = settings.GetSystem(job.System);
        _job = job;
        JobId = jobId;
        _case = new CaseInfo(jobId, job.DiseaseSite, job.Technique, job.Prescription, job.ClinicalNotes);
        if (!job.PlanId.StartsWith(settings.PlanIdPrefix, StringComparison.OrdinalIgnoreCase))
            throw new TpsException($"Plan ID must start with '{settings.PlanIdPrefix}' (RTAgents only modifies its own plans).");
    }

    public string JobId { get; }
    public bool RestoreIsExact => false;
    public bool WritesAllowed => _system.AllowWrites;

    public Task<CaseInfo> GetCaseAsync(CancellationToken ct = default) => Task.FromResult(_case);

    public async Task<IReadOnlyList<StructureInfo>> GetStructuresAsync(CancellationToken ct = default)
    {
        if (_structures is not null) return _structures;
        var resp = await _client.GetAsync(_client.PatientPath("structures"), ct);
        var list = new List<StructureInfo>();
        foreach (var s in resp["structures"]?.AsArray() ?? [])
        {
            var id = s!["id"]!.ToString();
            var vol = s["volume_cc"]?.GetValue<double>() ?? 0;
            var created = _createdStructures.Contains(id);
            var role = created ? StructureRole.Helper : MaiteFormats.RoleFromDicomType(s["dicom_type"]?.ToString() ?? "", id);
            list.Add(new StructureInfo(id, role, vol, vol <= 0, IsClinicianContour: !created));
        }
        return _structures = list.OrderBy(s => s.Role).ThenBy(s => s.Id).ToList();
    }

    public async Task<StructureInfo> CreateStructureAsync(StructureOperation op, CancellationToken ct = default)
    {
        EnsureWritable("create a structure");
        var existing = await GetStructuresAsync(ct);
        if (existing.Any(s => s.Id.Equals(op.NewId, StringComparison.OrdinalIgnoreCase)))
            throw new TpsException($"Structure '{op.NewId}' already exists; choose a new id.");
        if (op.NewId.Length > 16) throw new TpsException($"Structure id '{op.NewId}' is longer than Eclipse's 16 characters.");

        var resp = op.Kind switch
        {
            StructureOperationKind.Margin => await _client.PostAsync("margin-structure", new
            {
                patient_id = _job.PatientId, source_name = op.SourceId, new_name = op.NewId,
                margin_mm = op.MarginMm ?? throw new TpsException("Margin requires marginMm."),
            }, ct),
            StructureOperationKind.Ring => await _client.PostAsync("ring-structure", new
            {
                patient_id = _job.PatientId, source = op.SourceId, result_name = op.NewId,
                inner_mm = op.InnerMm ?? 0, outer_mm = op.OuterMm ?? throw new TpsException("Ring requires outerMm."),
            }, ct),
            StructureOperationKind.Subtract or StructureOperationKind.Intersect or StructureOperationKind.Union =>
                await _client.PostAsync("boolean-structures", new
                {
                    patient_id = _job.PatientId, struct_a = op.SourceId,
                    struct_b = op.OtherId ?? throw new TpsException($"{op.Kind} requires otherId."),
                    operation = op.Kind switch { StructureOperationKind.Subtract => "SUB", StructureOperationKind.Intersect => "AND", _ => "OR" },
                    result_name = op.NewId,
                }, ct),
            _ => throw new TpsException($"Unsupported operation {op.Kind}."),
        };

        _createdStructures.Add(op.NewId);
        _structures = null;
        if (resp["is_empty"]?.GetValue<bool>() == true)
            throw new TpsException($"Operation produced an empty structure '{op.NewId}'.");
        var vol = resp["volume_cc"]?.GetValue<double>();
        var info = (await GetStructuresAsync(ct)).FirstOrDefault(s => s.Id.Equals(op.NewId, StringComparison.OrdinalIgnoreCase));
        return info ?? new StructureInfo(op.NewId, StructureRole.Helper, vol ?? 0, false, false);
    }

    public async Task ApplyBeamSetupAsync(BeamSetup setup, CancellationToken ct = default)
    {
        EnsureWritable("set beams");
        if (setup.Technique != Technique.Vmat) throw new TpsException("Only VMAT is supported by the Eclipse adapter so far.");
        if (setup.Arcs.Count == 0) throw new TpsException("Beam setup needs at least one arc.");

        foreach (var id in _createdBeams.ToList())
        {
            await _client.PostAsync("remove-beam", new { patient_id = _job.PatientId, plan_id = _job.PlanId, beam_id = id }, ct);
            _createdBeams.Remove(id);
        }
        var iso = _job.Isocenter!;
        for (int i = 0; i < setup.Arcs.Count; i++)
        {
            var a = setup.Arcs[i];
            var beamId = $"AI_ARC{i + 1}";
            await _client.PostAsync("add-arc-beam", new
            {
                patient_id = _job.PatientId, plan_id = _job.PlanId, beam_id = beamId,
                machine_id = _job.MachineId, energy = $"{setup.EnergyMv}X", dose_rate = _settings.DoseRateMuPerMin,
                gantry = a.GantryStartDeg, gantry_stop = a.GantryStopDeg, arc_direction = a.Clockwise ? "CW" : "CCW",
                collimator = a.CollimatorDeg, couch = a.CouchDeg,
                isocenter = new { x_mm = iso.X, y_mm = iso.Y, z_mm = iso.Z },
            }, ct);
            _createdBeams.Add(beamId);
        }
        _beams = setup;
        Invalidate(optimized: false);
    }

    public Task<BeamSetup?> GetBeamSetupAsync(CancellationToken ct = default) => Task.FromResult(_beams);

    public Task<ObjectiveSet> GetObjectivesAsync(CancellationToken ct = default) => Task.FromResult(_objectives);

    public async Task SetObjectivesAsync(ObjectiveSet objectives, CancellationToken ct = default)
    {
        EnsureWritable("set objectives");
        await _client.PostAsync("set-objectives", new
        {
            patient_id = _job.PatientId, plan_id = _job.PlanId,
            objectives = objectives.Objectives.Select(MaiteFormats.ToObjectiveSpec).ToArray(),
        }, ct);
        _objectives = objectives;
    }

    public async Task<OptimizationRun> OptimizeAsync(OptimizationOptions options, CancellationToken ct = default)
    {
        EnsureWritable("optimize");
        if (_beams is null) throw new TpsException("No beams. Apply a beam setup before optimizing.");
        var mode = options.ContinueFromPrevious && _optimized ? "continue" : "first";
        var resp = await _client.PostAsync("optimize", new { patient_id = _job.PatientId, plan_id = _job.PlanId, mode }, ct);
        var ok = resp["success"]?.GetValue<bool>() ?? true;
        Invalidate(optimized: true);
        return new OptimizationRun(ok, 0, $"Eclipse {resp["technique"]?.ToString() ?? "VMAT"} optimization ({mode}) {(ok ? "completed" : "did not converge")}.");
    }

    public async Task CalculateDoseAsync(CancellationToken ct = default)
    {
        EnsureWritable("calculate dose");
        if (!_optimized) throw new TpsException("Plan has not been optimized.");
        await _client.PostAsync("calc-dose", new { patient_id = _job.PatientId, plan_id = _job.PlanId }, ct);
        _dvhCache = null;
        _metricsCache = null;
        _doseCalculated = true;
    }

    public async Task<DvhCurve> GetDvhAsync(string structureId, CancellationToken ct = default)
    {
        if (!_doseCalculated) throw new TpsException("Dose is not calculated.");
        if (_dvhCache is null || !_dvhCache.ContainsKey(structureId))
        {
            // One ESAPI round trip for every non-empty structure (plus the requested one).
            var ids = (await GetStructuresAsync(ct)).Where(s => !s.IsEmpty).Select(s => s.Id)
                      .Append(structureId).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            var resp = await _client.RunAsync(_settings.DvhCurvesCommand,
                [_job.PatientId, _job.PlanId, JsonSerializer.Serialize(ids)], ct);
            _dvhCache = MaiteFormats.ParseDvhCurves(resp);
        }
        return _dvhCache.TryGetValue(structureId, out var c) ? c
            : throw new TpsException($"No DVH for structure '{structureId}' (missing or empty).");
    }

    public async Task<PlanMetrics> GetPlanMetricsAsync(CancellationToken ct = default)
    {
        if (!_doseCalculated) return new PlanMetrics(false, 0, 0, 0, "");
        if (_metricsCache is not null) return _metricsCache;
        var mu = MaiteFormats.ParseTotalMu(await _client.GetAsync(PlanPath("mu-summary"), ct));
        var (dmax, where) = MaiteFormats.ParseDmax(await _client.GetAsync(PlanPath("dmax-location"), ct));
        return _metricsCache = new PlanMetrics(true, mu, mu / _job.Prescription.DosePerFractionGy, dmax, where);
    }

    public Task<string> SnapshotAsync(string label, CancellationToken ct = default)
    {
        var id = $"s{++_snapshotCounter}-{label}";
        _snapshots[id] = (_objectives, _beams);
        return Task.FromResult(id);
    }

    public async Task RestoreAsync(string snapshotId, CancellationToken ct = default)
    {
        if (!_snapshots.TryGetValue(snapshotId, out var s)) throw new TpsException($"Unknown snapshot '{snapshotId}'.");
        if (s.Beams is not null && s.Beams != _beams) await ApplyBeamSetupAsync(s.Beams, ct);
        await SetObjectivesAsync(s.Objectives, ct);
        await OptimizeAsync(new OptimizationOptions(), ct);
        await CalculateDoseAsync(ct);
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private string PlanPath(string rest) =>
        _client.PatientPath($"plans/{Uri.EscapeDataString(_job.PlanId)}/{rest}");

    private void EnsureWritable(string action)
    {
        if (!_system.AllowWrites)
            throw new TpsException($"Refused to {action}: Eclipse system '{_job.System}' is read-only (allowWrites=false in tps-settings.json).");
    }

    private void Invalidate(bool optimized)
    {
        _optimized = optimized;
        _doseCalculated = false;
        _dvhCache = null;
        _metricsCache = null;
    }
}
