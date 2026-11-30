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
| `RTAgents.Tps.EsapiService` | `ITpsSession` over the AIService Eclipse bridge (HTTP → MAITE.Agent.exe → ESAPI), write protection, read-only probe |
| `RTAgents.QA` | Deterministic plan checks (hot spot, MU, hard constraints, naming) |
| `RTAgents.Tools` | Strict-schema tools agents can call, objective policy, budgets |
| `RTAgents.Llm` | `LlmSettings` (providers, model profiles, agent→model map), `ClaudeAgentRunner`, `OpenAiAgentRunner` (Azure OpenAI / OpenAI / Gemini), `RoutingAgentRunner` |
| `RTAgents.Agents` | Agent definitions (prompts in `Prompts/*.md`, output schemas) and heuristic baseline agents |
| `RTAgents.Orchestration` | Workflow state machine, critique loop, human gates, report renderer |
| `RTAgents.Cli` | Demo runner |
| `RTAgents.Server` | API for the UIs: jobs (SQLite), roles/permissions from AD groups, role dashboards, approval chain, live updates (SignalR); also serves the web dashboard |
| `RTAgents.Client` | Shared by web and desktop UIs: typed API client, live-update client, MVVM view-models (session, job queue, job detail/review) |
| `RTAgents.Imaging` | UI-free imaging engine: volumes, MPR slice extraction, dose resampling, window/level, dose wash, isodose/structure contours, synthetic pelvis phantom |
| `RTAgents.Desktop` | Avalonia desktop app (Windows + macOS): sign-in, job queue, plan review, multiplanar CT/dose/structure viewer |
| `RTAgents.Web` | Web dashboard (Blazor WebAssembly): role-based widgets — job queue, agent activity, goals, draft plan with DVH chart, approval chain, history, reports, audit |
| `tests/RTAgents.Tests` | Unit + end-to-end tests (offline) |
| `tests/RTAgents.Desktop.Tests` | Headless Avalonia UI tests (real Skia rendering; saves screenshots) |
| `protocols/` | Protocol JSON files (TG-263 names; `PTV` = prescription target) |

## Server and web dashboard

`RTAgents.Server` is the single backend for the Blazor web dashboard and the planned Avalonia desktop app
(decision record: [docs/ARCHITECTURE.md §12a](docs/ARCHITECTURE.md)). It also serves the web dashboard:

```bash
dotnet run --project src/RTAgents.Server --launch-profile http
```

Open http://localhost:5238. In Development you pick a test user (planner, plan checker, physician, CT simulator);
each role sees its own widgets. Start a simulator job, approve the goals, then walk the plan through the approval
chain — the draft plan widget shows the goals table, DVH chart (with goal markers) and automated checks.

- **Sign-in:** Windows (Negotiate) for domain users. In Development, sign in with headers `X-RTAgents-User` and
  `X-RTAgents-Groups` (comma-separated AD groups); refused outside the Development environment.
- **Roles** (`RTAgents:Access` in `appsettings.json`): CT simulator, planner, plan checker, physician — each maps to AD
  groups and has its own dashboard widgets and permissions. Every action is permission-checked on the server.
- **Approval chain:** after spec review, a plan must be approved by each role in `ApprovalChain`
  (default Planner → PlanChecker → Physician); any step can send it back with a comment, which starts another
  optimization round. Four-eyes rule: one person cannot approve two steps. "Approved" never means approved for treatment.
- **Endpoints:** `GET /api/me` (roles, permissions, dashboard), `GET/POST /api/jobs`, `GET /api/jobs/{id}`
  (status, pending review, review history), `/events`, `/report`, `/context`, `/audit`, `POST /api/jobs/{id}/review`
  `{approve, comment}`, `POST /api/jobs/{id}/cancel`; live updates on SignalR hub `/hubs/jobs` (`jobEvent`).
- **Storage:** `data/jobs.db` (jobs, events, every review decision with user and time) and `data/runs/<job>/`.
- **For now:** simulator jobs (offline or LLM agents). Eclipse jobs need patient selection in the UI — use the CLI
  for Eclipse until then. Jobs running when the server stops are marked Interrupted (no resume yet).

## Desktop app (Avalonia)

```bash
dotnet run --project src/RTAgents.Desktop
```

Connects to `RTAGENTS_SERVER` (default `http://localhost:5238`; start the server first). Same sign-in, roles, job
queue and plan review as the web dashboard (shared `RTAgents.Client` view-models). Layout: **Recent plans** (top right,
newest first; select one to open it), the workspace in the middle (**Report**: summary, clinical goals, DVH, plan
checks, optimization history, approvals) and the **chat** pane (bottom right: agent activity as it happens, merged in
time order with the plan-assistant conversation; activity can be hidden; Ctrl/Cmd+Enter sends). Plus an **Imaging** tab: axial,
coronal and sagittal views of CT with dose colour wash, isodose lines (105/95/80/50/30 %) and structure outlines,
linked by one crosshair. Wheel = slice, left click/drag = crosshair, right drag = window/level; HU, dose and structure
under the crosshair are shown below the views. Until DICOM import is added, **Load synthetic phantom** shows a
synthetic pelvis (not patient data).

Rendering: slices are composed on the CPU (parallel) and drawn by Avalonia/Skia on the GPU; outlines are vector
geometry. A GPU volume/3D renderer is the next imaging milestone.

## Ask about this plan (chat)

Every job has a read-only chat panel (web dashboard "Ask about plan"; desktop chat pane). Reviewers ask questions —
"why is rectum V60Gy so close to the limit?", "what changed between iteration 0 and 1?" — and the **PlanAssistant**
agent answers from the job's recorded data using read-only tools only (goals, iterations and objectives, DVH from
`dvh.json`, critic verdicts, QA, review history, activity log). It cannot change the plan: if a change makes sense it
proposes a *suggested change request*, which a reviewer may copy into "Request changes" — nothing is sent automatically.

- Permissions: reading needs `job.view`; asking needs `plan.ask` (planner, plan checker, physician by default).
- Questions containing an identifier (e.g. an MRN-like number) are refused before anything is stored or sent; every
  model call also goes through the PHI guard.
- Questions and answers are stored with the job, written to its audit log and pushed live to other viewers.
- Needs an LLM provider in the server's `ai-settings.json` (model for agent `PlanAssistant`, default `defaultModel`);
  without one, the panel says so.

## Planning in Eclipse (ESAPI)

RTAgents talks to Eclipse through the existing **AIService Eclipse bridge** (`/api/v1/eclipse/*` on the Eclipse
workstation/server, which runs `MAITE.Agent.exe` per command). RTAgents itself runs on any domain workstation.

```bash
cp tps-settings.example.json tps-settings.json   # bridge URL + API key per system (develop / product)
```

```bash
cp job.example.json job.json                     # patient, course, plan, prescription, machine, isocenter
```

1. In Eclipse, create an **empty plan whose ID starts with `AI`** on the approved structure set. RTAgents only ever
   modifies plans with that prefix; it creates helper structures (never edits clinician contours), arcs and
   objectives, optimizes and calculates dose. It never approves anything.
2. Check the connection and response formats — **read-only, changes nothing**:

```bash
dotnet run --project src/RTAgents.Cli -- --tps esapi --job job.json --probe
```

3. Plan (offline rule-based agents first — no LLM cost — then `--mode llm`):

```bash
dotnet run --project src/RTAgents.Cli -- --tps esapi --job job.json --max-opt 4 --interactive
```

- **Write protection:** a system with `"allowWrites": false` (default for `product`) refuses every change before it
  is sent; only `--probe` works there.
- **Identity:** the real patient ID is used only in requests to the bridge. The agents see a random job ID; errors
  from the bridge are rewritten to the pseudonym; the PHI guard blocks the patient's MRN/name/DOB from model calls.
  Set `RTAGENTS_VAULT_KEY` (base64, 32 bytes) to keep pseudonyms in the encrypted `identity-vault.bin`.
- **Speed:** each bridge call costs ~5–15 s of ESAPI start-up and optimization 2–10 min, so DVH curves for all
  structures are fetched in one call and cached until the plan changes. Keep `--max-opt` small.
- **Restore** re-applies the best iteration's objectives and re-optimizes (Eclipse is not bit-reproducible); the
  restored plan is re-evaluated and that is what the report shows.
- **Institutional reports:** every draft is also run through the tools listed under `reports` in
  `tps-settings.json` (e.g. **PCT** and **DVHSummary**) via the AIService job queue (`/api/trigger/async` →
  `/api/status/{jobId}`). Outputs are saved to `runs/<job>/reports/`, linked in `report.md` under
  "Institutional reports — review required", and printed at the `--interactive` review step. Their content is never
  sent to a model (agents only see each report's name and status). A failed, lost or timed-out job is shown as such —
  never as passed.
- **Formats to confirm on Develop** (see `MaiteFormats.cs`; the probe saves raw responses): `get-dvh-curves`
  arguments/output, the volume/priority field names in `set-objectives`, and `mu-summary` output.

## LLM providers

Each agent can run on a different model. `ai-settings.json` defines named model profiles and maps agents to them:

| Provider | SDK | Notes |
|---|---|---|
| `Anthropic` | `Anthropic` (official) | Messages API; strict tools, structured output, effort, prompt caching, server-side refusal fallbacks |
| `AzureOpenAI` | `OpenAI` (official) against Azure's `/openai/v1/` endpoint | `model` = **deployment name**; API key or Entra ID (`useEntraId`, via `DefaultAzureCredential`) |
| `OpenAI` | `OpenAI` (official) | optional custom `endpoint` for OpenAI-compatible gateways |
| `Google` | `OpenAI` against Gemini's OpenAI-compatible endpoint | not yet verified with strict schemas |

- Default: `claude-opus-5-5` for every agent (including `PlanAssistant`, the plan chat). Override per agent with `agentModels`, e.g. a Critic from another model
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

Implemented: everything above, running end to end on the simulator. Server API, shared client library and web
dashboard done (simulator jobs); Avalonia desktop app with plan review and a 2D multiplanar viewer (synthetic phantom;
DICOM import and 3D next).
Eclipse: adapter to the AIService bridge implemented and tested against a simulator-backed fake bridge; not yet run
against a real Eclipse system. Not yet: knowledge-based DVH prediction,
similar-plan retrieval, web review UI, retrospective benchmark harness. The LLM runners are tested end to end against
recorded-style fake HTTP responses (tool call → tool result → structured answer) but not yet against the live APIs.
