using System.Text.Json;
using RTAgents.Agents;
using RTAgents.Agents.Heuristic;
using RTAgents.Core;
using RTAgents.Core.Audit;
using RTAgents.Core.Contracts;
using RTAgents.Llm;
using RTAgents.Orchestration;
using RTAgents.QA;
using RTAgents.Tools;
using RTAgents.Tps.Simulator;

namespace RTAgents.Tests;

public class AgentDefinitionTests
{
    public static TheoryData<string> Schemas => new()
    {
        AgentSchemas.CaseSummary, AgentSchemas.ProtocolSelection, AgentSchemas.SetupResult,
        AgentSchemas.OptimizationResult, AgentSchemas.Critique, AgentSchemas.PlanReport,
    };

    [Theory]
    [MemberData(nameof(Schemas))]
    public void Output_schemas_are_strict(string schema) =>
        SchemaAssert.StrictObject(JsonDocument.Parse(schema).RootElement, "output");

    [Fact]
    public void Every_agent_has_a_prompt_and_only_known_tools()
    {
        var registry = ToolRegistry.CreateDefault();
        var o = new ModelProfile(LlmProvider.Anthropic, "claude-opus-5-5", "high");
        foreach (var def in new[]
                 {
                     AgentCatalog.Intake(o), AgentCatalog.Protocol(o), AgentCatalog.StructurePrep(o), AgentCatalog.BeamGeometry(o),
                     AgentCatalog.Optimization(o), AgentCatalog.Critic(o), AgentCatalog.Report(o),
                 })
        {
            Assert.Contains("RTAgents", def.SystemPrompt);           // shared preamble
            Assert.Contains("# Role", def.SystemPrompt);             // agent-specific prompt
            Assert.All(def.ToolNames, n => registry.Get(n));
        }
    }

    [Fact]
    public void Critic_cannot_mutate_the_plan()
    {
        var registry = ToolRegistry.CreateDefault();
        var critic = AgentCatalog.Critic(new ModelProfile(LlmProvider.AzureOpenAI, "gpt-4o"));
        Assert.All(registry.Subset(critic.ToolNames), t => Assert.False(t.Mutating, t.Name));
    }

    [Fact]
    public void Agent_contracts_round_trip_through_their_schemas_shape()
    {
        var json = """{"verdict":"Revise","summary":"s","suggestions":[{"structureId":"RECTUM","suggestion":"x","expectedImpact":"y"}]}""";
        var c = RtJson.Deserialize<Critique>(json);
        Assert.Equal(CritiqueVerdict.Revise, c.Verdict);
        Assert.Single(c.Suggestions);
    }
}

public class WorkflowTests
{
    private static PlanningWorkflow Create(IHumanReviewGate gate, string? outDir = null) =>
        new(HeuristicAgentSet.Create(ToolRegistry.CreateDefault()), TestData.Protocols(), new QaEngine(), gate,
            NullAuditSink.Instance, new WorkflowOptions(MaxOptimizations: 12, OutputDirectory: outDir));

    [Fact]
    public async Task Offline_workflow_produces_a_plan_meeting_hard_constraints()
    {
        var outDir = Path.Combine(Path.GetTempPath(), "rtagents-test-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            await using var tps = new SimulatorTpsSession(SimulatedCase.Prostate("job-test"));
            var result = await Create(new AutoApproveGate(), outDir).RunAsync(tps);

            Assert.True(result.Succeeded, result.Context.FailureReason);
            Assert.Equal(WorkflowPhase.Completed, result.Context.Phase);
            Assert.True(result.Context.BestIteration!.Score.HardConstraintsMet);
            Assert.DoesNotContain(result.Context.QaFindings, f => !f.Passed && f.Severity == "error");
            Assert.Contains("DRAFT — not approved for treatment", result.ReportMarkdown);

            var reloaded = await PlanningContext.LoadAsync(Path.Combine(outDir, "context.json"));
            Assert.Equal(result.Context.Iterations.Count, reloaded.Iterations.Count);
            Assert.Equal(WorkflowPhase.Completed, reloaded.Phase);
            Assert.True(File.Exists(Path.Combine(outDir, "report.md")));
        }
        finally { if (Directory.Exists(outDir)) Directory.Delete(outDir, true); }
    }

    private sealed class RequestChangesOnceGate : IHumanReviewGate
    {
        public int PlanReviews { get; private set; }
        public Task<ReviewDecision> ReviewSpecAsync(PlanningContext ctx, CancellationToken ct) => Task.FromResult(ReviewDecision.Approve());
        public Task<ReviewDecision> ReviewPlanAsync(PlanningContext ctx, string report, CancellationToken ct) =>
            Task.FromResult(++PlanReviews == 1 ? ReviewDecision.RequestChanges("spare rectum more") : ReviewDecision.Approve());
    }

    [Fact]
    public async Task Reviewer_change_request_triggers_another_optimization_round()
    {
        var gate = new RequestChangesOnceGate();
        await using var tps = new SimulatorTpsSession(SimulatedCase.Prostate("job-test"));
        var result = await Create(gate).RunAsync(tps);

        Assert.True(result.Succeeded, result.Context.FailureReason);
        Assert.Equal(2, gate.PlanReviews);
        Assert.Contains("spare rectum more", result.Context.HumanComments);
        Assert.True(result.Context.OptimizationResults.Count >= 2);
    }

    private sealed class RejectSpecGate : IHumanReviewGate
    {
        public Task<ReviewDecision> ReviewSpecAsync(PlanningContext ctx, CancellationToken ct) => Task.FromResult(ReviewDecision.RequestChanges("wrong protocol"));
        public Task<ReviewDecision> ReviewPlanAsync(PlanningContext ctx, string report, CancellationToken ct) => throw new InvalidOperationException();
    }

    [Fact]
    public async Task Rejected_spec_stops_before_touching_the_plan()
    {
        await using var tps = new SimulatorTpsSession(SimulatedCase.Prostate("job-test"));
        var result = await Create(new RejectSpecGate()).RunAsync(tps);

        Assert.False(result.Succeeded);
        Assert.Equal(WorkflowPhase.Failed, result.Context.Phase);
        Assert.Empty(result.Context.Iterations);
        Assert.Empty(await tps.GetObjectivesAsync() is { } o ? o.Objectives : []);
    }
}
