using System.Text.Json.Serialization;
using RTAgents.Core.Domain;

namespace RTAgents.Core.Contracts;

// Typed outputs exchanged between agents via the blackboard.
// Each has a matching JSON schema in RTAgents.Agents/Schemas used for structured outputs.

public sealed record StructureMapping(string SourceName, string StandardName, StructureRole Role, double Confidence);

/// <summary>Intake agent output.</summary>
public sealed record CaseSummary(
    IReadOnlyList<StructureMapping> StructureMappings,
    IReadOnlyList<string> Issues,
    bool ReadyForPlanning);

/// <summary>Protocol agent output: which protocol applies and why. Goals are built from the library in C#.</summary>
public sealed record ProtocolSelection(string ProtocolId, string Rationale, IReadOnlyList<string> Warnings);

public sealed record TradeOff(string Sacrificed, string InFavorOf, string Reason);

/// <summary>Optimization agent output.</summary>
public sealed record OptimizationResult(
    string Summary,
    IReadOnlyList<TradeOff> TradeOffs,
    IReadOnlyList<string> UnresolvedGoalIds);

[JsonConverter(typeof(JsonStringEnumConverter<CritiqueVerdict>))]
public enum CritiqueVerdict { Accept, Revise }

public sealed record CritiqueSuggestion(string StructureId, string Suggestion, string ExpectedImpact);

/// <summary>Plan critic output.</summary>
public sealed record Critique(
    CritiqueVerdict Verdict,
    string Summary,
    IReadOnlyList<CritiqueSuggestion> Suggestions);

/// <summary>Report agent output.</summary>
public sealed record PlanReport(string Markdown);

/// <summary>
/// Plan assistant answer. It can only read recorded job data; a suggested change request is text a human may choose
/// to submit through the normal review flow — it changes nothing by itself.
/// </summary>
public sealed record PlanAnswer(string Answer, IReadOnlyList<int> ReferencedIterations, string? SuggestedChangeRequest);
