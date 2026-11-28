using System.Text.Json;
using OpenAI.Chat;
using RTAgents.Core.Audit;
using RTAgents.Tools;

namespace RTAgents.Llm.Providers;

/// <summary>
/// Agent loop on the OpenAI Chat Completions API (official OpenAI .NET SDK). Serves Azure OpenAI, OpenAI, and
/// OpenAI-compatible endpoints; the caller supplies a <see cref="ChatClient"/> per model/deployment.
///  - strict function tools (same JSON schemas as the Claude runner)
///  - strict json_schema response format for the final answer
///  - every tool call in a turn executed and answered with a tool message
///  - reasoning effort sent only when the profile sets Effort (reasoning models only)
/// Note: models without function calling (e.g. o1-preview, o1-mini) cannot run RTAgents agents.
/// </summary>
public sealed class OpenAiAgentRunner(Func<ModelProfile, ChatClient> chatClientFactory, ToolRegistry registry, IAuditSink audit)
    : IAgentRunner
{
    public async Task<AgentRunResult> RunAsync(AgentDefinition agent, string userInput, ToolContext ctx, CancellationToken ct = default)
    {
        var chat = chatClientFactory(agent.Model);
        var tools = registry.Subset(agent.ToolNames);

        var options = new ChatCompletionOptions
        {
            MaxOutputTokenCount = agent.EffectiveMaxTokens,
            ResponseFormat = ChatResponseFormat.CreateJsonSchemaFormat(
                jsonSchemaFormatName: $"{agent.Name}_result",
                jsonSchema: BinaryData.FromString(agent.OutputSchemaJson),
                jsonSchemaIsStrict: true),
        };
        foreach (var t in tools) options.Tools.Add(ToChatTool(t));
        if (agent.Model.Effort is { } effort) options.ReasoningEffortLevel = ParseReasoningEffort(effort);

        List<ChatMessage> messages = [new SystemChatMessage(agent.SystemPrompt), new UserChatMessage(userInput)];
        int toolCalls = 0;
        long inTok = 0, outTok = 0, cached = 0;

        for (int turn = 1; turn <= agent.MaxTurns; turn++)
        {
            ct.ThrowIfCancellationRequested();
            ChatCompletion completion = (await chat.CompleteChatAsync(messages, options, ct)).Value;

            inTok += completion.Usage?.InputTokenCount ?? 0;
            outTok += completion.Usage?.OutputTokenCount ?? 0;
            cached += completion.Usage?.InputTokenDetails?.CachedTokenCount ?? 0;
            await audit.LogAsync(ctx.Tps.JobId, "llm.response", agent.Name, new
            {
                turn, provider = agent.Model.Provider.ToString(), model = completion.Model,
                finishReason = completion.FinishReason.ToString(),
                usage = new { input = completion.Usage?.InputTokenCount, output = completion.Usage?.OutputTokenCount },
            }, ct);

            switch (completion.FinishReason)
            {
                case ChatFinishReason.ToolCalls:
                    messages.Add(new AssistantChatMessage(completion));
                    foreach (var call in completion.ToolCalls)
                    {
                        toolCalls++;
                        var outcome = await InvokeToolAsync(tools, call, ctx, ct);
                        await audit.LogAsync(ctx.Tps.JobId, "tool.call", agent.Name, new
                        {
                            tool = call.FunctionName, input = call.FunctionArguments.ToString(), outcome.IsError,
                            output = outcome.Json.Length <= 4000 ? outcome.Json : outcome.Json[..4000] + "…",
                        }, ct);
                        // Chat Completions has no is_error flag; the {"error": ...} payload tells the model.
                        messages.Add(new ToolChatMessage(call.Id, outcome.Json));
                    }
                    continue;

                case ChatFinishReason.Stop:
                    if (completion.Refusal is { Length: > 0 } refusal)
                        throw new AgentException(agent.Name, $"Model refused: {refusal}");
                    var text = string.Concat(completion.Content.Where(p => p.Kind == ChatMessageContentPartKind.Text).Select(p => p.Text));
                    if (string.IsNullOrWhiteSpace(text)) throw new AgentException(agent.Name, "Agent ended without a final answer.");
                    return new AgentRunResult(text.Trim(), turn, toolCalls, inTok, outTok, cached);

                case ChatFinishReason.Length:
                    throw new AgentException(agent.Name, "Response hit the output token limit; raise MaxOutputTokens.");

                case ChatFinishReason.ContentFilter:
                    throw new AgentException(agent.Name, "Response blocked by the provider's content filter.");

                default:
                    throw new AgentException(agent.Name, $"Unexpected finish reason {completion.FinishReason}.");
            }
        }

        throw new AgentException(agent.Name, $"Exceeded {agent.MaxTurns} turns.");
    }

    private static async Task<ToolOutcome> InvokeToolAsync(IReadOnlyList<IAgentTool> tools, ChatToolCall call, ToolContext ctx, CancellationToken ct)
    {
        var tool = tools.FirstOrDefault(t => t.Name == call.FunctionName);
        if (tool is null) return new ToolOutcome($$"""{"error":"Tool '{{call.FunctionName}}' is not available to this agent."}""", true);
        JsonElement input;
        try { input = JsonDocument.Parse(call.FunctionArguments.ToString()).RootElement.Clone(); }
        catch (JsonException ex) { return new ToolOutcome(JsonSerializer.Serialize(new { error = $"Arguments were not valid JSON: {ex.Message}" }), true); }
        return await tool.InvokeAsync(input, ctx, ct);
    }

    /// <summary>Maps an RTAgents tool to an OpenAI strict function tool.</summary>
    public static ChatTool ToChatTool(IAgentTool tool) => ChatTool.CreateFunctionTool(
        functionName: tool.Name,
        functionDescription: tool.Description,
        functionParameters: BinaryData.FromString(tool.InputSchema.GetRawText()),
        functionSchemaIsStrict: true);

    private static ChatReasoningEffortLevel ParseReasoningEffort(string effort) => effort.ToLowerInvariant() switch
    {
        "low" => ChatReasoningEffortLevel.Low,
        "medium" => ChatReasoningEffortLevel.Medium,
        _ => ChatReasoningEffortLevel.High,
    };
}
