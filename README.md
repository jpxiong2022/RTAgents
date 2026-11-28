# RTAgents

A multi-agent LLM system that drafts radiation therapy treatment plans for human review, written in C#.
Design: [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md).

> **Research software.** Plans produced by RTAgents are drafts and are never approved for treatment by the system.
> The bundled protocol is an illustrative example, not a clinical protocol.

## Quick start

Requires the .NET 10 SDK.

```bash
dotnet test
```

```bash
dotnet run --project src/RTAgents.Cli
```

The default `offline` mode runs the full workflow (Intake → Protocol → Structure prep → Beams → Optimization ⇄ Critic →
QA → Report → Review) with **rule-based agents** against the **simulated TPS**. It makes no API calls and is deterministic.
Each run writes `runs/<job>/report.md`, `context.json` (blackboard checkpoint) and `audit.jsonl`.

To run the **LLM agents** (uses API tokens), configure providers first:

```bash
cp ai-settings.example.json ai-settings.json
```

Fill in keys/endpoints in `ai-settings.json` (git-ignored) or set environment variables
(`ANTHROPIC_API_KEY`, `AZURE_OPENAI_ENDPOINT`, `AZURE_OPENAI_API_KEY`, `OPENAI_API_KEY`, `GEMINI_API_KEY`), then:

```bash
dotnet run --project src/RTAgents.Cli -- --mode llm --interactive
```

Options: `--mode offline|llm`, `--settings FILE`, `--model "<profile>"` (default model for all agents),
`--agent-model Critic="GPT-4o (Azure)"` (repeatable per-agent override), `--seed N` (synthetic case),
`--max-opt N` (optimization budget), `--interactive` (console review gates), `--out DIR`.

## Layout

| Project | Contents |
|---|---|
| `RTAgents.Core` | Domain (DVH, metrics, goals, objectives, plan score), agent contracts, blackboard (`PlanningContext`), protocol library + spec builder, TG-263 lookup, audit sink |
| `RTAgents.Tps.Abstractions` | `ITpsSession` — TPS-neutral plan operations |
| `RTAgents.Tps.Simulator` | Synthetic prostate patient + surrogate optimizer/dose model with realistic trade-offs |
| `RTAgents.QA` | Deterministic plan checks (hot spot, MU, hard constraints, naming) |
| `RTAgents.Tools` | Strict-schema tools agents can call, objective policy, budgets |
| `RTAgents.Llm` | `LlmSettings` (providers, model profiles, agent→model map), `ClaudeAgentRunner`, `OpenAiAgentRunner` (Azure OpenAI / OpenAI / Gemini), `RoutingAgentRunner` |
| `RTAgents.Agents` | Agent definitions (prompts in `Prompts/*.md`, output schemas) and heuristic baseline agents |
| `RTAgents.Orchestration` | Workflow state machine, critique loop, human gates, report renderer |
| `RTAgents.Cli` | Demo runner |
| `tests/RTAgents.Tests` | Unit + end-to-end tests (offline) |
| `protocols/` | Protocol JSON files (TG-263 names; `PTV` = prescription target) |

## LLM providers

Each agent can run on a different model. `ai-settings.json` defines named model profiles and maps agents to them:

| Provider | SDK | Notes |
|---|---|---|
| `Anthropic` | `Anthropic` (official) | Messages API; strict tools, structured output, effort, prompt caching, server-side refusal fallbacks |
| `AzureOpenAI` | `OpenAI` (official) against Azure's `/openai/v1/` endpoint | `model` = **deployment name**; API key or Entra ID (`useEntraId`, via `DefaultAzureCredential`) |
| `OpenAI` | `OpenAI` (official) | optional custom `endpoint` for OpenAI-compatible gateways |
| `Google` | `OpenAI` against Gemini's OpenAI-compatible endpoint | not yet verified with strict schemas |

- Default: `claude-opus-5-5` for every agent. Override per agent with `agentModels`, e.g. a Critic from another model
  family for a less correlated second opinion.
- `effort` is Anthropic effort, or OpenAI reasoning effort — set it only for reasoning models (not gpt-4o).
- Models without function calling (e.g. o1-preview, o1-mini) cannot run these agents.
- The CLI validates profiles and credentials before starting and prints which model each agent uses.
- Only de-identified data is sent: the job id is random; no names/MRN/dates are placed in `CaseInfo`.
  Confirm your institution's approved access route (BAA / data retention) before using real patient data.

To add another provider, implement `IAgentRunner` (see `src/RTAgents.Llm/Providers/`) and add a case to `LlmRunnerFactory`.

## Status

Implemented: everything above, running end to end on the simulator.
Not yet: ESAPI gateway ([placeholder](src/RTAgents.Tps.Esapi.Gateway/README.md)), knowledge-based DVH prediction,
similar-plan retrieval, web review UI, retrospective benchmark harness. The LLM runners are tested end to end against
recorded-style fake HTTP responses (tool call → tool result → structured answer) but not yet against the live APIs.
