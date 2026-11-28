using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using RTAgents.Core;
using RTAgents.Core.Api;
using RTAgents.Core.Contracts;

namespace RTAgents.Client;

/// <summary>Typed client for RTAgents.Server. Used by the Blazor web app and the Avalonia desktop app.</summary>
public sealed class RTAgentsApi(HttpClient http)
{
    private static readonly JsonSerializerOptions Json = RtJson.Compact;

    public Task<AuthModeResponse> GetAuthModeAsync(CancellationToken ct = default) => Get<AuthModeResponse>("api/auth-mode", ct);
    public Task<MeResponse> GetMeAsync(CancellationToken ct = default) => Get<MeResponse>("api/me", ct);
    public Task<List<JobRecord>> GetJobsAsync(CancellationToken ct = default) => Get<List<JobRecord>>("api/jobs", ct);
    public Task<JobDetail> GetJobAsync(string id, CancellationToken ct = default) => Get<JobDetail>($"api/jobs/{Esc(id)}", ct);

    public Task<List<JobEvent>> GetEventsAsync(string id, long after = 0, CancellationToken ct = default) =>
        Get<List<JobEvent>>($"api/jobs/{Esc(id)}/events?after={after}", ct);

    public Task<PlanningContext?> GetContextAsync(string id, CancellationToken ct = default) => GetOptional<PlanningContext>($"api/jobs/{Esc(id)}/context", ct);
    public Task<DvhExport?> GetDvhAsync(string id, CancellationToken ct = default) => GetOptional<DvhExport>($"api/jobs/{Esc(id)}/dvh", ct);
    public Task<string?> GetReportAsync(string id, CancellationToken ct = default) => GetText($"api/jobs/{Esc(id)}/report", ct);
    public Task<string?> GetAuditAsync(string id, CancellationToken ct = default) => GetText($"api/jobs/{Esc(id)}/audit", ct);

    /// <summary><paramref name="file"/> is the file name from <see cref="ExternalReport.File"/> (e.g. reports/round1_PCT.json).</summary>
    public Task<string?> GetReportFileAsync(string id, string file, CancellationToken ct = default) =>
        GetText($"api/jobs/{Esc(id)}/reports/{Esc(Path.GetFileName(file))}", ct);

    public async Task<JobRecord> StartJobAsync(StartJobRequest request, CancellationToken ct = default)
    {
        using var resp = await http.PostAsJsonAsync("api/jobs", request, Json, ct);
        await EnsureAsync(resp, ct);
        return (await resp.Content.ReadFromJsonAsync<JobRecord>(Json, ct))!;
    }

    /// <summary>Review decisions are expected to be refused sometimes (wrong role, four-eyes): returns the message instead of throwing.</summary>
    public async Task<ApiResult> ReviewAsync(string id, bool approve, string? comment, CancellationToken ct = default)
    {
        using var resp = await http.PostAsJsonAsync($"api/jobs/{Esc(id)}/review", new ReviewRequest(approve, comment), Json, ct);
        return await ResultAsync(resp, ct);
    }

    public Task<List<ChatMessage>> GetChatAsync(string id, CancellationToken ct = default) => Get<List<ChatMessage>>($"api/jobs/{Esc(id)}/chat", ct);

    /// <summary>Asks the read-only plan assistant. Returns its answer, or the reason it was refused (permission, identifier, no LLM).</summary>
    public async Task<(ChatMessage? Answer, ApiResult Result)> AskAsync(string id, string message, CancellationToken ct = default)
    {
        using var resp = await http.PostAsJsonAsync($"api/jobs/{Esc(id)}/chat", new AskRequest(message), Json, ct);
        if (!resp.IsSuccessStatusCode) return (null, await ResultAsync(resp, ct));
        return (await resp.Content.ReadFromJsonAsync<ChatMessage>(Json, ct), new ApiResult(true, (int)resp.StatusCode, ""));
    }

    public async Task<ApiResult> CancelAsync(string id, CancellationToken ct = default)
    {
        using var resp = await http.PostAsync($"api/jobs/{Esc(id)}/cancel", null, ct);
        return await ResultAsync(resp, ct);
    }

    private async Task<T> Get<T>(string url, CancellationToken ct)
    {
        using var resp = await http.GetAsync(url, ct);
        await EnsureAsync(resp, ct);
        return (await resp.Content.ReadFromJsonAsync<T>(Json, ct))!;
    }

    private async Task<T?> GetOptional<T>(string url, CancellationToken ct) where T : class
    {
        using var resp = await http.GetAsync(url, ct);
        if (resp.StatusCode == HttpStatusCode.NotFound) return null;
        await EnsureAsync(resp, ct);
        return await resp.Content.ReadFromJsonAsync<T>(Json, ct);
    }

    private async Task<string?> GetText(string url, CancellationToken ct)
    {
        using var resp = await http.GetAsync(url, ct);
        if (resp.StatusCode == HttpStatusCode.NotFound) return null;
        await EnsureAsync(resp, ct);
        return await resp.Content.ReadAsStringAsync(ct);
    }

    private static async Task<ApiResult> ResultAsync(HttpResponseMessage resp, CancellationToken ct)
    {
        var message = await MessageAsync(resp, ct);
        return new ApiResult(resp.IsSuccessStatusCode, (int)resp.StatusCode, message);
    }

    private static async Task EnsureAsync(HttpResponseMessage resp, CancellationToken ct)
    {
        if (resp.IsSuccessStatusCode) return;
        throw new ApiException((int)resp.StatusCode, await MessageAsync(resp, ct));
    }

    private static async Task<string> MessageAsync(HttpResponseMessage resp, CancellationToken ct)
    {
        var text = await resp.Content.ReadAsStringAsync(ct);
        try
        {
            if (JsonNode.Parse(text) is JsonObject o)
                return (o["error"] ?? o["message"] ?? o["detail"])?.ToString() ?? resp.ReasonPhrase ?? "";
        }
        catch (JsonException) { }
        return resp.StatusCode switch
        {
            HttpStatusCode.Unauthorized => "Not signed in.",
            HttpStatusCode.Forbidden => "You don't have permission for this.",
            // Never show raw server error pages (stack traces) to users.
            >= HttpStatusCode.InternalServerError => $"Server error ({(int)resp.StatusCode}). Please try again or contact support.",
            _ => string.IsNullOrWhiteSpace(text) ? resp.ReasonPhrase ?? "" : (text.Length > 300 ? text[..300] + "…" : text),
        };
    }

    private static string Esc(string s) => Uri.EscapeDataString(s);
}

public sealed record ApiResult(bool Ok, int StatusCode, string Message);

public sealed class ApiException(int statusCode, string message) : Exception(message)
{
    public int StatusCode { get; } = statusCode;
}

/// <summary>
/// Development sign-in (server Auth:Mode = Development): adds <c>X-RTAgents-User</c>/<c>X-RTAgents-Groups</c>
/// to every request. In production the browser or OS signs in with Windows credentials and this stays empty.
/// </summary>
public sealed class DevIdentity
{
    public string? User { get; set; }
    public IReadOnlyList<string> Groups { get; set; } = [];

    public void Apply(System.Net.Http.Headers.HttpRequestHeaders headers)
    {
        if (string.IsNullOrEmpty(User)) return;
        headers.Remove("X-RTAgents-User");
        headers.Remove("X-RTAgents-Groups");
        headers.Add("X-RTAgents-User", User);
        if (Groups.Count > 0) headers.Add("X-RTAgents-Groups", string.Join(",", Groups));
    }
}

public sealed class DevIdentityHandler(DevIdentity identity) : DelegatingHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        identity.Apply(request.Headers);
        return base.SendAsync(request, ct);
    }
}
