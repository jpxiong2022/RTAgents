using System.Text.Json;
using System.Text.Json.Serialization;
using RTAgents.Core.Domain;

namespace RTAgents.Tps.EsapiService;

/// <summary>
/// Connection settings for the AIService Eclipse bridge (<c>/api/v1/eclipse/*</c>, backed by MAITE.Agent.exe).
/// Loaded from <c>tps-settings.json</c> (git-ignored). One entry per Eclipse system, e.g. Develop and Product.
/// </summary>
public sealed class EsapiServiceSettings
{
    public const string DefaultFileName = "tps-settings.json";

    public Dictionary<string, EclipseSystem> Systems { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>RTAgents only ever modifies plans whose ID starts with this prefix (case-insensitive).</summary>
    public string PlanIdPrefix { get; set; } = "AI";

    /// <summary>MAITE.Agent command returning cumulative DVH curves (reached via the /run passthrough).</summary>
    public string DvhCurvesCommand { get; set; } = "get-dvh-curves";

    public int DoseRateMuPerMin { get; set; } = 600;

    /// <summary>Outer HTTP timeout. Must exceed the bridge's optimize timeout (1200 s by default).</summary>
    public int RequestTimeoutSec { get; set; } = 1800;

    /// <summary>Institutional reports run through the AIService job queue on every draft (e.g. PCT, DVHSummary).</summary>
    public List<ReportAction> Reports { get; set; } = [];
    public int ReportTimeoutSec { get; set; } = 1800;
    public int ReportPollSec { get; set; } = 5;

    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    public static EsapiServiceSettings Parse(string json)
    {
        var s = JsonSerializer.Deserialize<EsapiServiceSettings>(json, Options) ?? new();
        s.Systems = new Dictionary<string, EclipseSystem>(s.Systems, StringComparer.OrdinalIgnoreCase); // JSON drops the comparer
        return s;
    }

    public static EsapiServiceSettings Load(string? path = null)
    {
        path ??= DefaultFileName;
        if (!File.Exists(path))
            throw new FileNotFoundException($"TPS settings not found: {path}. Copy tps-settings.example.json and fill it in.", path);
        var s = Parse(File.ReadAllText(path));
        foreach (var sys in s.Systems.Values)
            if (string.IsNullOrWhiteSpace(sys.ApiKey) && !string.IsNullOrWhiteSpace(sys.ApiKeyEnvVar))
                sys.ApiKey = Environment.GetEnvironmentVariable(sys.ApiKeyEnvVar) ?? "";
        return s;
    }

    public EclipseSystem GetSystem(string name) =>
        Systems.TryGetValue(name, out var s) ? s
            : throw new InvalidOperationException($"Eclipse system '{name}' is not defined in {DefaultFileName} (have: {string.Join(", ", Systems.Keys)}).");
}

public sealed class EclipseSystem
{
    /// <summary>Bridge base URL, e.g. <c>https://eclipse-dev01:8080</c>. Paths <c>/api/v1/eclipse/...</c> are appended.</summary>
    public string BaseUrl { get; set; } = "";

    /// <summary>Sent as <c>X-API-Key</c>. Prefer <see cref="ApiKeyEnvVar"/> so the key is not stored in the file.</summary>
    public string ApiKey { get; set; } = "";
    public string ApiKeyEnvVar { get; set; } = "";

    /// <summary>
    /// False = read-only: any call that would change Eclipse data is refused before it is sent.
    /// Keep false for the clinical (Product) system until the workflow is validated.
    /// </summary>
    public bool AllowWrites { get; set; }
}

/// <summary>
/// One planning job: which patient/plan to work on. Contains the real patient ID, so it stays local
/// (never in <c>runs/</c>, never sent to a model). The planner creates the empty plan first — structure set,
/// prescription target and an ID starting with the RTAgents prefix — and RTAgents fills it in.
/// </summary>
public sealed class EsapiJob
{
    public string System { get; set; } = "develop";
    public string PatientId { get; set; } = "";
    public string CourseId { get; set; } = "";
    public string PlanId { get; set; } = "";

    /// <summary>Optional, for the PHI guard only (never sent to the model or written to runs/).</summary>
    public string? PatientFirstName { get; set; }
    public string? PatientLastName { get; set; }
    public DateOnly? PatientDateOfBirth { get; set; }

    public string DiseaseSite { get; set; } = "";
    public string Technique { get; set; } = "VMAT";
    public string TargetId { get; set; } = "";
    public double TotalDoseGy { get; set; }
    public int Fractions { get; set; }
    public string? ClinicalNotes { get; set; }

    public string MachineId { get; set; } = "";
    public IsocenterMm? Isocenter { get; set; }

    /// <summary>Per-action payload fields for this job, e.g. { "PCT": { "siteId": "PROSTATE" } }. Override settings defaults.</summary>
    public Dictionary<string, Dictionary<string, string>> ReportFields { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    [JsonIgnore] public Prescription Prescription => new(TargetId, TotalDoseGy, Fractions);

    public static EsapiJob Load(string path)
    {
        var job = JsonSerializer.Deserialize<EsapiJob>(File.ReadAllText(path), new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            ReadCommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true,
        }) ?? throw new InvalidDataException($"Empty job file {path}.");
        job.ReportFields = new(job.ReportFields, StringComparer.OrdinalIgnoreCase); // JSON drops the comparer
        job.Validate();
        return job;
    }

    public void Validate()
    {
        var missing = new List<string>();
        if (string.IsNullOrWhiteSpace(PatientId)) missing.Add("patientId");
        if (string.IsNullOrWhiteSpace(CourseId)) missing.Add("courseId");
        if (string.IsNullOrWhiteSpace(PlanId)) missing.Add("planId");
        if (string.IsNullOrWhiteSpace(TargetId)) missing.Add("targetId");
        if (TotalDoseGy <= 0) missing.Add("totalDoseGy");
        if (Fractions <= 0) missing.Add("fractions");
        if (string.IsNullOrWhiteSpace(MachineId)) missing.Add("machineId");
        if (Isocenter is null) missing.Add("isocenter");
        if (missing.Count > 0) throw new InvalidDataException("Job file is missing: " + string.Join(", ", missing));
    }
}

public sealed record IsocenterMm(double X, double Y, double Z);

/// <summary>One AIService action (a key of its <c>ActionCommands</c>). Fields are added to the payload as-is.</summary>
public sealed class ReportAction
{
    public string Name { get; set; } = "";
    public string Action { get; set; } = "";
    public Dictionary<string, string> Fields { get; set; } = new();
}
