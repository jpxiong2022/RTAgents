using RTAgents.Tools;

namespace RTAgents.Llm;

/// <summary>Static configuration of one agent. <see cref="Model"/> decides which provider runs it.</summary>
public sealed record AgentDefinition(
    string Name,
    string SystemPrompt,
    IReadOnlyList<string> ToolNames,
    string OutputSchemaJson,
    ModelProfile Model,
    int MaxTurns = 40,
    int MaxTokens = 16000)
{
    public int EffectiveMaxTokens => Model.MaxOutputTokens ?? MaxTokens;
}

public sealed record AgentRunResult(
    string FinalJson,
    int Turns,
    int ToolCalls,
    long InputTokens,
    long OutputTokens,
    long CacheReadTokens);

/// <summary>
/// Runs one agent's tool loop until it returns a final answer conforming to
/// <see cref="AgentDefinition.OutputSchemaJson"/>. One implementation per provider family.
/// </summary>
public interface IAgentRunner
{
    Task<AgentRunResult> RunAsync(AgentDefinition agent, string userInput, ToolContext ctx, CancellationToken ct = default);
}

public class AgentException(string agent, string message) : Exception($"[{agent}] {message}")
{
    public string Agent { get; } = agent;
}
