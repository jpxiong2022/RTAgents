using System.Globalization;
using System.Text.Json.Nodes;
using RTAgents.Core.Domain;
using RTAgents.Tps.Abstractions;

namespace RTAgents.Tps.EsapiService;

/// <summary>
/// Every place where RTAgents depends on a MAITE.Agent wire format, in one file.
/// <para><b>Verified</b> against the maite-eclipse schemas/tests: list-structures, structure tools, add-arc-beam,
/// optimize, calc-dose, get-dmax-location.</para>
/// <para><b>Assumed</b> (no schema available; parsed tolerantly — confirm with <c>--probe</c> on Develop):
/// get-dvh-curves arguments and output, the set-objectives ObjectiveSpec fields for volume and priority,
/// and the get-mu-summary output.</para>
/// </summary>
public static class MaiteFormats
{
    // ---- list-structures (verified) --------------------------------------------------------------

    public static StructureRole RoleFromDicomType(string dicomType, string id) => dicomType.Trim().ToUpperInvariant() switch
    {
        "PTV" or "CTV" or "GTV" => StructureRole.Target,
        "EXTERNAL" or "BODY" => StructureRole.External,
        "CONTROL" or "AVOIDANCE" or "SUPPORT" or "MARKER" or "FIXATION" => StructureRole.Helper,
        _ when id.StartsWith('z') => StructureRole.Helper,
        _ => StructureRole.Organ,
    };

    // ---- set-objectives (spec partly assumed) ----------------------------------------------------

    /// <summary>
    /// ObjectiveSpec as passed through to MAITE.Agent. "structure", "type", "doseCGy" are confirmed by the
    /// maite-eclipse tests; "volume" (percent) and "priority" are assumed names.
    /// </summary>
    public static object ToObjectiveSpec(Objective o) => o.Kind switch
    {
        ObjectiveKind.Mean => new { structure = o.StructureId, type = "mean", doseCGy = Cgy(o.DoseGy), priority = o.Priority },
        _ => new
        {
            structure = o.StructureId,
            type = o.Kind == ObjectiveKind.Upper ? "upper" : "lower",
            doseCGy = Cgy(o.DoseGy),
            volume = o.VolumePercent,
            priority = o.Priority,
        },
    };

    private static double Cgy(double gy) => Math.Round(gy * 100.0, 1);

    // ---- get-dvh-curves (assumed; tolerant) ------------------------------------------------------

    /// <summary>
    /// Accepts the shapes a DVH command plausibly returns:
    /// <c>{"curves"|"dvh"|"dvhs"|"structures"|"data": {"PTV": POINTS, ...}}</c> or a list of
    /// <c>{"id"|"structure"|"structure_id": "PTV", "points"|"curve"|"dvh"|"data": POINTS}</c>.
    /// POINTS is a list of <c>[dose, volume]</c> pairs or objects with dose (<c>dose_gy</c>, <c>dose_cgy</c>,
    /// <c>doseGy</c>, <c>doseCGy</c>, <c>dose</c>) and volume (<c>volume_pct</c>, <c>volume_percent</c>,
    /// <c>volume</c>, <c>vol</c>). Units: a "cgy" key name, or a top-level "dose_unit"/"unit" of cGy, means cGy;
    /// otherwise Gy. Relative volume is expected; if the largest volume is ≤ 1.0 it is treated as a fraction.
    /// </summary>
    public static Dictionary<string, DvhCurve> ParseDvhCurves(JsonObject response)
    {
        bool topCgy = IsCgy(response["dose_unit"]?.ToString() ?? response["unit"]?.ToString() ?? response["doseUnit"]?.ToString());
        var result = new Dictionary<string, DvhCurve>(StringComparer.OrdinalIgnoreCase);

        JsonNode? container = null;
        foreach (var key in new[] { "curves", "dvh", "dvhs", "structures", "data", "results" })
            if (response[key] is { } n) { container = n; break; }
        if (container is null) throw new TpsException("DVH response has no curves (expected 'curves', 'dvh', 'structures' or 'data').");

        if (container is JsonObject byName)
        {
            foreach (var (id, pts) in byName)
                if (pts is not null) result[id] = ToCurve(id, PointsOf(pts), topCgy);
        }
        else if (container is JsonArray list)
        {
            foreach (var item in list.OfType<JsonObject>())
            {
                var id = (item["id"] ?? item["structure"] ?? item["structure_id"] ?? item["structureId"])?.ToString()
                         ?? throw new TpsException("DVH entry without a structure id.");
                bool cgy = topCgy || IsCgy(item["dose_unit"]?.ToString() ?? item["unit"]?.ToString());
                var pts = item["points"] ?? item["curve"] ?? item["dvh"] ?? item["data"]
                          ?? throw new TpsException($"DVH entry '{id}' has no points.");
                result[id] = ToCurve(id, pts, cgy);
            }
        }
        return result;
    }

    private static JsonNode PointsOf(JsonNode n) =>
        n is JsonObject o && (o["points"] ?? o["curve"] ?? o["data"]) is { } inner ? inner : n;

    private static DvhCurve ToCurve(string id, JsonNode pointsNode, bool cgy)
    {
        if (pointsNode is not JsonArray arr) throw new TpsException($"DVH '{id}': points must be a list.");
        var pts = new List<(double Dose, double Vol, bool KeyCgy)>();
        foreach (var p in arr)
        {
            switch (p)
            {
                case JsonArray pair when pair.Count >= 2:
                    pts.Add((Num(pair[0]), Num(pair[1]), false));
                    break;
                case JsonObject o:
                    var (doseKey, dose) = First(o, "dose_gy", "doseGy", "dose_cgy", "doseCGy", "doseCgy", "dose");
                    var (_, vol) = First(o, "volume_pct", "volume_percent", "volumePercent", "volume", "vol");
                    pts.Add((dose, vol, doseKey.Contains("cgy", StringComparison.OrdinalIgnoreCase)));
                    break;
                default:
                    throw new TpsException($"DVH '{id}': unrecognized point format.");
            }
        }
        if (pts.Count < 2) throw new TpsException($"DVH '{id}' has fewer than 2 points (empty structure or no dose?).");
        double volScale = pts.Max(p => p.Vol) <= 1.0 + 1e-9 ? 100.0 : 1.0;
        return DvhCurve.FromCumulative(id, pts.Select(p => ((cgy || p.KeyCgy) ? p.Dose / 100.0 : p.Dose, p.Vol * volScale)));
    }

    // ---- get-mu-summary (assumed; tolerant) ------------------------------------------------------

    /// <summary>Total MU per fraction: a total field if present, else the sum of per-beam MU.</summary>
    public static double ParseTotalMu(JsonObject response)
    {
        foreach (var key in new[] { "total_mu", "totalMU", "totalMu", "total", "mu_total" })
            if (response[key] is { } t) return Num(t);
        foreach (var key in new[] { "beams", "fields" })
            if (response[key] is JsonArray beams)
            {
                double sum = 0;
                foreach (var b in beams.OfType<JsonObject>())
                {
                    var (k, mu) = First(b, "mu", "MU", "meterset", "monitor_units");
                    if (k.Length > 0 && !(b["is_setup"]?.GetValue<bool>() ?? b["isSetupField"]?.GetValue<bool>() ?? false)) sum += mu;
                }
                return sum;
            }
        throw new TpsException("MU summary has no total or per-beam MU.");
    }

    // ---- get-dmax-location (verified) ------------------------------------------------------------

    public static (double DoseGy, string Structure) ParseDmax(JsonObject response)
    {
        double dose = response["dose_gy"] is { } g ? Num(g)
                    : response["dose_cgy"] is { } c ? Num(c) / 100.0
                    : throw new TpsException("Dmax response has no dose_gy.");
        return (dose, response["in_structure"]?.ToString() ?? "");
    }

    // ---- helpers ---------------------------------------------------------------------------------

    private static bool IsCgy(string? unit) => unit is not null && unit.Trim().Equals("cGy", StringComparison.OrdinalIgnoreCase);

    private static (string Key, double Value) First(JsonObject o, params string[] keys)
    {
        foreach (var k in keys)
            if (o[k] is { } v) return (k, Num(v));
        return ("", double.NaN);
    }

    private static double Num(JsonNode? n) => n switch
    {
        JsonValue v when v.TryGetValue<double>(out var d) => d,
        JsonValue v when double.TryParse(v.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var d) => d,
        _ => double.NaN,
    };
}
