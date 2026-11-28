# RTAgents — Multi-Agent LLM System for Radiation Therapy Auto-Planning

Status: design draft v0.2 (scaffold implemented — see README) · Language: C# (.NET 10) · LLM: Claude (Anthropic C# SDK)

---

## 1. Goals and non-goals

**Goals**

- Take a patient case (CT + structure set + prescription + disease site / protocol) and produce a
  **clinically reviewable treatment plan** (beams/arcs, optimization structures, objectives, optimized dose)
  inside the treatment planning system (TPS).
- Reproduce what an experienced dosimetrist does: read the intent, prepare structures, choose a technique,
  iterate on optimization objectives, judge trade-offs, and document the result.
- Every decision is **explainable and auditable** (why an objective changed, what the DVH looked like before/after).
- TPS-agnostic core, with Varian Eclipse (ESAPI) as the first backend.

**Non-goals**

- The system never approves a plan for treatment. Physician and physicist approval stay human.
- No contouring of targets/OARs from images (can be added later as an upstream tool, e.g. an auto-segmentation service).
- The LLM never computes dose or DVH numbers itself — those always come from the TPS or deterministic C# code.

---

## 2. Core design principles

1. **Deterministic skeleton, LLM judgment at the joints.** The overall workflow is a C# state machine.
   LLM agents are invoked inside well-defined phases where judgment is needed (interpreting intent,
   choosing trade-offs, tuning objectives, critiquing). This keeps behavior predictable and testable.
2. **Agents talk through typed contracts, not free chat.** Each agent receives a typed input
   and must return a JSON-schema-validated output (structured outputs). A shared *blackboard*
   (`PlanningContext`) holds the case state.
3. **Numbers come from tools.** DVH metrics, goal pass/fail, MU, complexity indices are computed by
   C# code against the TPS. Agents reason over those results.
4. **Independent critic.** The plan evaluator runs in a fresh context and never sees the optimizer's
   reasoning — only the plan and the goals — so it is not anchored on the optimizer's story.
5. **Human-in-the-loop gates** at defined points (spec confirmation, final review), configurable per site.
6. **Full provenance.** Every LLM call, tool call, TPS mutation and metric snapshot is logged to an audit store.

---

## 3. System overview

```mermaid
flowchart LR
    subgraph Clinic
        TPS[(Eclipse / TPS DB)]
        Proto[(Protocol library<br/>TG-263 names, goals)]
        Prior[(Prior approved plans<br/>knowledge base)]
    end

    subgraph RTAgents [.NET 10 — RTAgents host]
        Orc[Workflow Orchestrator<br/>state machine]
        BB[(Planning Context<br/>blackboard)]
        subgraph Agents[LLM agents]
            A1[Intake Agent]
            A2[Protocol Agent]
            A3[Structure Prep Agent]
            A4[Beam Geometry Agent]
            A5[Optimization Agent]
            A6[Plan Critic Agent]
            A7[Report Agent]
        end
        QA[Deterministic QA engine]
        Tools[Tool registry]
        LLM[LLM gateway<br/>Claude client, retries, audit]
        Audit[(Audit / trace store)]
    end

    subgraph Gateway [.NET Framework — TPS gateway process]
        ESAPI[ESAPI adapter<br/>single STA thread]
    end

    UI[Review UI<br/>Blazor] --> Orc
    Orc <--> BB
    Orc --> Agents
    Agents --> LLM
    Agents --> Tools
    Tools --> QA
    Tools -- gRPC / named pipes --> ESAPI
    ESAPI <--> TPS
    Tools --> Proto
    Tools --> Prior
    LLM --> Audit
    Tools --> Audit
```

### Implemented: AIService bridge

The TPS gateway is the existing AIService Eclipse bridge (ASP.NET Core Windows service on the Eclipse host; each
route runs a `MAITE.Agent.exe` command with a per-patient lock). `RTAgents.Tps.EsapiService` implements
`ITpsSession` over it: plan-ID prefix and per-system `allowWrites` guards, patient ID scrubbed from everything the
agents see, one batched `get-dvh-curves` call per dose state, and restore-by-reoptimization
(`ITpsSession.RestoreIsExact = false`, followed by re-evaluation of the plan actually in Eclipse).
After deterministic QA, an `InstitutionalReports` phase runs the configured AIService actions (PCT, DVHSummary, …)
through its job queue (`IPlanReportProvider`); report files go to the run folder for reviewers and only name/status
reach the agents.

### Why a separate TPS gateway process

ESAPI is a .NET Framework library, must be used from a single thread, and needs an Eclipse
installation/licence on the machine. The agent host wants modern .NET (async, gRPC). (The Anthropic SDK also
ships a netstandard2.0 build, so a single-process net48 variant is possible, but the split is still preferred.)
Splitting them gives:

- a small, stable **`RTAgents.Tps.Esapi.Gateway`** (.NET Framework 4.8, STA thread, gRPC/named-pipe server)
  that only exposes plan-manipulation primitives;
- a TPS-agnostic agent host that talks to `ITpsSession`, which also has a **simulator backend**
  for development and CI without Eclipse.

Other TPS backends (e.g. RayStation via its scripting API, or an open-source engine such as matRad
for research) can implement the same `ITpsSession` contract later.

---

## 4. Workflow (orchestrator state machine)

```mermaid
stateDiagram-v2
    [*] --> Intake
    Intake --> ProtocolMapping
    ProtocolMapping --> SpecReview: PlanningSpec drafted
    SpecReview --> StructurePrep: approved (human gate, optional)
    SpecReview --> ProtocolMapping: edits requested
    StructurePrep --> BeamSetup
    BeamSetup --> Optimization
    Optimization --> Critique: iteration converged / budget hit
    Critique --> Optimization: actionable feedback & budget left
    Critique --> DeterministicQA: accepted
    DeterministicQA --> Optimization: hard failure fixable
    DeterministicQA --> Report: pass
    Report --> HumanReview
    HumanReview --> Optimization: "spare parotid more"
    HumanReview --> [*]: accepted for physician review
    Intake --> Failed: missing data
    Optimization --> Failed: cannot meet hard constraints
    Failed --> [*]
```

The orchestrator is plain C# (no LLM). It owns: phase transitions, iteration/cost budgets, timeouts,
retries, checkpointing (resume a case after a crash), and human-gate pauses.

---

## 5. Agents

Every agent = system prompt + allowed tool subset + input contract + output JSON schema + budget.

| Agent | Purpose | Key tools | Output contract |
|---|---|---|---|
| **Intake** | Read the case: Rx, fractionation, site, laterality, prior RT, special notes. Map structure names to TG-263. Flag missing/ambiguous info. | `get_case_summary`, `list_structures`, `get_prescription`, `lookup_tg263` | `CaseSummary` (normalized structure map, issues[]) |
| **Protocol** | Select the institutional protocol and turn it into prioritized clinical goals (hard constraints vs. soft goals). Pull achievable-DVH estimates from prior plans / knowledge-based models. | `search_protocols`, `get_protocol`, `query_similar_plans`, `predict_achievable_dvh` | `PlanningSpec` (goals with priority tiers, technique hints) |
| **Structure Prep** | Create optimization structures: PTV crops, PTV−OAR overlaps, rings, OPT targets, avoidance structures; check structure quality (empty, gaps, overlaps, high-res). | `boolean_structures`, `margin_structure`, `structure_stats`, `check_structure_quality` | `StructurePrepResult` (created structures + rationale) |
| **Beam Geometry** | Choose technique (VMAT/IMRT/3D), number of arcs, collimator angles, couch, isocenter, energy, avoidance sectors; apply beam templates. | `get_target_geometry`, `apply_beam_template`, `set_isocenter`, `check_collision_simple` | `BeamSetupResult` |
| **Optimization** | The core loop: set objectives, run optimizer, read DVH/goal status, adjust objectives/priorities, repeat. | `set_objectives`, `run_optimization`, `calculate_dose`, `evaluate_goals`, `get_dvh_metrics`, `get_hotspots`, `snapshot_plan`, `revert_to_snapshot` | `OptimizationResult` (final objective set, iteration log, unresolved trade-offs) |
| **Plan Critic** | Independent judge. Compares plan vs. goals and vs. predicted achievable DVH; identifies where more sparing is possible; scores. Fresh context, no optimizer reasoning. | `evaluate_goals`, `get_dvh_metrics`, `predict_achievable_dvh`, `get_plan_complexity` | `Critique` (score, accept/revise, ranked actionable suggestions) |
| **Report** | Produce the dosimetrist-style summary for the physician/physicist: goals table, trade-offs made and why, deviations, QA results. | read-only tools | `PlanReport` (markdown + structured table) |

**Deterministic QA engine (not an LLM):** Rx/normalization consistency, max dose/hotspot location,
MU and modulation/complexity thresholds, collision/clearance checks, naming conventions, dose grid,
calculation algorithm/version, jaw tracking settings, etc. Its findings are fed to the Optimization or
Report agent as tool results.

### 5.1 Optimization agent — the heart of the system

The optimization loop is where most value (and most risk) lies. Design:

```
loop (max N iterations, max wall-clock, max tokens):
    1. evaluate_goals()                     -> per-goal value, target, margin, priority tier
    2. agent proposes an ObjectiveChangeSet  (structured: add/modify/remove objectives, NTO, priorities)
       with a one-line rationale per change
    3. C# validator checks the change set     (bounds, no target underdose objectives removed, max step sizes)
    4. snapshot_plan(); set_objectives(); run_optimization(); calculate_dose()
    5. compare to previous snapshot -> if worse on a higher-priority tier, revert and tell the agent
    6. stop if: all hard constraints met AND soft-goal gain < epsilon for k iterations
```

Practical strategies the prompt/tools should encode (from dosimetry practice):

- Start objectives from **predicted achievable DVH** (knowledge-based) rather than protocol limits,
  so the optimizer pushes OARs below the limit when possible.
- Priority tiers: (1) hard OAR constraints, (2) target coverage, (3) target homogeneity/conformity,
  (4) soft OAR sparing, (5) low-dose spill / integral dose.
- Use helper structures (rings, PTV−OAR) instead of extreme weights.
- Keep a **trade-off ledger**: when a soft goal is sacrificed, record which higher-priority goal forced it.
  This becomes the explanation in the report and the answer to "why not more parotid sparing?".

Long optimizations (minutes) run as async tool calls; the agent is resumed with the result.
Consider letting the agent run **2–3 candidate objective sets in parallel** (separate plan copies) when the
TPS allows it, then pick the best — this is cheaper in wall-clock than serial trial and error.

### 5.2 Plan scoring

A deterministic `PlanScore` used by both the critic and the stopping rule:

- Hard constraint violated → score gate (plan not acceptable regardless of other values).
- Weighted sum of per-goal satisfaction with piecewise-linear credit (like a Plan Quality Metric),
  weights by priority tier, configurable per protocol.
- Optional: distance to predicted achievable DVH (how much room is left).

---

## 6. Communication and state

- **Blackboard (`PlanningContext`)** — single source of truth for a case: `CaseSummary`, `PlanningSpec`,
  structure map, beam setup, objective history, metric snapshots, critiques, human comments.
  Persisted (e.g. PostgreSQL/SQLite JSON columns or LiteDB) after every phase for resume.
- **Agent invocation = function call.** The orchestrator builds the agent's input from the blackboard
  (only what that agent needs — keeps context small and cache-friendly), runs the agent's tool loop,
  validates the structured output, and writes it back.
- **No agent-to-agent free chat.** Feedback flows through typed objects
  (e.g. `Critique.Suggestions[]` becomes part of the Optimization agent's next input).

---

## 7. Solution layout (C#)

Implemented scaffold (`RTAgents.slnx`, all projects net10.0):

```
RTAgents.slnx
├─ protocols/                         # protocol JSON (TG-263 names; "PTV" = Rx target) — example only
├─ src/
│  ├─ RTAgents.Core/                  # Domain/ (DVH, metrics, goals, objectives, PlanScore), Contracts/ (agent outputs,
│  │                                  #   PlanningContext blackboard), Protocols/ (library + PlanningSpecBuilder),
│  │                                  #   Knowledge/Tg263, Audit/ (JSONL sink), RtJson
│  ├─ RTAgents.Tps.Abstractions/      # ITpsSession, ITpsSessionFactory, TPS DTOs
│  ├─ RTAgents.Tps.Simulator/         # synthetic prostate case + surrogate optimizer/dose model
│  ├─ RTAgents.Tps.Esapi.Gateway/     # placeholder README — net48 ESAPI gateway (not in the solution yet)
│  ├─ RTAgents.QA/                    # deterministic plan checks
│  ├─ RTAgents.Tools/                 # IAgentTool + 13 strict-schema tools, ObjectivePolicy, ToolBudget, beam templates
│  ├─ RTAgents.Llm/                   # AgentDefinition, IAgentRunner, ClaudeAgentRunner (Messages API tool loop)
│  ├─ RTAgents.Agents/                # Prompts/*.md (embedded), AgentSchemas, AgentCatalog, LlmAgent<T>,
│  │                                  #   Heuristic/ rule-based baseline agents (offline mode + benchmark baseline)
│  ├─ RTAgents.Orchestration/         # PlanningWorkflow state machine, human review gates, ReportRenderer
│  └─ RTAgents.Cli/                   # demo runner: --mode offline|claude
└─ tests/RTAgents.Tests/              # unit, tool, schema/wire-format, and end-to-end workflow tests
```

Planned additions: `RTAgents.Tps.Grpc` (contracts + client for the gateway), `RTAgents.Knowledge` (similar-plan
retrieval, DVH prediction), `RTAgents.Web` (Blazor review UI), `RTAgents.Benchmarks` (retrospective replay).

## 8. Key C# contracts (sketch — see source for the implemented versions)

```csharp
// ---------- TPS abstraction (RTAgents.Tps.Abstractions) ----------
public interface ITpsSession : IAsyncDisposable
{
    Task<CaseInfo> GetCaseAsync(CancellationToken ct);
    Task<IReadOnlyList<StructureInfo>> GetStructuresAsync(CancellationToken ct);
    Task<StructureInfo> CreateStructureAsync(StructureOperation op, CancellationToken ct); // boolean / margin / ring
    Task ApplyBeamSetupAsync(BeamSetup setup, CancellationToken ct);
    Task SetObjectivesAsync(ObjectiveSet objectives, CancellationToken ct);
    Task<OptimizationRun> OptimizeAsync(OptimizationOptions options, CancellationToken ct);
    Task CalculateDoseAsync(CancellationToken ct);
    Task<DvhCurve> GetDvhAsync(string structureId, CancellationToken ct);
    Task<string> SnapshotAsync(CancellationToken ct);           // copy plan, return plan id
    Task RestoreAsync(string snapshotId, CancellationToken ct);
}

// ---------- Domain (RTAgents.Core) ----------
public enum PriorityTier { HardConstraint = 1, TargetCoverage, TargetQuality, OarSparing, LowDoseSpill }

public sealed record ClinicalGoal(
    string Id, string StructureId, string Metric,      // e.g. "D95%", "Dmax", "V20Gy[%]", "Dmean"
    string Comparator, double Value, string Unit,      // "<=", 2000, "cGy"
    PriorityTier Tier, double? AchievableEstimate);

public sealed record GoalEvaluation(ClinicalGoal Goal, double Actual, bool Met, double Margin);

// ---------- Tools (RTAgents.Tools) ----------
public interface IAgentTool
{
    string Name { get; }
    string Description { get; }
    JsonElement InputSchema { get; }        // JSON Schema, strict, additionalProperties=false
    bool Mutating { get; }                  // mutating tools are audited & may require a snapshot first
    Task<ToolOutcome> InvokeAsync(JsonElement input, ToolContext ctx, CancellationToken ct);
}

public sealed record ToolOutcome(string Json, bool IsError = false);

// ---------- Agents (RTAgents.Agents) ----------
public interface IAgent<TIn, TOut>
{
    string Name { get; }
    Task<AgentResult<TOut>> RunAsync(TIn input, PlanningContext ctx, CancellationToken ct);
}

public sealed record AgentDefinition(
    string Name,
    string SystemPrompt,                    // loaded from embedded Prompts/<Name>.md
    IReadOnlyList<string> ToolNames,
    JsonElement OutputSchema,
    string Model = "claude-opus-5-5",
    string Effort = "high",
    int MaxTurns = 40);
```

### 8.1 The agent tool loop (RTAgents.Llm)

> **Multi-provider (implemented):** `IAgentRunner` has one implementation per provider family —
> `ClaudeAgentRunner` (Anthropic SDK) and `OpenAiAgentRunner` (OpenAI SDK; Azure OpenAI v1 endpoint, OpenAI,
> Gemini's OpenAI-compatible endpoint). `RoutingAgentRunner` dispatches each agent by its `ModelProfile`, which comes
> from `ai-settings.json` (`defaultModel` + per-agent `agentModels`). Tools and output schemas are shared unchanged:
> both providers run them in strict mode. The sketch below shows the Claude loop.

The agents run on the Claude **Messages API with a self-hosted tool loop**, using the official
`Anthropic` NuGet package. Self-hosting the loop (rather than a hosted agent service) is deliberate:
tools must reach the hospital-network TPS, and clinical data handling must stay under your control.

```csharp
using Anthropic;
using Anthropic.Models.Messages;

public sealed class AgentRunner(AnthropicClient client, ToolRegistry tools, IAuditSink audit)
{
    public async Task<string> RunAsync(AgentDefinition def, string userInput, ToolContext ctx, CancellationToken ct)
    {
        List<MessageParam> messages = [new UserMessageParam { Content = userInput }];
        var toolDefs = tools.GetDefinitions(def.ToolNames);   // -> List<ToolUnion> (Tool with InputSchema)

        for (int turn = 0; turn < def.MaxTurns; turn++)
        {
            var response = await client.Messages.Create(new MessageCreateParams
            {
                Model = def.Model,
                MaxTokens = 16000,
                System = def.SystemPrompt,                        // stable -> prompt-cacheable
                Tools = toolDefs,
                Messages = messages,
            });
            await audit.LogLlmCallAsync(def.Name, response, ct);

            // Echo assistant content back (thinking blocks with signature, text, tool_use),
            // execute every tool_use, return ALL tool_results in ONE user message.
            var (assistantContent, toolResults) = await ExecuteToolsAsync(response, ctx, ct);
            messages.Add(new AssistantMessageParam { Content = assistantContent });

            if (toolResults.Count == 0)
                return FinalText(response);                       // agent finished -> validate vs OutputSchema

            messages.Add(new UserMessageParam { Content = toolResults });
        }
        throw new AgentBudgetExceededException(def.Name);
    }
}
```

Implementation notes for the LLM layer:

- **Model:** `claude-opus-5-5` for all agents by default; per-agent model and effort are config
  (`AgentDefinition.Model/Effort`), so you can later measure whether a cheaper model is enough for
  e.g. structure-name normalization.
- **Thinking:** adaptive thinking is always on with Opus 5.5; tune depth with `effort`
  (default for this model is `medium` — set `high` for Optimization and Critic).
- **Structured outputs** for every agent's final answer, validated again in C# before writing to the blackboard.
- **Strict tool schemas** (`strict: true`, `additionalProperties: false`) so tool inputs always parse.
- **Prompt caching:** keep system prompt + tool list byte-stable across calls; put case data in messages.
- **Refusal handling:** check `stop_reason` (`refusal`, `max_tokens`) before reading content; enable server-side fallbacks.
- **Error handling:** typed SDK exceptions — retry 429/5xx with backoff, fail fast on 400.
- **Streaming** for long agent turns to avoid HTTP timeouts.

---

## 9. Tool design guidelines

- Tools are **coarse and domain-level** (`create_ring_structure(target, inner_mm, outer_mm)`) rather than
  raw ESAPI calls — fewer turns, less room for error, easier to validate.
- Results are **compact JSON** with units always explicit (`"D95": {"value": 5890, "unit": "cGy"}`).
  Never dump full DVH curves unless asked; offer `get_dvh_points(structure, doses[])`.
- **Mutating tools** require an active snapshot and pass through a policy check
  (allowed structure name prefixes, max objective count, no edits to clinician-drawn contours).
- Errors come back as `is_error` tool results with an actionable message, never as exceptions to the model.

---

## 10. Safety, compliance, and data protection

| Concern | Mitigation |
|---|---|
| Wrong plan reaching treatment | System cannot approve plans; plans are created with a clear `AI_` prefix / status; physician + physicist review always required. |
| Mutating the wrong patient / clinical data | Run against a non-clinical (research/test) Eclipse DB first; gateway enforces a patient/course allow-list per job; never edits physician contours or approved plans. |
| LLM hallucinating numbers | All metrics from tools; report numbers rendered from blackboard data, not from LLM text; critic cross-checks. |
| PHI leaving the network | Send no identifiers to the LLM: the ESAPI gateway swaps the patient for a random pseudonym from the encrypted identity vault (`IIdentityVault`; per-patient date shift); only allow-listed data goes out (structure names, geometry summaries, DVH metrics, protocol text). `PhiGuardHandler` scans every outbound HTTP body and blocks requests containing the patient's MRN/name/DOB or any MRN-like number (implemented). Use an enterprise agreement with appropriate data-retention terms (e.g. BAA/ZDR) or a cloud provider your institution has approved. Review with your privacy/IT security office. |
| Unbounded cost/latency | Per-case budgets: max agent turns, max optimizations, max tokens, wall-clock; orchestrator enforces. |
| Reproducibility | Full trace: prompts (versioned), model id, tool I/O, objective history, TPS version. A case can be replayed. |
| Regulatory | This is clinical decision-support software; treat as research until validated. Keep design history, risk analysis (e.g. ISO 14971 style), and validation records from day one. |

---

## 11. Evaluation strategy

1. **Simulator unit tests** — tool handlers, validators, state machine, scoring.
2. **Retrospective benchmark** (`RTAgents.Benchmarks`): replay N previously approved clinical plans per site
   (start with one site, e.g. prostate, then H&N). For each: run RTAgents from the same structures/Rx,
   compare goal pass rate, key DVH metrics, MU/complexity, PlanScore vs. the clinical plan.
3. **Blinded review**: physicians rank AI vs. clinical plans side by side.
4. **Regression gate**: any prompt/model/tool change re-runs the benchmark before deployment.
5. Track per case: iterations, optimizer runs, wall-clock, LLM tokens/cost.

---

## 12. Roadmap

| Phase | Scope |
|---|---|
| **0. Foundations** | Solution skeleton, Core domain, `ITpsSession`, Simulator backend, LLM gateway with tool loop + audit, one dummy agent end-to-end. |
| **1. ESAPI gateway** | net48 gateway with gRPC; read case, structures, DVH; snapshot/restore; then structure ops, beams, objectives, optimize, dose calc — on a research DB. |
| **2. Single-site MVP** | Prostate VMAT: Intake → Protocol → Structure Prep → fixed beam template → Optimization loop → deterministic QA → Report. Human gate at the end only. |
| **3. Critic + knowledge** | Plan Critic agent, similar-plan retrieval and achievable-DVH prediction, PlanScore, retrospective benchmark. |
| **4. Expand** | H&N (multi-level Rx, many OARs), lung, breast; Beam Geometry agent; role-based dashboards (Avalonia desktop + Blazor web, see 12a) with "replan with feedback". |
| **5. Clinical readiness** | Validation study, risk management file, deployment hardening, monitoring. |

## 12a. User interfaces — decision record (2026-11-28)

**Context.** RTAgents needs dashboards for several user groups — CT simulator, planner, plan checker (physics),
physician — on the web, Windows and macOS, that look and behave alike. The UI includes medical imaging and 3D
(CT slices, dose wash, isodose lines, contours, 3D anatomy), and should use the GPU and memory of Mac and Windows
workstations.

**Decision.**

```
RTAgents.Server  (ASP.NET Core: REST + SignalR; jobs, workflow, roles/permissions, approval chain, audit)
   ▲                                  ▲
RTAgents.Client (shared C#: API client, models, MVVM view-models, role/layout config)
   ▲                                  ▲
RTAgents.Desktop (Avalonia)        RTAgents.Web (Blazor)
Windows + macOS, native GPU        dashboard: queues, reviews, approvals,
full imaging: CT/dose/contours,    DVH, reports, simple slice view
MPR, 3D
```

1. **One server owns all logic and enforces permissions.** UIs are clients; hiding a widget is not security.
2. **Desktop: Avalonia** (native rendering, direct GPU interop — Metal on macOS, Direct3D/Vulkan on Windows; full .NET
   memory, threads and SIMD for large volumes). Chosen over Blazor/MAUI Hybrid (browser engine, WebGL/WebGPU sandbox,
   JS memory limits) and native MAUI (weak 3D, especially on macOS).
3. **Web: Blazor**, lighter — workflow, review and approval screens, DVH and reports; no heavy 3D.
4. **Same behaviour** from shared view-models, permissions and server-side dashboard layouts; **same look** from one
   design system (tokens, typography, widget names/order) applied to both view layers.
5. **Role-based dashboards**: roles map to AD groups; each role has a widget list and permissions; the plan review is a
   configurable **approval chain** (e.g. Planner → PlanChecker → Physician). Any step can send the plan back.
6. **Identity**: the server re-identifies (identity vault) only for roles allowed to see it, and logs the access; AI
   agents keep seeing pseudonyms.

**Consequences.** Two view layers (logic shared). The 3D imaging engine is ours to build/integrate — the riskiest
piece, so the first desktop milestone is rendering a de-identified planning CT with dose wash and contours on both macOS
and Windows (candidate: a modern cross-platform GPU layer mapping to Metal/D3D/Vulkan hosted in Avalonia; avoid
deprecated OpenGL on macOS). A viewer used for treatment decisions is medical-device software: validation applies.
Final treatment approval always stays in Eclipse.

**Order.** (1) Server foundation — *done*: REST API + live updates, persistent jobs, Windows sign-in, roles,
permissions, web-driven review gates and approval chain. (2) Shared client library — *done* (`RTAgents.Client`: API
client, SignalR client, view-models; API types shared via `RTAgents.Core.Api`). (3) Web dashboard — *done* for
simulator jobs (`RTAgents.Web`, Blazor WebAssembly served by the server; design tokens in `wwwroot/css/app.css`). (4) Avalonia desktop — *started*: `RTAgents.Desktop` (Avalonia 12) with sign-in, job queue and plan review on the
shared view-models, and the first imaging milestone in 2D — `RTAgents.Imaging` (UI-free: MPR slices, dose resampling
between grids, window/level, dose wash, marching-squares contours) drawn by an Avalonia `MprView` control (CPU-composed
slice bitmap + vector overlays on Skia/GPU), verified headless on macOS. Next: DICOM CT/RTDOSE/RTSTRUCT import,
verification on Windows, and the GPU 3D renderer. (5) Physician and CT-simulator views,
admin screen for role layouts.

---

## 13. Open decisions

- Which TPS and version first (assumed Eclipse/ESAPI)? Is write-enabled scripting available on a research DB?
- Is a knowledge-based planning model (e.g. RapidPlan) available, or do we build DVH prediction from prior plans?
- LLM access route approved by the institution (direct API with BAA/ZDR, or via a cloud provider).
- First disease site and the protocol(s) to encode.
- Where humans must sign off mid-workflow vs. only at the end.
