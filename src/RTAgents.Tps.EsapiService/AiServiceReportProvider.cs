using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using RTAgents.Core.Contracts;

namespace RTAgents.Tps.EsapiService;

/// <summary>
/// Runs institutional reports (PCT, DVHSummary, …) through the AIService job queue:
/// <c>POST /api/trigger/async</c> → jobId, then <c>GET /api/status/{jobId}</c> until Completed/Failed.
/// The tool's output is saved as a file in the run folder for reviewers; it is never sent to a model.
/// Report tools read the plan from the Eclipse database, which every bridge command has already saved to.
/// </summary>
public sealed class AiServiceReportProvider(
    HttpClient http, EsapiServiceSettings settings, EsapiJob job, string pseudonym,
    Func<TimeSpan, CancellationToken, Task>? delay = null) : IPlanReportProvider
{
    private readonly Func<TimeSpan, CancellationToken, Task> _delay = delay ?? Task.Delay;

    public async Task<IReadOnlyList<ExternalReport>> RunAsync(string reportDirectory, string filePrefix, CancellationToken ct)
    {
        Directory.CreateDirectory(reportDirectory);
        var results = new List<ExternalReport>();
        // One at a time: AIService runs its queue serially anyway, and report order stays predictable.
        foreach (var report in settings.Reports)
            results.Add(await RunOneAsync(report, reportDirectory, filePrefix, ct));
        return results;
    }

    private async Task<ExternalReport> RunOneAsync(ReportAction report, string dir, string prefix, CancellationToken ct)
    {
        ExternalReport Done(ExternalReportStatus s, string? file = null, string? error = null) =>
            new(report.Name, report.Action, s, file, error is null ? null : Scrub(error), DateTimeOffset.UtcNow);
        try
        {
            var jobId = await SubmitAsync(BuildPayload(report), ct);
            var deadline = DateTimeOffset.UtcNow.AddSeconds(settings.ReportTimeoutSec);
            while (true)
            {
                if (DateTimeOffset.UtcNow > deadline)
                    return Done(ExternalReportStatus.TimedOut, error: $"No result after {settings.ReportTimeoutSec}s (AIService job {jobId}).");
                await _delay(TimeSpan.FromSeconds(settings.ReportPollSec), ct);

                using var resp = await http.GetAsync($"api/status/{Uri.EscapeDataString(jobId)}", ct);
                if (resp.StatusCode == HttpStatusCode.NotFound)
                    return Done(ExternalReportStatus.Failed, error: $"AIService no longer knows job {jobId} (service restarted?). Report not produced.");
                resp.EnsureSuccessStatusCode();
                var status = JsonNode.Parse(await resp.Content.ReadAsStringAsync(ct))!.AsObject();
                switch (Get(status, "status"))
                {
                    case "Completed":
                        var file = await SaveAsync(dir, prefix, report.Action, Get(status, "result") ?? "", ct);
                        return Done(ExternalReportStatus.Completed, file);
                    case "Failed":
                        return Done(ExternalReportStatus.Failed, error: Get(status, "error") ?? "failed");
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            return Done(ExternalReportStatus.Failed, error: $"{ex.GetType().Name}: {ex.Message}");
        }
    }

    internal JsonObject BuildPayload(ReportAction report)
    {
        var payload = new JsonObject
        {
            ["action"] = report.Action,
            ["patientId"] = job.PatientId,
            ["courseId"] = job.CourseId,
            ["planId"] = job.PlanId,
        };
        foreach (var (k, v) in report.Fields) payload[k] = v;
        // Job-specific values (e.g. siteId, TemplateId for this disease site) override the settings defaults.
        if (job.ReportFields.TryGetValue(report.Action, out var overrides))
            foreach (var (k, v) in overrides) payload[k] = v;
        return payload;
    }

    private async Task<string> SubmitAsync(JsonObject payload, CancellationToken ct)
    {
        for (int attempt = 0; ; attempt++)
        {
            using var resp = await http.PostAsync("api/trigger/async", JsonContent.Create(payload), ct);
            if (resp.StatusCode == HttpStatusCode.TooManyRequests && attempt < 5)
            {
                await _delay(TimeSpan.FromSeconds(15), ct);   // AIService allows 10 trigger requests per minute
                continue;
            }
            var text = await resp.Content.ReadAsStringAsync(ct);
            if (!resp.IsSuccessStatusCode)
                throw new InvalidOperationException($"AIService rejected {payload["action"]} ({(int)resp.StatusCode}): {text}");
            var body = JsonNode.Parse(text)!.AsObject();
            return Get(body, "jobId") ?? throw new InvalidOperationException("AIService did not return a jobId.");
        }
    }

    private static async Task<string> SaveAsync(string dir, string prefix, string action, string output, CancellationToken ct)
    {
        string ext = ".txt", content = output;
        try
        {
            var node = JsonNode.Parse(output);
            if (node is JsonObject or JsonArray) { ext = ".json"; content = node.ToJsonString(new JsonSerializerOptions { WriteIndented = true }); }
        }
        catch (JsonException) { }
        var safe = new string(action.Select(c => char.IsLetterOrDigit(c) || c is '-' or '_' ? c : '_').ToArray());
        var name = $"{prefix}{safe}{ext}";
        await File.WriteAllTextAsync(Path.Combine(dir, name), content, ct);
        return Path.Combine("reports", name);
    }

    // AIService serializes with ASP.NET defaults (camelCase), but accept PascalCase too.
    private static string? Get(JsonObject o, string camel) =>
        (o[camel] ?? o[char.ToUpperInvariant(camel[0]) + camel[1..]]) is { } n ? (n is JsonValue ? n.ToString() : n.ToJsonString()) : null;

    private string Scrub(string text) => text.Replace(job.PatientId, pseudonym, StringComparison.OrdinalIgnoreCase);
}
