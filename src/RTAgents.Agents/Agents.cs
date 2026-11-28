using System.Reflection;
using RTAgents.Core;
using RTAgents.Core.Contracts;
using RTAgents.Llm;
using RTAgents.Tools;

namespace RTAgents.Agents;

/// <summary>An agent takes a brief (built by the orchestrator from the blackboard) and returns a typed result.</summary>
public interface IPlanningAgent<TOut>
{
    string Name { get; }
    Task<TOut> RunAsync(string brief, ToolContext ctx, CancellationToken ct = default);
}

/// <summary>The seven agents used by the workflow.</summary>
public sealed record AgentSet(
    IPlanningAgent<CaseSummary> Intake,
    IPlanningAgent<ProtocolSelection> Protocol,
    IPlanningAgent<SetupResult> StructurePrep,
    IPlanningAgent<SetupResult> BeamGeometry,
    IPlanningAgent<OptimizationResult> Optimizer,
    IPlanningAgent<Critique> Critic,
    IPlanningAgent<PlanReport> Reporter);

/// <summary>Generic LLM-backed agent: runs the tool loop and deserializes the structured final answer.</summary>
public sealed class LlmAgent<TOut>(AgentDefinition definition, IAgentRunner runner) : IPlanningAgent<TOut>
{
    public string Name => $"{definition.Name}[{definition.Model.Describe()}]";
    public AgentDefinition Definition => definition;

    public async Task<TOut> RunAsync(string brief, ToolContext ctx, CancellationToken ct = default)
    {
        var result = await runner.RunAsync(definition, brief, ctx with { Actor = Name }, ct);
        try { return RtJson.Deserialize<TOut>(result.FinalJson); }
        catch (Exception ex) { throw new AgentException(definition.Name, $"Final answer did not match schema: {ex.Message}"); }
    }
}

/// <summary>Agent definitions: prompt + tools + output schema. Prompts live in Prompts/*.md (embedded).
/// The model for each agent comes from a resolver (normally <see cref="LlmSettings.ResolveForAgent"/>).</summary>
public static class AgentCatalog
{
    public static IReadOnlyList<string> AgentNames { get; } =
        ["Intake", "Protocol", "StructurePrep", "BeamGeometry", "Optimization", "Critic", "Report"];

    public static AgentDefinition Intake(ModelProfile m) => Define("Intake", m, AgentSchemas.CaseSummary,
        ["get_case_summary", "lookup_tg263"]);

    public static AgentDefinition Protocol(ModelProfile m) => Define("Protocol", m, AgentSchemas.ProtocolSelection,
        ["get_case_summary", "list_protocols", "get_protocol"]);

    public static AgentDefinition StructurePrep(ModelProfile m) => Define("StructurePrep", m, AgentSchemas.SetupResult,
        ["get_case_summary", "get_objectives", "create_structure"]);

    public static AgentDefinition BeamGeometry(ModelProfile m) => Define("BeamGeometry", m, AgentSchemas.SetupResult,
        ["get_case_summary", "apply_beam_template"]);

    public static AgentDefinition Optimization(ModelProfile m) => Define("Optimization", m, AgentSchemas.OptimizationResult,
        ["get_case_summary", "get_objectives", "set_objectives", "run_optimization", "evaluate_goals",
         "get_dvh_metrics", "get_optimization_history", "revert_to_iteration"], maxTurns: 60);

    public static AgentDefinition Critic(ModelProfile m) => Define("Critic", m, AgentSchemas.Critique,
        ["evaluate_goals", "get_dvh_metrics", "get_optimization_history", "get_objectives"]);

    public static AgentDefinition Report(ModelProfile m) => Define("Report", m, AgentSchemas.PlanReport,
        ["get_optimization_history"]);

    /// <summary>Name for model selection (agentModels in ai-settings.json). Not a workflow agent.</summary>
    public const string PlanAssistantName = "PlanAssistant";

    /// <summary>
    /// "Ask about this plan": answers reviewers' questions from recorded job data. Read-only tools only — the chat can
    /// never change the plan (see PlanAssistant.md).
    /// </summary>
    public static AgentDefinition PlanAssistant(ModelProfile m) => Define(PlanAssistantName, m, AgentSchemas.PlanAnswer,
        ["get_case_summary", "get_objectives", "evaluate_goals", "get_dvh_metrics", "get_optimization_history",
         "get_iteration_details", "compare_iterations", "get_review_history", "get_activity_log", "get_protocol"], maxTurns: 20);

    /// <summary>All seven LLM agents; <paramref name="modelFor"/> maps agent name → model profile.</summary>
    public static AgentSet CreateLlmAgentSet(IAgentRunner runner, Func<string, ModelProfile> modelFor) => new(
        new LlmAgent<CaseSummary>(Intake(modelFor("Intake")), runner),
        new LlmAgent<ProtocolSelection>(Protocol(modelFor("Protocol")), runner),
        new LlmAgent<SetupResult>(StructurePrep(modelFor("StructurePrep")), runner),
        new LlmAgent<SetupResult>(BeamGeometry(modelFor("BeamGeometry")), runner),
        new LlmAgent<OptimizationResult>(Optimization(modelFor("Optimization")), runner),
        new LlmAgent<Critique>(Critic(modelFor("Critic")), runner),
        new LlmAgent<PlanReport>(Report(modelFor("Report")), runner));

    private static AgentDefinition Define(string name, ModelProfile m, string schema, string[] tools, int maxTurns = 30) =>
        new(name, LoadPrompt("_shared") + "\n\n" + LoadPrompt(name), tools, schema, m, maxTurns);

    public static string LoadPrompt(string name)
    {
        var asm = Assembly.GetExecutingAssembly();
        using var stream = asm.GetManifestResourceStream($"Prompts.{name}.md")
                           ?? throw new InvalidOperationException($"Missing embedded prompt '{name}'.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd().Trim();
    }
}
