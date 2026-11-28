# RTAgents.Tps.Esapi.Gateway (planned — not yet a project)

A small **.NET Framework 4.8** process that runs next to Eclipse and exposes `ITpsSession`
operations over gRPC (or named pipes) to the .NET 10 agent host.

Why a separate process:
- ESAPI is a .NET Framework library and must be called from a single (STA) thread.
- It needs an Eclipse workstation/licence; the agent host should not.
- It keeps the surface that can modify plans small and auditable.

Planned responsibilities:
- `Application.CreateApplication()` once; marshal every request onto the ESAPI thread.
- Map `ITpsSession` calls to ESAPI: `StructureSet.AddStructure` + segment booleans/margins,
  `ExternalPlanSetup.AddVMATBeam`, `OptimizationSetup.AddPointObjective`, `Optimize`, `CalculateDose`,
  `GetDVHCumulativeData`, plan copy for snapshots.
- Enforce job scope: only the patient/course/plan created for the job id; never touch approved plans or
  clinician contours; write-enabled scripting only against a research/non-clinical database until validated.
- Return DTOs from `RTAgents.Tps.Abstractions` (share them via a netstandard2.0 contracts assembly or .proto).

Build only on a machine with Eclipse/ESAPI installed; it is intentionally not in `RTAgents.slnx`.
