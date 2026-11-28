using System.Globalization;
using System.Text.RegularExpressions;

namespace RTAgents.Core.Domain;

/// <summary>
/// A cumulative DVH represented by per-voxel dose samples (equal-volume voxels).
/// Real TPS backends can build this from their DVH curves by resampling.
/// </summary>
public sealed class DvhCurve
{
    private readonly double[] _sortedDesc;

    public DvhCurve(string structureId, IEnumerable<double> voxelDosesGy)
    {
        StructureId = structureId;
        _sortedDesc = voxelDosesGy.OrderByDescending(d => d).ToArray();
        if (_sortedDesc.Length == 0)
            throw new ArgumentException($"Structure '{structureId}' has no voxels.", nameof(voxelDosesGy));
    }

    /// <summary>
    /// Builds a curve from a cumulative DVH as reported by a TPS: (dose Gy, % volume receiving at least that dose).
    /// The curve is resampled into <paramref name="samples"/> equal-volume dose samples, so every metric
    /// (Dx%, VxGy, mean, max) is computed the same way as for simulator voxel doses.
    /// </summary>
    public static DvhCurve FromCumulative(string structureId, IEnumerable<(double DoseGy, double VolumePercent)> points, int samples = 2000)
    {
        var pts = points.Where(p => double.IsFinite(p.DoseGy) && double.IsFinite(p.VolumePercent))
                        .OrderBy(p => p.DoseGy).ToArray();
        if (pts.Length < 2) throw new ArgumentException($"Structure '{structureId}': cumulative DVH needs at least 2 points.", nameof(points));

        var doses = new double[samples];
        for (int i = 0; i < samples; i++)
        {
            // Volume level, from hottest (≈0%) to coldest (≈100%).
            double v = 100.0 * (i + 0.5) / samples;
            doses[i] = DoseWhereVolumeFallsTo(pts, v);
        }
        return new DvhCurve(structureId, doses);
    }

    private static double DoseWhereVolumeFallsTo((double D, double V)[] pts, double v)
    {
        if (v >= pts[0].V) return pts[0].D;
        if (v <= pts[^1].V) return pts[^1].D;
        for (int k = 0; k < pts.Length - 1; k++)
        {
            var (d0, v0) = pts[k];
            var (d1, v1) = pts[k + 1];
            if (v0 >= v && v >= v1)
                return v0 == v1 ? d1 : d0 + (v0 - v) / (v0 - v1) * (d1 - d0);
        }
        return pts[^1].D;
    }

    public string StructureId { get; }
    public int VoxelCount => _sortedDesc.Length;
    public double MaxGy => _sortedDesc[0];
    public double MinGy => _sortedDesc[^1];
    public double MeanGy => _sortedDesc.Average();

    /// <summary>D{x}% : minimum dose received by the hottest x% of the volume.</summary>
    public double DoseAtVolumePercent(double volumePercent)
    {
        if (volumePercent is < 0 or > 100) throw new ArgumentOutOfRangeException(nameof(volumePercent));
        if (volumePercent == 0) return MaxGy;
        int idx = (int)Math.Ceiling(volumePercent / 100.0 * _sortedDesc.Length) - 1;
        return _sortedDesc[Math.Clamp(idx, 0, _sortedDesc.Length - 1)];
    }

    /// <summary>V{x}Gy : percent of the volume receiving at least <paramref name="doseGy"/>.</summary>
    public double VolumePercentAtDose(double doseGy)
    {
        int count = 0;
        foreach (var d in _sortedDesc)
        {
            if (d >= doseGy) count++;
            else break;
        }
        return 100.0 * count / _sortedDesc.Length;
    }

    public double Evaluate(DvhMetric metric) => metric.Kind switch
    {
        DvhMetricKind.DoseAtVolume => DoseAtVolumePercent(metric.Parameter!.Value),
        DvhMetricKind.VolumeAtDose => VolumePercentAtDose(metric.Parameter!.Value),
        DvhMetricKind.Max => MaxGy,
        DvhMetricKind.Min => MinGy,
        DvhMetricKind.Mean => MeanGy,
        _ => throw new NotSupportedException(metric.Kind.ToString()),
    };
}

public enum DvhMetricKind { DoseAtVolume, VolumeAtDose, Max, Min, Mean }

/// <summary>
/// Parsed DVH metric. Supported syntax: "D95%", "D2%", "V65Gy", "Dmax", "Dmin", "Dmean".
/// Dose results are in Gy; V-metrics return percent volume.
/// </summary>
public sealed partial record DvhMetric(DvhMetricKind Kind, double? Parameter, string Text)
{
    [GeneratedRegex(@"^D(?<v>\d+(\.\d+)?)%$", RegexOptions.IgnoreCase)]
    private static partial Regex DoseAtVolumeRx();

    [GeneratedRegex(@"^V(?<d>\d+(\.\d+)?)Gy$", RegexOptions.IgnoreCase)]
    private static partial Regex VolumeAtDoseRx();

    public string ResultUnit => Kind == DvhMetricKind.VolumeAtDose ? "%" : "Gy";

    public static DvhMetric Parse(string text)
    {
        var t = text.Trim();
        switch (t.ToLowerInvariant())
        {
            case "dmax": return new(DvhMetricKind.Max, null, t);
            case "dmin": return new(DvhMetricKind.Min, null, t);
            case "dmean": return new(DvhMetricKind.Mean, null, t);
        }
        var m = DoseAtVolumeRx().Match(t);
        if (m.Success) return new(DvhMetricKind.DoseAtVolume, double.Parse(m.Groups["v"].Value, CultureInfo.InvariantCulture), t);
        m = VolumeAtDoseRx().Match(t);
        if (m.Success) return new(DvhMetricKind.VolumeAtDose, double.Parse(m.Groups["d"].Value, CultureInfo.InvariantCulture), t);
        throw new FormatException($"Unsupported DVH metric '{text}'. Use D<x>%, V<x>Gy, Dmax, Dmin or Dmean.");
    }

    public static bool TryParse(string text, out DvhMetric? metric)
    {
        try { metric = Parse(text); return true; }
        catch (FormatException) { metric = null; return false; }
    }
}
