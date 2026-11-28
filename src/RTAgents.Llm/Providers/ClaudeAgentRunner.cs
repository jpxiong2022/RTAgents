using System.Text.Json;
using Anthropic;
using Anthropic.Models.Beta;
using Anthropic.Models.Beta.Messages;
using RTAgents.Core.Audit;
using RTAgents.Tools;

namespace RTAgents.Llm.Providers;

/// <summary>
/// Self-hosted agent loop on the Claude Messages API (beta endpoint, for server-side refusal fallbacks).
///  - adaptive thinking (always on for Opus 5.5), depth via effort
///  - strict tool schemas; structured output for the final answer
///  - all tool_use blocks in a turn executed, all results returned in ONE user message
///  - stable system prompt + tool list first, so the prefix is prompt-cacheable
///  - every call and tool invocation audited
/// </summary>
public sealed class ClaudeAgentRunner(AnthropicClient client, ToolRegistry registry, IAuditSink audit) : IAgentRunner
{
    public async Task<AgentRunResult> RunAsync(AgentDefinition agent, string userInput, ToolContext ctx, CancellationToken ct = default)
    {
        var tools = registry.Subset(agent.ToolNames);
        var toolDefs = tools.Select(ToBetaTool).ToList();
        List<BetaMessageParam> messages = [new BetaUserMessageParam { Content = userInput }];
        int toolCalls = 0;
        long inTok = 0, outTok = 0, cacheRead = 0;

        for (int turn = 1; turn <= agent.MaxTurns; turn++)
        {
            ct.ThrowIfCancellationRequested();
            var request = new MessageCreateParams
            {
                Model = agent.Model.Model,
                MaxTokens = agent.EffectiveMaxTokens,
                Betas = [AnthropicBeta.ServerSideFallback2026_07_01],
                Fallbacks = new Default(),
                System = new List<BetaTextBlockParam>
                {
                    new() { Text = agent.SystemPrompt, CacheControl = new BetaCacheControlEphemeral() },
                },
                OutputConfig = new BetaOutputConfig
                {
                    Effort = ParseEffort(agent.Model.Effort),
                    Format = new BetaJsonOutputFormat { Schema = SchemaDictionary(agent.OutputSchemaJson) },
                },
                Tools = toolDefs.Count == 0 ? null : toolDefs.Select(t => (BetaToolUnion)t).ToList(),
                Messages = messages,
            };

            BetaMessage response = await client.Beta.Messages.Create(request, ct);
            inTok += response.Usage.InputTokens;
            outTok += response.Usage.OutputTokens;
            cacheRead += response.Usage.CacheReadInputTokens ?? 0;
            await audit.LogAsync(ctx.Tps.JobId, "llm.response", agent.Name, new
            {
                turn, model = response.Model, stopReason = response.StopReason?.ToString(),
                usage = new { response.Usage.InputTokens, response.Usage.OutputTokens, response.Usage.CacheReadInputTokens },
            }, ct);

            var stop = (response.StopReason?.ToString() ?? "").Replace("_", "").ToLowerInvariant();
            if (stop.Contains("refusal"))
                throw new AgentException(agent.Name, "Model declined the request (refusal).");
            if (stop.Contains("maxtokens"))
                throw new AgentException(agent.Name, "Response hit max_tokens; increase MaxTokens or shorten the task.");

            List<BetaContentBlockParam> assistantContent = [];
            List<BetaContentBlockParam> toolResults = [];
            string finalText = "";

            foreach (BetaContentBlock block in response.Content)
            {
                if (block.TryPickText(out BetaTextBlock? text))
                {
                    assistantContent.Add(new BetaTextBlockParam { Text = text.Text });
                    finalText += text.Text;
                }
                else if (block.TryPickThinking(out BetaThinkingBlock? thinking))
                {
                    assistantContent.Add(new BetaThinkingBlockParam { Thinking = thinking.Thinking, Signature = thinking.Signature });
                }
                else if (block.TryPickRedactedThinking(out BetaRedactedThinkingBlock? redacted))
                {
                    assistantContent.Add(new BetaRedactedThinkingBlockParam { Data = redacted.Data });
                }
                else if (block.TryPickToolUse(out BetaToolUseBlock? toolUse))
                {
                    assistantContent.Add(new BetaToolUseBlockParam { ID = toolUse.ID, Name = toolUse.Name, Input = toolUse.Input });
                    toolCalls++;
                    var outcome = await InvokeToolAsync(tools, toolUse, ctx, ct);
                    await audit.LogAsync(ctx.Tps.JobId, "tool.call", agent.Name,
                        new { tool = toolUse.Name, input = toolUse.Input, outcome.IsError, output = Truncate(outcome.Json, 4000) }, ct);
                    toolResults.Add(new BetaToolResultBlockParam { ToolUseID = toolUse.ID, Content = outcome.Json, IsError = outcome.IsError });
                }
            }

            messages.Add(new BetaAssistantMessageParam { Content = assistantContent });

            if (toolResults.Count == 0)
            {
                if (string.IsNullOrWhiteSpace(finalText))
                    throw new AgentException(agent.Name, "Agent ended without a final answer.");
                return new AgentRunResult(finalText.Trim(), turn, toolCalls, inTok, outTok, cacheRead);
            }

            messages.Add(new BetaUserMessageParam { Content = toolResults });
        }

        throw new AgentException(agent.Name, $"Exceeded {agent.MaxTurns} turns.");
    }

    private static async Task<ToolOutcome> InvokeToolAsync(IReadOnlyList<IAgentTool> tools, BetaToolUseBlock toolUse, ToolContext ctx, CancellationToken ct)
    {
        var tool = tools.FirstOrDefault(t => t.Name == toolUse.Name);
        if (tool is null) return new ToolOutcome($$"""{"error":"Tool '{{toolUse.Name}}' is not available to this agent."}""", true);
        var input = JsonSerializer.SerializeToElement(toolUse.Input);
        return await tool.InvokeAsync(input, ctx with { }, ct);
    }

    /// <summary>Maps an RTAgents tool to the SDK tool definition (strict schema).</summary>
    public static BetaTool ToBetaTool(IAgentTool tool) => new()
    {
        Name = tool.Name,
        Description = tool.Description,
        Strict = true,
        // Pass the whole schema through (incl. top-level additionalProperties:false, required for strict mode);
        // the typed Properties/Required initializer would drop unknown keys.
        InputSchema = InputSchema.FromRawUnchecked(
            tool.InputSchema.EnumerateObject().ToDictionary(x => x.Name, x => x.Value.Clone())),
    };

    private static Dictionary<string, JsonElement> SchemaDictionary(string schemaJson) =>
        JsonDocument.Parse(schemaJson).RootElement.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.Clone());

    private static Effort ParseEffort(string? effort) => (effort ?? "high").ToLowerInvariant() switch
    {
        "low" => Effort.Low,
        "medium" => Effort.Medium,
        "max" => Effort.Max,
        _ => Effort.High,
    };

    private static string Truncate(string s, int max) => s.Length <= max ? s : s[..max] + "…";
}
