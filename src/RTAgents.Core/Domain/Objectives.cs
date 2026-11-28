using System.Text.Json.Serialization;

namespace RTAgents.Core.Domain;

[JsonConverter(typeof(JsonStringEnumConverter<ObjectiveKind>))]
public enum ObjectiveKind
{
    /// <summary>No more than VolumePercent of the structure above DoseGy.</summary>
    Upper,
    /// <summary>At least VolumePercent of the structure at or above DoseGy.</summary>
    Lower,
    /// <summary>Mean dose at or below DoseGy (VolumePercent ignored).</summary>
    Mean,
}

/// <summary>An optimizer objective (dose-volume or mean), in TPS-neutral form.</summary>
public sealed record Objective(
    string StructureId,
    ObjectiveKind Kind,
    double DoseGy,
    double VolumePercent,
    double Priority);

public sealed record ObjectiveSet(IReadOnlyList<Objective> Objectives)
{
    public static ObjectiveSet Empty { get; } = new([]);
}
