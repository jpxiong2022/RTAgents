using System.Text.Json;
using RTAgents.Core;
using RTAgents.Core.Audit;
using RTAgents.Core.Contracts;
using RTAgents.Core.Domain;
using RTAgents.Core.Protocols;
using RTAgents.Llm;
using RTAgents.Llm.Providers;
using RTAgents.Tools;
using RTAgents.Tps.Abstractions;
using RTAgents.Tps.Simulator;

namespace RTAgents.Tests;

public class SimulatorTests
{
    private const string Ptv = "PTV_7000";
    private static readonly BeamSetup TwoArcs = BeamTemplates.All["vmat_2arc"];

    private static async Task<SimulatorTpsSession> Optimized(params Objective[] objectives)
    {
        var tps = new SimulatorTpsSession(SimulatedCase.Prostate("t", 42));
        await tps.ApplyBeamSetupAsync(TwoArcs);
        await tps.SetObjectivesAsync(new ObjectiveSet(objectives));
        await tps.OptimizeAsync(new OptimizationOptions());
        await tps.CalculateDoseAsync();
        return tps;
    }

    private static readonly Objective Cover = new(Ptv, ObjectiveKind.Lower, 70, 100, 120);

    [Fact]
    public async Task Stronger_oar_objective_lowers_oar_dose()
    {
        var weak = await Optimized(Cover, new("RECTUM", ObjectiveKind.Upper, 50, 30, 30));
        var strong = await Optimized(Cover, new("RECTUM", ObjectiveKind.Upper, 50, 30, 200));

        var vWeak = (await weak.GetDvhAsync("RECTUM")).VolumePercentAtDose(50);
        var vStrong = (await strong.GetDvhAsync("RECTUM")).VolumePercentAtDose(50);
        Assert.True(vStrong < vWeak, $"{vStrong} should be < {vWeak}");
    }

    [Fact]
    public async Task Oar_objective_on_full_oar_costs_coverage_but_helper_does_not()
    {
        var direct = await Optimized(Cover, new("RECTUM", ObjectiveKind.Upper, 40, 5, 400));

        var helperTps = new SimulatorTpsSession(SimulatedCase.Prostate("t", 42));
        await helperTps.CreateStructureAsync(new StructureOperation(StructureOperationKind.Subtract, "zRectum_OPT", "RECTUM", Ptv));
        await helperTps.ApplyBeamSetupAsync(TwoArcs);
        await helperTps.SetObjectivesAsync(new ObjectiveSet([Cover, new("zRectum_OPT", ObjectiveKind.Upper, 40, 5, 400)]));
        await helperTps.OptimizeAsync(new OptimizationOptions());
        await helperTps.CalculateDoseAsync();

        var d95Direct = (await direct.GetDvhAsync(Ptv)).DoseAtVolumePercent(95);
        var d95Helper = (await helperTps.GetDvhAsync(Ptv)).DoseAtVolumePercent(95);
        Assert.True(d95Helper > d95Direct + 0.5, $"helper D95 {d95Helper} vs direct {d95Direct}");
    }

    [Fact]
    public async Task Is_deterministic_for_same_seed_and_objectives()
    {
        var a = await Optimized(Cover);
        var b = await Optimized(Cover);
        Assert.Equal((await a.GetDvhAsync(Ptv)).MeanGy, (await b.GetDvhAsync(Ptv)).MeanGy);
    }

    [Fact]
    public async Task Snapshot_restore_round_trips_dose()
    {
        var tps = await Optimized(Cover);
        var before = (await tps.GetDvhAsync("RECTUM")).MeanGy;
        var snap = await tps.SnapshotAsync("a");
        await tps.SetObjectivesAsync(new ObjectiveSet([Cover, new("RECTUM", ObjectiveKind.Upper, 30, 0, 500)]));
        await tps.OptimizeAsync(new OptimizationOptions());
        await tps.CalculateDoseAsync();
        Assert.NotEqual(before, (await tps.GetDvhAsync("RECTUM")).MeanGy);

        await tps.RestoreAsync(snap);
        Assert.Equal(before, (await tps.GetDvhAsync("RECTUM")).MeanGy);
    }

    [Fact]
    public async Task Refuses_to_optimize_without_beams_or_target_objective()
    {
        var tps = new SimulatorTpsSession(SimulatedCase.Prostate("t"));
        await tps.SetObjectivesAsync(new ObjectiveSet([Cover]));
        await Assert.ThrowsAsync<TpsException>(() => tps.OptimizeAsync(new OptimizationOptions()));

        await tps.ApplyBeamSetupAsync(TwoArcs);
        await tps.SetObjectivesAsync(new ObjectiveSet([new("RECTUM", ObjectiveKind.Upper, 50, 20, 100)]));
        await Assert.ThrowsAsync<TpsException>(() => tps.OptimizeAsync(new OptimizationOptions()));
    }
}

public class ToolTests
{
    internal static (ToolContext Ctx, ToolRegistry Registry) Setup(int maxOptimizations = 3)
    {
        var tps = new SimulatorTpsSession(SimulatedCase.Prostate("t"));
        var protocols = TestData.Protocols();
        var info = SimulatedCase.Prostate("t").Info;
        var summary = new CaseSummary(
        [
            new("PTV_7000", "PTV", StructureRole.Target, 1), new("RECTUM", "Rectum", StructureRole.Organ, 1),
            new("bladder", "Bladder", StructureRole.Organ, 1), new("FemHead_Lt", "Femur_Head_L", StructureRole.Organ, 1),
            new("FemHead_Rt", "Femur_Head_R", StructureRole.Organ, 1), new("Penile_Bulb", "PenileBulb", StructureRole.Organ, 1),
        ], [], true);
        var (spec, _) = PlanningSpecBuilder.Build(protocols.All.First(), info, summary);
        var planning = new PlanningContext { Case = info, Spec = spec };
        return (new ToolContext(tps, planning, protocols, new ToolBudget(maxOptimizations), NullAuditSink.Instance, "test"),
            ToolRegistry.CreateDefault());
    }

    private static Task<ToolOutcome> Call(ToolRegistry r, ToolContext ctx, string tool, object input) =>
        r.Get(tool).InvokeAsync(JsonSerializer.SerializeToElement(input, RtJson.Compact), ctx, CancellationToken.None);

    [Fact]
    public async Task Set_objectives_rejects_plan_without_target_coverage_objective()
    {
        var (ctx, r) = Setup();
        var outcome = await Call(r, ctx, "set_objectives", new
        {
            objectives = new[] { new { structureId = "RECTUM", kind = "Upper", doseGy = 50.0, volumePercent = 20.0, priority = 100.0 } },
            rationale = "test",
        });
        Assert.True(outcome.IsError);
        Assert.Contains("lower objective", outcome.Json);
    }

    [Fact]
    public async Task Create_structure_enforces_helper_prefix()
    {
        var (ctx, r) = Setup();
        var outcome = await Call(r, ctx, "create_structure", new
        {
            kind = "Subtract", newId = "Rectum_OPT", sourceId = "RECTUM", otherId = "PTV_7000",
            marginMm = (double?)null, innerMm = (double?)null, outerMm = (double?)null, rationale = "x",
        });
        Assert.True(outcome.IsError);
    }

    [Fact]
    public async Task Run_optimization_records_iterations_and_enforces_budget()
    {
        var (ctx, r) = Setup(maxOptimizations: 2);
        await Call(r, ctx, "apply_beam_template", new { templateId = "vmat_2arc", rationale = "x" });
        await Call(r, ctx, "set_objectives", new
        {
            objectives = new[] { new { structureId = "PTV_7000", kind = "Lower", doseGy = 70.0, volumePercent = 100.0, priority = 120.0 } },
            rationale = "x",
        });

        Assert.False((await Call(r, ctx, "run_optimization", new { label = "a" })).IsError);
        Assert.False((await Call(r, ctx, "run_optimization", new { label = "b" })).IsError);
        var third = await Call(r, ctx, "run_optimization", new { label = "c" });

        Assert.True(third.IsError);
        Assert.Contains("budget", third.Json);
        Assert.Equal(2, ctx.Planning.Iterations.Count);
        Assert.All(ctx.Planning.Iterations, i => Assert.Equal(ctx.Planning.Spec!.Goals.Count, i.Evaluations.Count));
    }

    [Fact]
    public void Tool_schemas_are_strict_compatible()
    {
        foreach (var tool in ToolRegistry.CreateDefault().All)
            SchemaAssert.StrictObject(tool.InputSchema, tool.Name);
    }

    [Fact]
    public void Sdk_tool_definition_keeps_name_properties_and_strict()
    {
        var tool = ToolRegistry.CreateDefault().Get("set_objectives");
        var beta = ClaudeAgentRunner.ToBetaTool(tool);
        Assert.Equal("set_objectives", beta.Name);
        Assert.True(beta.Strict);
        Assert.Contains("objectives", beta.InputSchema.Properties!.Keys);
        Assert.Contains("rationale", beta.InputSchema.Required!);
    }
}

internal static class SchemaAssert
{
    /// <summary>Strict tool / structured-output rules: every object lists all properties as required, additionalProperties false.</summary>
    public static void StrictObject(JsonElement schema, string path)
    {
        if (schema.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.String && type.GetString() == "object")
        {
            Assert.True(schema.TryGetProperty("additionalProperties", out var ap) && ap.ValueKind == JsonValueKind.False,
                $"{path}: additionalProperties must be false");
            var props = schema.GetProperty("properties").EnumerateObject().Select(p => p.Name).ToHashSet();
            var required = schema.GetProperty("required").EnumerateArray().Select(e => e.GetString()!).ToHashSet();
            Assert.True(props.SetEquals(required), $"{path}: required [{string.Join(",", required)}] != properties [{string.Join(",", props)}]");
            foreach (var p in schema.GetProperty("properties").EnumerateObject())
                StrictObject(p.Value, $"{path}.{p.Name}");
        }
        if (schema.TryGetProperty("items", out var items)) StrictObject(items, path + "[]");
    }
}

internal static class TestData
{
    public static ProtocolLibrary Protocols() =>
        ProtocolLibrary.LoadFromDirectory(Path.Combine(AppContext.BaseDirectory, "protocols"));
}

public class WireFormatTests
{
    [Fact]
    public void Every_tool_serializes_as_a_strict_schema_on_the_wire()
    {
        foreach (var tool in ToolRegistry.CreateDefault().All)
        {
            using var doc = JsonDocument.Parse(JsonSerializer.Serialize(ClaudeAgentRunner.ToBetaTool(tool)));
            var root = doc.RootElement;
            Assert.True(root.GetProperty("strict").GetBoolean(), tool.Name);
            SchemaAssert.StrictObject(root.GetProperty("input_schema"), tool.Name + "(wire)");
        }
    }
}
