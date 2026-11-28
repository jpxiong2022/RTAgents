using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using RTAgents.Agents.Heuristic;
using RTAgents.Core.Audit;
using RTAgents.Core.Contracts;
using RTAgents.Core.Domain;
using RTAgents.Orchestration;
using RTAgents.QA;
using RTAgents.Tools;
using RTAgents.Tps.Abstractions;
using RTAgents.Tps.EsapiService;
using RTAgents.Tps.Simulator;

namespace RTAgents.Tests;

/// <summary>
/// Stand-in for the AIService Eclipse bridge, backed by the simulator: requests are translated into simulator calls
/// and answers are returned in MAITE.Agent's JSON shapes (DVHs as cumulative curves). Lets the full workflow run
/// through <see cref="EsapiServiceTpsSession"/> over real HTTP plumbing.
/// </summary>
internal sealed class FakeEclipseBridge : HttpMessageHandler
{
    public const string PatientId = "00777123";
    private readonly SimulatorTpsSession _sim = new(SimulatedCase.Prostate("bridge"));
    private readonly List<Arc> _arcs = [];
    private readonly Dictionary<string, int> _arcIndex = new();
    public List<(string Method, string Path, JsonNode? Body)> Requests { get; } = [];
    public Func<string, HttpResponseMessage?>? Override { get; set; }

    // ---- AIService job queue (/api/trigger/async, /api/status/{id}) ----
    public Dictionary<string, (bool Ok, string Text)> QueueResults { get; } = new()
    {
        ["PCT"] = (true, $$"""{"plan":"AI_PROST1","patient":"{{PatientId}}","checks":[{"name":"MU","result":"pass"}]}"""),
        ["DVHSummary"] = (false, $"Template not found for patient {PatientId}"),
    };
    public int TooManyRequestsOnce { get; set; }
    public bool LoseJobs { get; set; }
    private readonly Dictionary<string, (string Action, int Polls)> _queue = new();
    public string DvhStyle { get; set; } = "object-gy";

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var path = request.RequestUri!.AbsolutePath;
        var body = request.Content is null ? null : JsonNode.Parse(await request.Content.ReadAsStringAsync(ct));
        Requests.Add((request.Method.Method, path, body));
        if (Override?.Invoke(path) is { } overridden) return overridden;
        if (request.Headers.TryGetValues("X-API-Key", out var keys) && keys.Single() != "test-key")
            return Json(new { detail = "Unauthorized" }, HttpStatusCode.Unauthorized);

        if (path == "/api/trigger/async")
        {
            if (TooManyRequestsOnce-- > 0) return Json(new { }, HttpStatusCode.TooManyRequests);
            var id = Guid.NewGuid().ToString("N");
            _queue[id] = (body!["action"]!.ToString(), 0);
            return Json(new { jobId = id, status = "Queued", statusUrl = $"/api/status/{id}" }, HttpStatusCode.Accepted);
        }
        if (path.StartsWith("/api/status/"))
        {
            var id = path["/api/status/".Length..];
            if (LoseJobs || !_queue.TryGetValue(id, out var q)) return Json(new { error = "not found" }, HttpStatusCode.NotFound);
            _queue[id] = (q.Action, q.Polls + 1);
            if (q.Polls == 0) return Json(new { jobId = id, status = "Processing" });
            var (ok, text) = QueueResults[q.Action];
            return Json(new { jobId = id, status = ok ? "Completed" : "Failed", result = ok ? text : null, error = ok ? null : text });
        }

        const string p = "/api/v1/eclipse/";
        var route = path.StartsWith(p) ? path[p.Length..] : path;
        object result = route switch
        {
            $"patients/{PatientId}/structures" => await Structures(),
            "margin-structure" => await Create(StructureOperationKind.Margin, body!["new_name"], body["source_name"], null, body["margin_mm"]),
            "ring-structure" => await Create(StructureOperationKind.Ring, body!["result_name"], body["source"], null, null, body["inner_mm"], body["outer_mm"]),
            "boolean-structures" => await Create(body!["operation"]!.ToString() switch
                { "SUB" => StructureOperationKind.Subtract, "AND" => StructureOperationKind.Intersect, _ => StructureOperationKind.Union },
                body["result_name"], body["struct_a"], body["struct_b"], null),
            "add-arc-beam" => AddArc(body!),
            "remove-beam" => RemoveBeam(body!),
            "set-objectives" => await SetObjectives(body!),
            "optimize" => await Optimize(),
            "calc-dose" => await Calc(),
            "run" => await Run(body!),
            _ when route.EndsWith("/mu-summary") => await Mu(),
            _ when route.EndsWith("/dmax-location") => await Dmax(),
            _ => throw new InvalidOperationException($"Fake bridge: no route {request.Method} {path}"),
        };
        return Json(result);
    }

    private async Task<object> Structures()
    {
        var list = await _sim.GetStructuresAsync();
        return new
        {
            status = "success", structure_set = "SS1", count = list.Count,
            structures = list.Select(s => new
            {
                id = s.Id,
                dicom_type = s.Role switch { StructureRole.Target => "PTV", StructureRole.External => "EXTERNAL", StructureRole.Helper => "CONTROL", _ => "ORGAN" },
                volume_cc = s.VolumeCc,
            }),
        };
    }

    private async Task<object> Create(StructureOperationKind kind, JsonNode? newId, JsonNode? src, JsonNode? other, JsonNode? margin,
        JsonNode? inner = null, JsonNode? outer = null)
    {
        var info = await _sim.CreateStructureAsync(new StructureOperation(kind, newId!.ToString(), src!.ToString(), other?.ToString(),
            margin?.GetValue<double>(), inner?.GetValue<double>(), outer?.GetValue<double>()));
        return new { status = "success", result = info.Id, is_empty = info.IsEmpty, volume_cc = info.VolumeCc };
    }

    private object AddArc(JsonNode b)
    {
        _arcIndex[b["beam_id"]!.ToString()] = _arcs.Count;
        _arcs.Add(new Arc(b["gantry"]!.GetValue<double>(), b["gantry_stop"]!.GetValue<double>(), b["arc_direction"]!.ToString() == "CW",
            b["collimator"]!.GetValue<double>(), b["couch"]!.GetValue<double>()));
        return new { status = "success" };
    }

    private object RemoveBeam(JsonNode b)
    {
        _arcs.Clear();
        _arcIndex.Clear();
        return new { status = "success" };
    }

    private async Task<object> SetObjectives(JsonNode b)
    {
        var objs = b["objectives"]!.AsArray().Select(o => new Objective(
            o!["structure"]!.ToString(),
            o["type"]!.ToString() switch { "upper" => ObjectiveKind.Upper, "lower" => ObjectiveKind.Lower, _ => ObjectiveKind.Mean },
            o["doseCGy"]!.GetValue<double>() / 100.0,
            o["volume"]?.GetValue<double>() ?? 0,
            o["priority"]!.GetValue<double>())).ToList();
        await _sim.SetObjectivesAsync(new ObjectiveSet(objs));
        return new { status = "success", added = objs.Count };
    }

    private async Task<object> Optimize()
    {
        await _sim.ApplyBeamSetupAsync(new BeamSetup(Technique.Vmat, 6, "iso", _arcs.ToList()));
        var r = await _sim.OptimizeAsync(new OptimizationOptions());
        return new { status = "success", technique = "VMAT", mode = "first", success = r.Converged || true };
    }

    private async Task<object> Calc()
    {
        await _sim.CalculateDoseAsync();
        return new { status = "calculated", dose_unit = "Gy" };
    }

    private async Task<object> Run(JsonNode b)
    {
        if (b["command"]!.ToString() != "get-dvh-curves") throw new InvalidOperationException("unexpected run command");
        var ids = JsonSerializer.Deserialize<string[]>(b["args"]![2]!.ToString())!;
        var curves = new Dictionary<string, object>();
        foreach (var id in ids)
        {
            var c = await _sim.GetDvhAsync(id);
            var pts = new List<(double D, double V)>();
            for (double d = 0; d <= c.MaxGy + 0.1; d += 0.1) pts.Add((d, c.VolumePercentAtDose(d)));
            curves[id] = DvhStyle switch
            {
                "pairs-cgy" => pts.Select(x => new[] { x.D * 100, x.V }).ToArray(),
                _ => (object)pts.Select(x => new { dose_gy = x.D, volume_pct = x.V }).ToArray(),
            };
        }
        return DvhStyle == "pairs-cgy" ? new { status = "success", dose_unit = "cGy", curves } : new { status = "success", curves };
    }

    private async Task<object> Mu()
    {
        var m = await _sim.GetPlanMetricsAsync();
        return new { status = "success", beams = _arcIndex.Keys.Select(k => new { id = k, mu = m.MonitorUnits / _arcIndex.Count }) };
    }

    private async Task<object> Dmax()
    {
        var m = await _sim.GetPlanMetricsAsync();
        return new { status = "success", location_mm = new[] { 0, 0, 0 }, in_structure = m.GlobalMaxLocationStructure, dose_gy = m.GlobalMaxGy };
    }

    public static HttpResponseMessage Json(object o, HttpStatusCode code = HttpStatusCode.OK) =>
        new(code) { Content = new StringContent(JsonSerializer.Serialize(o), Encoding.UTF8, "application/json") };
}

public class EsapiServiceTests
{
    private static EsapiServiceSettings Settings(bool allowWrites = true) => EsapiServiceSettings.Parse($$"""
        { "systems": { "develop": { "baseUrl": "http://bridge.test:8080", "apiKey": "test-key", "allowWrites": {{(allowWrites ? "true" : "false")}} } } }
        """);

    private static EsapiJob Job(string planId = "AI_PROST1") => new()
    {
        System = "develop", PatientId = FakeEclipseBridge.PatientId, CourseId = "C1", PlanId = planId,
        DiseaseSite = "Prostate", Technique = "VMAT", TargetId = "PTV_7000", TotalDoseGy = 70, Fractions = 28,
        MachineId = "LINAC1", Isocenter = new IsocenterMm(1.5, -20, 33),
    };

    private static (EsapiServiceTpsSession Session, FakeEclipseBridge Bridge) Open(bool allowWrites = true, string planId = "AI_PROST1")
    {
        var bridge = new FakeEclipseBridge();
        var settings = Settings(allowWrites);
        var http = MaiteClient.CreateHttpClient(settings.GetSystem("develop"), 60, bridge);
        var client = new MaiteClient(http, FakeEclipseBridge.PatientId, "RT-PSEUDO00001");
        return (new EsapiServiceTpsSession(client, settings, Job(planId), "job-TEST000001"), bridge);
    }

    [Fact]
    public void Example_settings_and_job_files_parse()
    {
        var s = EsapiServiceSettings.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "tps-settings.example.json")));
        Assert.True(s.GetSystem("develop").AllowWrites);
        Assert.False(s.GetSystem("PRODUCT").AllowWrites);              // clinical system read-only by default
        var job = EsapiJob.Load(Path.Combine(AppContext.BaseDirectory, "job.example.json"));
        Assert.StartsWith("AI", job.PlanId);
        Assert.Throws<InvalidDataException>(() => new EsapiJob { PatientId = "x" }.Validate());
    }

    [Fact]
    public void Refuses_plans_without_the_rtagents_prefix() =>
        Assert.Throws<TpsException>(() => Open(planId: "Prostate_1"));

    [Fact]
    public async Task Read_only_system_refuses_writes_before_sending_anything()
    {
        var (tps, bridge) = Open(allowWrites: false);
        var ex = await Assert.ThrowsAsync<TpsException>(() =>
            tps.CreateStructureAsync(new StructureOperation(StructureOperationKind.Margin, "zPTV_5mm", "PTV_7000", MarginMm: 5)));
        Assert.Contains("read-only", ex.Message);
        await Assert.ThrowsAsync<TpsException>(() => tps.SetObjectivesAsync(ObjectiveSet.Empty));
        Assert.DoesNotContain(bridge.Requests, r => r.Method == "POST");
    }

    [Fact]
    public async Task Case_info_and_errors_never_carry_the_patient_id()
    {
        var (tps, bridge) = Open();
        var info = await tps.GetCaseAsync();
        Assert.DoesNotContain(FakeEclipseBridge.PatientId, JsonSerializer.Serialize(info));

        bridge.Override = _ => FakeEclipseBridge.Json(
            new { detail = $"Patient '{FakeEclipseBridge.PatientId}' is busy with another Eclipse command; retry later." }, HttpStatusCode.Conflict);
        var ex = await Assert.ThrowsAsync<TpsException>(() => tps.GetStructuresAsync());
        Assert.DoesNotContain(FakeEclipseBridge.PatientId, ex.Message);
        Assert.Contains("RT-PSEUDO00001", ex.Message);
        Assert.Contains("retry later", ex.Message);
    }

    [Fact]
    public async Task Structures_map_roles_and_helper_operations_use_the_bridge_routes()
    {
        var (tps, bridge) = Open();
        var before = await tps.GetStructuresAsync();
        Assert.Contains(before, s => s.Id == "PTV_7000" && s.Role == StructureRole.Target && s.IsClinicianContour);
        Assert.Contains(before, s => s.Id == "RECTUM" && s.Role == StructureRole.Organ);

        var helper = await tps.CreateStructureAsync(new StructureOperation(StructureOperationKind.Subtract, "zRECTUM_OPT", "RECTUM", "PTV_7000"));
        Assert.Equal(StructureRole.Helper, helper.Role);
        Assert.False(helper.IsClinicianContour);
        var post = bridge.Requests.Single(r => r.Path.EndsWith("/boolean-structures")).Body!;
        Assert.Equal("SUB", post["operation"]!.ToString());
        Assert.Equal(FakeEclipseBridge.PatientId, post["patient_id"]!.ToString());

        await Assert.ThrowsAsync<TpsException>(() =>
            tps.CreateStructureAsync(new StructureOperation(StructureOperationKind.Margin, "RECTUM", "PTV_7000", MarginMm: 3)));
    }

    [Fact]
    public async Task Beam_setup_sends_arcs_with_isocenter_and_replaces_previous_arcs()
    {
        var (tps, bridge) = Open();
        var setup = new BeamSetup(Technique.Vmat, 6, "PTV center", [new Arc(181, 179, true, 30, 0), new Arc(179, 181, false, 330, 0)]);
        await tps.ApplyBeamSetupAsync(setup);
        await tps.ApplyBeamSetupAsync(setup);

        var adds = bridge.Requests.Where(r => r.Path.EndsWith("/add-arc-beam")).Select(r => r.Body!).ToList();
        Assert.Equal(4, adds.Count);
        Assert.Equal(2, bridge.Requests.Count(r => r.Path.EndsWith("/remove-beam")));
        Assert.Equal("6X", adds[0]["energy"]!.ToString());
        Assert.Equal("CCW", adds[1]["arc_direction"]!.ToString());
        Assert.Equal(-20, adds[0]["isocenter"]!["y_mm"]!.GetValue<double>());
        Assert.Equal("LINAC1", adds[0]["machine_id"]!.ToString());
        await Assert.ThrowsAsync<TpsException>(() => tps.ApplyBeamSetupAsync(setup with { Technique = Technique.Imrt }));
    }

    [Theory]
    [InlineData("object-gy")]
    [InlineData("pairs-cgy")]
    public async Task Dvh_curves_are_fetched_once_and_match_the_source_dose(string style)
    {
        var (tps, bridge) = Open();
        bridge.DvhStyle = style;
        await PrepareAndOptimize(tps);

        var ptv = await tps.GetDvhAsync("PTV_7000");
        var rectum = await tps.GetDvhAsync("RECTUM");
        Assert.Single(bridge.Requests, r => r.Path.EndsWith("/run"));     // one ESAPI round trip for all structures

        // Compare against the simulator's own voxel DVH (same deterministic case and objectives).
        var reference = new SimulatorTpsSession(SimulatedCase.Prostate("bridge"));
        await PrepareAndOptimize(reference);
        var refRectum = await reference.GetDvhAsync("RECTUM");
        Assert.InRange(rectum.VolumePercentAtDose(50) - refRectum.VolumePercentAtDose(50), -1.0, 1.0);
        Assert.InRange(ptv.DoseAtVolumePercent(95) - (await reference.GetDvhAsync("PTV_7000")).DoseAtVolumePercent(95), -0.3, 0.3);
        Assert.InRange(rectum.MeanGy - refRectum.MeanGy, -0.5, 0.5);
    }

    [Fact]
    public async Task Plan_metrics_sum_beam_mu_and_report_hotspot()
    {
        var (tps, _) = Open();
        await PrepareAndOptimize(tps);
        var m = await tps.GetPlanMetricsAsync();
        Assert.True(m.DoseCalculated);
        Assert.True(m.MonitorUnits > 0);
        Assert.Equal(m.MonitorUnits / 2.5, m.MuPerFractionGy, 6);
        Assert.False(string.IsNullOrEmpty(m.GlobalMaxLocationStructure));
    }

    [Fact]
    public async Task Restore_reapplies_objectives_and_reoptimizes()
    {
        var (tps, bridge) = Open();
        await PrepareAndOptimize(tps);
        var snap = await tps.SnapshotAsync("first");
        await tps.SetObjectivesAsync(new ObjectiveSet([new Objective("PTV_7000", ObjectiveKind.Lower, 70, 100, 50)]));

        var optimizesBefore = bridge.Requests.Count(r => r.Path.EndsWith("/optimize"));
        await tps.RestoreAsync(snap);

        Assert.False(tps.RestoreIsExact);
        Assert.Equal(optimizesBefore + 1, bridge.Requests.Count(r => r.Path.EndsWith("/optimize")));
        Assert.Equal(3, (await tps.GetObjectivesAsync()).Objectives.Count);
        Assert.True((await tps.GetPlanMetricsAsync()).DoseCalculated);
    }

    [Fact]
    public async Task Full_workflow_runs_through_the_bridge_adapter()
    {
        var (tps, bridge) = Open();
        var workflow = new PlanningWorkflow(HeuristicAgentSet.Create(ToolRegistry.CreateDefault()), TestData.Protocols(),
            new QaEngine(), new AutoApproveGate(), NullAuditSink.Instance, new WorkflowOptions(MaxOptimizations: 12));
        var result = await workflow.RunAsync(tps);

        Assert.True(result.Succeeded, result.Context.FailureReason);
        Assert.True(result.Context.SelectedIteration!.Score.HardConstraintsMet);
        Assert.DoesNotContain(FakeEclipseBridge.PatientId, JsonSerializer.Serialize(result.Context, RtJsonWeb));
        Assert.DoesNotContain(FakeEclipseBridge.PatientId, result.ReportMarkdown);
        Assert.Contains(bridge.Requests, r => r.Path.EndsWith("/calc-dose"));
    }

    private static readonly JsonSerializerOptions RtJsonWeb = new(JsonSerializerDefaults.Web);

    private static async Task PrepareAndOptimize(ITpsSession tps)
    {
        await tps.ApplyBeamSetupAsync(new BeamSetup(Technique.Vmat, 6, "PTV center", [new Arc(181, 179, true, 30, 0), new Arc(179, 181, false, 330, 0)]));
        await tps.SetObjectivesAsync(new ObjectiveSet([
            new Objective("PTV_7000", ObjectiveKind.Lower, 70, 100, 120),
            new Objective("PTV_7000", ObjectiveKind.Upper, 73.5, 0, 100),
            new Objective("RECTUM", ObjectiveKind.Upper, 60, 15, 80),
        ]));
        await tps.OptimizeAsync(new OptimizationOptions());
        await tps.CalculateDoseAsync();
    }
}

public class InstitutionalReportTests
{
    private static readonly Func<TimeSpan, CancellationToken, Task> NoDelay = (_, _) => Task.CompletedTask;

    private static EsapiServiceSettings Settings(int timeoutSec = 600) => EsapiServiceSettings.Parse($$"""
        { "systems": { "develop": { "baseUrl": "http://bridge.test:8080", "apiKey": "test-key", "allowWrites": true } },
          "reports": [ { "name": "Plan check (PCT)", "action": "PCT", "fields": { "siteId": "DEFAULT" } },
                       { "name": "DVH summary", "action": "DVHSummary", "fields": { "TemplateId": "Std" } } ],
          "reportTimeoutSec": {{timeoutSec}} }
        """);

    private static EsapiJob Job() => new()
    {
        System = "develop", PatientId = FakeEclipseBridge.PatientId, CourseId = "C1", PlanId = "AI_PROST1",
        DiseaseSite = "Prostate", Technique = "VMAT", TargetId = "PTV_7000", TotalDoseGy = 70, Fractions = 28,
        MachineId = "LINAC1", Isocenter = new IsocenterMm(0, 0, 0),
        ReportFields = new(StringComparer.OrdinalIgnoreCase) { ["pct"] = new() { ["siteId"] = "PROSTATE" } },
    };

    private static AiServiceReportProvider Provider(FakeEclipseBridge bridge, EsapiServiceSettings? settings = null)
    {
        settings ??= Settings();
        return new AiServiceReportProvider(MaiteClient.CreateHttpClient(settings.GetSystem("develop"), 60, bridge),
            settings, Job(), "RT-PSEUDO00001", NoDelay);
    }

    private static string TempDir() => Path.Combine(Path.GetTempPath(), "rtagents-rep-" + Guid.NewGuid().ToString("N")[..8]);

    [Fact]
    public async Task Reports_are_queued_polled_and_saved_with_errors_scrubbed()
    {
        var bridge = new FakeEclipseBridge { TooManyRequestsOnce = 1 };
        var dir = TempDir();
        try
        {
            var reports = await Provider(bridge).RunAsync(Path.Combine(dir, "reports"), "round1_", default);

            var submits = bridge.Requests.Where(r => r.Path == "/api/trigger/async").Select(r => r.Body!).ToList();
            Assert.Equal(3, submits.Count);                                       // one 429 retry, then PCT and DVHSummary
            Assert.Equal("PROSTATE", submits[1]["siteId"]!.ToString());           // job override beats settings default
            Assert.Equal(FakeEclipseBridge.PatientId, submits[1]["patientId"]!.ToString());
            Assert.Equal("AI_PROST1", submits[1]["planId"]!.ToString());
            Assert.Equal("Std", submits[2]["TemplateId"]!.ToString());

            var pct = reports[0];
            Assert.Equal(ExternalReportStatus.Completed, pct.Status);
            Assert.Equal(Path.Combine("reports", "round1_PCT.json"), pct.File);
            Assert.Contains("\"checks\"", await File.ReadAllTextAsync(Path.Combine(dir, pct.File!)));   // full report kept for reviewers

            var dvh = reports[1];
            Assert.Equal(ExternalReportStatus.Failed, dvh.Status);
            Assert.Null(dvh.File);
            Assert.DoesNotContain(FakeEclipseBridge.PatientId, dvh.Error);
            Assert.Contains("RT-PSEUDO00001", dvh.Error);
        }
        finally { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
    }

    [Fact]
    public async Task Lost_or_slow_jobs_are_reported_never_treated_as_passed()
    {
        var dir = TempDir();
        try
        {
            var lost = await Provider(new FakeEclipseBridge { LoseJobs = true }).RunAsync(dir, "", default);
            Assert.All(lost, r => Assert.Equal(ExternalReportStatus.Failed, r.Status));
            Assert.Contains("restarted", lost[0].Error);

            var slow = await Provider(new FakeEclipseBridge(), Settings(timeoutSec: -1)).RunAsync(dir, "", default);
            Assert.All(slow, r => Assert.Equal(ExternalReportStatus.TimedOut, r.Status));
        }
        finally { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
    }

    [Fact]
    public async Task Workflow_shows_reports_to_the_reviewer_but_never_to_the_agents()
    {
        var bridge = new FakeEclipseBridge();
        var settings = Settings();
        var http = MaiteClient.CreateHttpClient(settings.GetSystem("develop"), 60, bridge);
        var tps = new EsapiServiceTpsSession(new MaiteClient(http, FakeEclipseBridge.PatientId, "RT-PSEUDO00001"), settings, Job(), "job-TEST000001");
        var outDir = TempDir();
        var console = new StringWriter();
        try
        {
            var workflow = new PlanningWorkflow(HeuristicAgentSet.Create(ToolRegistry.CreateDefault()), TestData.Protocols(), new QaEngine(),
                new ConsoleReviewGate(new StringReader("y\ny\n"), console, outDir), NullAuditSink.Instance,
                new WorkflowOptions(MaxOptimizations: 12, OutputDirectory: outDir, Reports: Provider(bridge, settings)));
            var result = await workflow.RunAsync(tps);

            Assert.True(result.Succeeded, result.Context.FailureReason);
            Assert.Contains(WorkflowPhase.InstitutionalReports.ToString(), string.Join("\n", result.Context.PhaseLog));
            Assert.Contains("Institutional reports — review required", result.ReportMarkdown);
            Assert.Contains("reports/round1_PCT.json", result.ReportMarkdown);
            Assert.Contains("\"checks\"", console.ToString());                 // reviewer saw the PCT content at the gate

            // The PCT output contains the patient ID; it must not reach the blackboard (which agents read) or the report.
            Assert.DoesNotContain(FakeEclipseBridge.PatientId, await File.ReadAllTextAsync(Path.Combine(outDir, "context.json")));
            Assert.DoesNotContain(FakeEclipseBridge.PatientId, result.ReportMarkdown);
        }
        finally { if (Directory.Exists(outDir)) Directory.Delete(outDir, true); }
    }
}

public class MaiteFormatTests
{
    [Fact]
    public void Dvh_list_format_with_fraction_volumes_and_cgy_keys_parses()
    {
        var json = JsonNode.Parse("""
            {"status":"success","dvh":[{"structure":"PTV","points":[{"dose_cgy":0,"volume":1.0},{"dose_cgy":6900,"volume":1.0},{"dose_cgy":7100,"volume":0.5},{"dose_cgy":7300,"volume":0.0}]}]}
            """)!.AsObject();
        var c = MaiteFormats.ParseDvhCurves(json)["ptv"];        // case-insensitive lookup
        Assert.InRange(c.DoseAtVolumePercent(50), 70.9, 71.1);
        Assert.InRange(c.VolumePercentAtDose(69), 99, 100);
        Assert.InRange(c.MaxGy, 72.9, 73.0);
    }

    [Fact]
    public void Unrecognized_dvh_response_gives_a_clear_error() =>
        Assert.Contains("no curves", Assert.Throws<TpsException>(() =>
            MaiteFormats.ParseDvhCurves(JsonNode.Parse("""{"status":"success","metrics":{}}""")!.AsObject())).Message);

    [Fact]
    public void Objective_spec_uses_cgy_and_kind_names()
    {
        var spec = JsonSerializer.SerializeToNode(MaiteFormats.ToObjectiveSpec(new Objective("RECTUM", ObjectiveKind.Upper, 65, 13, 90)))!;
        Assert.Equal("upper", spec["type"]!.ToString());
        Assert.Equal(6500, spec["doseCGy"]!.GetValue<double>());
        Assert.Equal(13, spec["volume"]!.GetValue<double>());
    }

    [Fact]
    public void Mu_total_field_wins_over_beam_sum() =>
        Assert.Equal(612, MaiteFormats.ParseTotalMu(JsonNode.Parse("""{"total_mu":612,"beams":[{"mu":1}]}""")!.AsObject()));
}
