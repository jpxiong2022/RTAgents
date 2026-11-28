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
- Patient privacy: see below.

## Patient privacy (PHI)

Patient identifiers must never reach an external model. Three layers (`src/RTAgents.Core/Privacy/`):

1. **Pseudonyms** — `IIdentityVault` maps each real patient (MRN, name, DOB) to a random pseudonym such as
   `RT-7F3K9QW2MD`, plus a per-patient date shift. `EncryptedFileIdentityVault` stores the mapping in one
   AES-256-GCM file; keep its 32-byte key apart from the file (Windows DPAPI / Credential Manager on the Eclipse
   workstation, or `RTAGENTS_VAULT_KEY`). Re-identify only locally (review UI, Eclipse write-back).
2. **Allow-listed data** — agents only see `CaseInfo`, TG-263 structure names, prescription, DVH metrics and beam
   geometry. The (future) ESAPI gateway is the only component that sees the real patient.
3. **Outbound guard** — every HTTP request to every provider passes through `PhiGuardHandler`, which scans the
   exact request body and **blocks** it (audit event `phi.blocked`, kind only — never the value) if it finds:
   the current patient's MRN, name or DOB (`PhiGuard.Generic().ForPatient(identity)`), or any MRN-like 7–10 digit
   number (`PhiGuard.Generic()`), e.g. an MRN typed into a structure ID. `LlmRunnerFactory.Create` requires a guard.

The guard is a safety net, not the de-identification step. Pseudonymized data is still PHI while your institution
holds the key: use a provider covered by your institution's agreement (BAA / no retention) and get privacy-office
approval before using real patient data.

To add another provider, implement `IAgentRunner` (see `src/RTAgents.Llm/Providers/`) and add a case to `LlmRunnerFactory`.

## Status

Implemented: everything above, running end to end on the simulator.
Not yet: ESAPI gateway ([placeholder](src/RTAgents.Tps.Esapi.Gateway/README.md)), knowledge-based DVH prediction,
similar-plan retrieval, web review UI, retrospective benchmark harness. The LLM runners are tested end to end against
recorded-style fake HTTP responses (tool call → tool result → structured answer) but not yet against the live APIs.
