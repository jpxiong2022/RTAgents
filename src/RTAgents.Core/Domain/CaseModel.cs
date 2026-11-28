using System.Text.Json.Serialization;

namespace RTAgents.Core.Domain;

/// <summary>Role of a structure in planning. Mirrors DICOM RT ROI interpreted types at a coarse level.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<StructureRole>))]
public enum StructureRole { Target, Organ, External, Helper }

/// <summary>A structure as seen by agents. No image data, only metadata safe to send to an LLM.</summary>
public sealed record StructureInfo(
    string Id,
    StructureRole Role,
    double VolumeCc,
    bool IsEmpty,
    bool IsClinicianContour);

/// <summary>Prescription for the primary target. Doses are always in Gy throughout RTAgents.</summary>
public sealed record Prescription(string TargetId, double TotalDoseGy, int Fractions)
{
    public double DosePerFractionGy => TotalDoseGy / Fractions;
}

/// <summary>
/// De-identified description of a planning job. <see cref="JobId"/> is a random id;
/// patient identifiers must never be placed in this record (it is sent to the LLM).
/// </summary>
public sealed record CaseInfo(
    string JobId,
    string DiseaseSite,
    string Technique,
    Prescription Prescription,
    string? ClinicalNotes);
