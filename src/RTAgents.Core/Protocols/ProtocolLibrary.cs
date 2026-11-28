using System.Text.Json;
using RTAgents.Core.Contracts;
using RTAgents.Core.Domain;

namespace RTAgents.Core.Protocols;

/// <summary>
/// An institutional protocol. Goal structure ids are TG-263 standard names, except the
/// placeholder <see cref="PrimaryTargetPlaceholder"/> which resolves to the prescription target.
/// </summary>
public sealed record Protocol(
    string Id,
    string Name,
    string DiseaseSite,
    string Technique,
    double TotalDoseGy,
    int Fractions,
    IReadOnlyList<ClinicalGoal> Goals,
    IReadOnlyList<Objective> StartingObjectives,
    string? Disclaimer = null)
{
    public const string PrimaryTargetPlaceholder = "PTV";
}

public sealed class ProtocolLibrary
{
    private readonly Dictionary<string, Protocol> _protocols;

    public ProtocolLibrary(IEnumerable<Protocol> protocols) =>
        _protocols = protocols.ToDictionary(p => p.Id, StringComparer.OrdinalIgnoreCase);

    public IReadOnlyCollection<Protocol> All => _protocols.Values;

    public Protocol Get(string id) =>
        _protocols.TryGetValue(id, out var p) ? p : throw new KeyNotFoundException($"Unknown protocol '{id}'.");

    public bool TryGet(string id, out Protocol? protocol) => _protocols.TryGetValue(id, out protocol);

    public IEnumerable<Protocol> Search(string? site, string? technique) => _protocols.Values.Where(p =>
        (site is null || p.DiseaseSite.Contains(site, StringComparison.OrdinalIgnoreCase)) &&
        (technique is null || p.Technique.Contains(technique, StringComparison.OrdinalIgnoreCase)));

    public static ProtocolLibrary LoadFromDirectory(string dir)
    {
        var list = Directory.EnumerateFiles(dir, "*.json")
            .Select(f => JsonSerializer.Deserialize<Protocol>(File.ReadAllText(f), RtJson.Compact)
                         ?? throw new InvalidDataException($"Bad protocol file {f}"))
            .ToList();
        return new ProtocolLibrary(list);
    }
}

/// <summary>
/// Turns a protocol + the intake structure mapping into a case-specific <see cref="PlanningSpec"/>.
/// Deterministic on purpose: the LLM chooses the protocol, C# resolves the numbers.
/// </summary>
public static class PlanningSpecBuilder
{
    public static (PlanningSpec Spec, ObjectiveSet StartingObjectives) Build(
        Protocol protocol, CaseInfo caseInfo, CaseSummary summary)
    {
        var notes = new List<string>();
        var map = summary.StructureMappings
            .GroupBy(m => m.StandardName, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.OrderByDescending(m => m.Confidence).First().SourceName,
                StringComparer.OrdinalIgnoreCase);

        string? Resolve(string standardName) =>
            standardName.Equals(Protocol.PrimaryTargetPlaceholder, StringComparison.OrdinalIgnoreCase)
                ? caseInfo.Prescription.TargetId
                : map.GetValueOrDefault(standardName);

        if (Math.Abs(protocol.TotalDoseGy - caseInfo.Prescription.TotalDoseGy) > 1e-6 ||
            protocol.Fractions != caseInfo.Prescription.Fractions)
        {
            notes.Add($"Prescription {caseInfo.Prescription.TotalDoseGy} Gy/{caseInfo.Prescription.Fractions} fx " +
                      $"differs from protocol {protocol.TotalDoseGy} Gy/{protocol.Fractions} fx.");
        }

        var goals = new List<ClinicalGoal>();
        foreach (var g in protocol.Goals)
        {
            var sid = Resolve(g.StructureId);
            if (sid is null) { notes.Add($"Goal {g.Id} skipped: structure '{g.StructureId}' not found in case."); continue; }
            goals.Add(g with { StructureId = sid });
        }

        var objectives = new List<Objective>();
        foreach (var o in protocol.StartingObjectives)
        {
            var sid = Resolve(o.StructureId);
            if (sid is not null) objectives.Add(o with { StructureId = sid });
        }

        return (new PlanningSpec(protocol.Id, caseInfo.Prescription, goals, notes), new ObjectiveSet(objectives));
    }
}
