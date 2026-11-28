using System.Text.Json;
using RTAgents.Core;
using RTAgents.Core.Audit;
using RTAgents.Core.Contracts;
using RTAgents.Core.Protocols;
using RTAgents.Tps.Abstractions;

namespace RTAgents.Tools;

/// <summary>Per-job limits enforced by tools, independent of what the LLM asks for.</summary>
public sealed class ToolBudget(int maxOptimizations)
{
    public int MaxOptimizations { get; } = maxOptimizations;
    public int OptimizationsUsed { get; private set; }
    public int Remaining => MaxOptimizations - OptimizationsUsed;

    public void ConsumeOptimization()
    {
        if (OptimizationsUsed >= MaxOptimizations)
            throw new ToolValidationException($"Optimization budget exhausted ({MaxOptimizations} runs). Finish with the best iteration.");
        OptimizationsUsed++;
    }
}

/// <summary>Everything a tool may touch. Created by the orchestrator for each agent invocation.</summary>
public sealed record ToolContext(
    ITpsSession Tps,
    PlanningContext Planning,
    ProtocolLibrary Protocols,
    ToolBudget Budget,
    IAuditSink Audit,
    string Actor);

/// <summary>Thrown for input the model can fix; returned to the model as an is_error tool result.</summary>
public sealed class ToolValidationException(string message) : Exception(message);

public sealed record ToolOutcome(string Json, bool IsError);

public interface IAgentTool
{
    string Name { get; }
    string Description { get; }
    /// <summary>JSON Schema (object) for the input. Strict-mode compatible: every property listed in required, no extras.</summary>
    JsonElement InputSchema { get; }
    bool Mutating { get; }
    Task<ToolOutcome> InvokeAsync(JsonElement input, ToolContext ctx, CancellationToken ct);
}

/// <summary>Typed base class: deserializes input, runs, serializes output, converts known errors to tool errors.</summary>
public abstract class AgentTool<TInput> : IAgentTool
{
    private JsonElement? _schema;

    public abstract string Name { get; }
    public abstract string Description { get; }
    public virtual bool Mutating => false;
    protected abstract string SchemaJson { get; }

    public JsonElement InputSchema => _schema ??= JsonDocument.Parse(SchemaJson).RootElement.Clone();

    protected abstract Task<object> ExecuteAsync(TInput input, ToolContext ctx, CancellationToken ct);

    public async Task<ToolOutcome> InvokeAsync(JsonElement input, ToolContext ctx, CancellationToken ct)
    {
        try
        {
            var typed = input.Deserialize<TInput>(RtJson.Compact)
                        ?? throw new ToolValidationException("Input was null.");
            var result = await ExecuteAsync(typed, ctx, ct);
            var json = RtJson.Serialize(result);
            if (Mutating)
                await ctx.Audit.LogAsync(ctx.Tps.JobId, "tps.mutation", ctx.Actor, new { tool = Name, input, result }, ct);
            return new ToolOutcome(json, false);
        }
        catch (Exception ex) when (ex is ToolValidationException or TpsException or JsonException or KeyNotFoundException or FormatException)
        {
            return new ToolOutcome(RtJson.Serialize(new { error = ex.Message }), true);
        }
    }
}

/// <summary>Tools with no input.</summary>
public sealed record NoInput;

public sealed class ToolRegistry
{
    private readonly Dictionary<string, IAgentTool> _tools = new(StringComparer.Ordinal);

    public ToolRegistry(IEnumerable<IAgentTool> tools)
    {
        foreach (var t in tools) _tools.Add(t.Name, t);
    }

    public IReadOnlyCollection<IAgentTool> All => _tools.Values;

    public IAgentTool Get(string name) =>
        _tools.TryGetValue(name, out var t) ? t : throw new KeyNotFoundException($"Unknown tool '{name}'.");

    public IReadOnlyList<IAgentTool> Subset(IEnumerable<string> names) => names.Select(Get).ToList();

    public static ToolRegistry CreateDefault() => new(
    [
        new GetCaseSummaryTool(),
        new LookupTg263Tool(),
        new ListProtocolsTool(),
        new GetProtocolTool(),
        new CreateStructureTool(),
        new ApplyBeamTemplateTool(),
        new GetObjectivesTool(),
        new SetObjectivesTool(),
        new RunOptimizationTool(),
        new EvaluateGoalsTool(),
        new GetDvhMetricsTool(),
        new GetOptimizationHistoryTool(),
        new RevertToIterationTool(),
        new GetIterationDetailsTool(),
        new CompareIterationsTool(),
    ]);

    /// <summary>This registry plus extra tools (e.g. per-request tools that hold data the server loaded).</summary>
    public ToolRegistry With(params IAgentTool[] extra) => new(_tools.Values.Concat(extra));
}
