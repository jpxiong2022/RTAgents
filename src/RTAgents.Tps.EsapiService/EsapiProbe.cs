using System.Text.Json;
using System.Text.Json.Nodes;

namespace RTAgents.Tps.EsapiService;

/// <summary>
/// Read-only connectivity and format check against a real Eclipse system. Calls only RO commands, saves the raw
/// responses to a local file (they contain the real patient ID — keep the file local), and reports whether
/// RTAgents could parse each one. Run it once per system before the first planning job.
/// </summary>
public static class EsapiProbe
{
    public sealed record Step(string Name, bool Ok, string Note);

    public static async Task<IReadOnlyList<Step>> RunAsync(MaiteClient client, EsapiServiceSettings settings, EsapiJob job,
        string rawOutputPath, CancellationToken ct = default)
    {
        var raw = new JsonObject();
        var steps = new List<Step>();
        var planPath = client.PatientPath($"plans/{Uri.EscapeDataString(job.PlanId)}/");
        string[] structureIds = [];

        async Task Try(string name, Func<Task<JsonObject>> call, Func<JsonObject, string> check)
        {
            try
            {
                var resp = await call();
                raw[name] = resp.DeepClone();
                steps.Add(new Step(name, true, check(resp)));
            }
            catch (Exception ex)
            {
                raw[name] = new JsonObject { ["error"] = ex.Message };
                steps.Add(new Step(name, false, ex.Message));
            }
        }

        await Try("health", () => client.GetAsync("../health/detailed", ct), r => $"status={r["status"]}");
        await Try("list-structures", () => client.GetAsync(client.PatientPath("structures"), ct), r =>
        {
            structureIds = r["structures"]?.AsArray().Select(s => s!["id"]!.ToString()).ToArray() ?? [];
            return $"{structureIds.Length} structures; target '{job.TargetId}' {(structureIds.Contains(job.TargetId, StringComparer.OrdinalIgnoreCase) ? "found" : "NOT FOUND")}";
        });
        await Try("get-beams", () => client.GetAsync(planPath + "beams", ct), r => "ok");
        await Try(settings.DvhCurvesCommand, () => client.RunAsync(settings.DvhCurvesCommand,
                [job.PatientId, job.PlanId, JsonSerializer.Serialize(structureIds.Take(5))], ct),
            r => $"parsed {MaiteFormats.ParseDvhCurves(r).Count} curves");
        await Try("mu-summary", () => client.GetAsync(planPath + "mu-summary", ct), r => $"total MU {MaiteFormats.ParseTotalMu(r):F0}");
        await Try("dmax-location", () => client.GetAsync(planPath + "dmax-location", ct), r =>
        {
            var (d, s) = MaiteFormats.ParseDmax(r);
            return $"Dmax {d:F2} Gy in '{s}'";
        });
        await Try("get-plan-objectives", () => client.RunAsync("get-plan-objectives", [job.PatientId, job.PlanId], ct),
            r => "raw saved (objective field names confirm the set-objectives format)");

        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(rawOutputPath))!);
        await File.WriteAllTextAsync(rawOutputPath, raw.ToJsonString(new JsonSerializerOptions { WriteIndented = true }), ct);
        return steps;
    }
}
