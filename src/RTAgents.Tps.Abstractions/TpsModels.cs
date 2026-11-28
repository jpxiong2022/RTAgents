using System.Text.Json.Serialization;

namespace RTAgents.Tps.Abstractions;

[JsonConverter(typeof(JsonStringEnumConverter<StructureOperationKind>))]
public enum StructureOperationKind
{
    /// <summary>Expand a target by MarginMm.</summary>
    Margin,
    /// <summary>Shell around a target from InnerMm to OuterMm.</summary>
    Ring,
    /// <summary>Source minus Other.</summary>
    Subtract,
    /// <summary>Source AND Other.</summary>
    Intersect,
    /// <summary>Source OR Other.</summary>
    Union,
}

public sealed record StructureOperation(
    StructureOperationKind Kind,
    string NewId,
    string SourceId,
    string? OtherId = null,
    double? MarginMm = null,
    double? InnerMm = null,
    double? OuterMm = null);

[JsonConverter(typeof(JsonStringEnumConverter<Technique>))]
public enum Technique { Vmat, Imrt, ThreeD }

public sealed record Arc(double GantryStartDeg, double GantryStopDeg, bool Clockwise, double CollimatorDeg, double CouchDeg);

public sealed record BeamSetup(Technique Technique, int EnergyMv, string IsocenterPlacement, IReadOnlyList<Arc> Arcs);

public sealed record OptimizationOptions(int MaxIterations = 100, bool ContinueFromPrevious = false);

public sealed record OptimizationRun(bool Converged, int Iterations, string Message);

public sealed record PlanMetrics(
    bool DoseCalculated,
    double MonitorUnits,
    double MuPerFractionGy, // MU per Gy of fraction dose; a simple modulation/complexity proxy

    double GlobalMaxGy,
    string GlobalMaxLocationStructure);
