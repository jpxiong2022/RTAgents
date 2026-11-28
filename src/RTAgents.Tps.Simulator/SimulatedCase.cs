using RTAgents.Core.Domain;

namespace RTAgents.Tps.Simulator;

/// <summary>
/// One equal-volume voxel of the synthetic patient.
/// <see cref="DistToTargetCm"/> is the distance to the target surface (&lt;= 0 means inside the target).
/// <see cref="OrganIndex"/> is the OAR this voxel belongs to, or -1 for unassigned normal tissue / pure target.
/// </summary>
internal readonly record struct Voxel(bool InTarget, int OrganIndex, double DistToTargetCm, double Noise);

internal sealed record OrganSpec(string Name, int VoxelCount, double OverlapFraction, double MinDistCm, double MaxDistCm);

/// <summary>
/// A synthetic patient: a pool of voxels plus named structures as voxel index sets.
/// Not a dose engine — a deliberately simple surrogate that reproduces the trade-offs a planner
/// faces (OAR sparing vs. target coverage vs. hot spots vs. MU) so agents can be developed and tested
/// without a clinical TPS. See <see cref="SimulatorTpsSession"/> for the dose model.
/// </summary>
public sealed class SimulatedCase
{
    internal const double VoxelCc = 0.1;

    internal SimulatedCase(CaseInfo info, Voxel[] voxels, List<string> organNames,
        Dictionary<string, (StructureRole Role, int[] Voxels, bool Clinician)> structures)
    {
        Info = info;
        Voxels = voxels;
        OrganNames = organNames;
        Structures = structures;
    }

    public CaseInfo Info { get; }
    internal Voxel[] Voxels { get; }
    internal List<string> OrganNames { get; }
    internal Dictionary<string, (StructureRole Role, int[] Voxels, bool Clinician)> Structures { get; }

    /// <summary>
    /// Synthetic prostate case, 70 Gy / 28 fx, with deliberately non-standard structure names
    /// so the Intake agent has something to normalize.
    /// </summary>
    public static SimulatedCase Prostate(string jobId, int seed = 42)
    {
        var rng = new Random(seed);
        const int targetVoxels = 1200; // 120 cc
        var organs = new List<OrganSpec>
        {
            new("RECTUM",       700, 0.09, 0.0, 3.0),
            new("bladder",     2000, 0.05, 0.0, 5.0),
            new("FemHead_Lt",   500, 0.00, 2.5, 6.0),
            new("FemHead_Rt",   500, 0.00, 2.5, 6.0),
            new("Penile_Bulb",   40, 0.00, 0.5, 2.5),
        };

        var voxels = new List<Voxel>();
        var targetIdx = new List<int>();
        var organIdx = organs.Select(_ => new List<int>()).ToList();

        // Pure target voxels (overlap voxels are added with their organ).
        int overlapTotal = organs.Sum(o => (int)Math.Round(o.VoxelCount * o.OverlapFraction));
        for (int i = 0; i < targetVoxels - overlapTotal; i++)
        {
            targetIdx.Add(voxels.Count);
            voxels.Add(new Voxel(true, -1, -rng.NextDouble() * 2.0, Gaussian(rng)));
        }

        for (int k = 0; k < organs.Count; k++)
        {
            var o = organs[k];
            int nOverlap = (int)Math.Round(o.VoxelCount * o.OverlapFraction);
            for (int i = 0; i < o.VoxelCount; i++)
            {
                bool overlap = i < nOverlap;
                double d = overlap ? -rng.NextDouble() * 0.5 : o.MinDistCm + rng.NextDouble() * (o.MaxDistCm - o.MinDistCm);
                int idx = voxels.Count;
                voxels.Add(new Voxel(overlap, k, d, Gaussian(rng)));
                organIdx[k].Add(idx);
                if (overlap) targetIdx.Add(idx);
            }
        }

        // Unassigned normal tissue inside the body contour.
        for (int i = 0; i < 20000; i++)
            voxels.Add(new Voxel(false, -1, 0.01 + rng.NextDouble() * 15.0, Gaussian(rng)));

        var structures = new Dictionary<string, (StructureRole, int[], bool)>(StringComparer.OrdinalIgnoreCase)
        {
            ["PTV_7000"] = (StructureRole.Target, targetIdx.ToArray(), true),
            ["BODY"] = (StructureRole.External, Enumerable.Range(0, voxels.Count).ToArray(), true),
        };
        for (int k = 0; k < organs.Count; k++)
            structures[organs[k].Name] = (StructureRole.Organ, organIdx[k].ToArray(), true);

        var info = new CaseInfo(jobId, "Prostate", "VMAT", new Prescription("PTV_7000", 70.0, 28),
            "Intact prostate, definitive RT. No prior pelvic radiation. Hip prostheses: none.");

        return new SimulatedCase(info, voxels.ToArray(), organs.Select(o => o.Name).ToList(), structures);
    }

    private static double Gaussian(Random rng)
    {
        double u1 = 1.0 - rng.NextDouble(), u2 = rng.NextDouble();
        return Math.Sqrt(-2.0 * Math.Log(u1)) * Math.Cos(2.0 * Math.PI * u2);
    }
}
