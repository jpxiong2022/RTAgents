using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using RTAgents.Tps.Abstractions;

namespace RTAgents.Tps.EsapiService;

/// <summary>
/// Thin HTTP client for the AIService Eclipse bridge. Every response is JSON from MAITE.Agent.exe;
/// failures arrive as non-2xx with <c>{"detail": "..."}</c> and become <see cref="TpsException"/>.
/// <para>
/// Error text from the service can mention the patient ID (e.g. "Patient 'X' is busy"); it is replaced
/// with the pseudonym here, because tool errors are shown to the LLM agents.
/// </para>
/// </summary>
public sealed class MaiteClient
{
    private readonly HttpClient _http;
    private readonly string _patientId;
    private readonly string _pseudonym;

    public MaiteClient(HttpClient http, string patientId, string pseudonym)
    {
        _http = http;
        _patientId = patientId;
        _pseudonym = pseudonym;
    }

    public static HttpClient CreateHttpClient(EclipseSystem system, int timeoutSec, HttpMessageHandler? handler = null)
    {
        if (string.IsNullOrWhiteSpace(system.BaseUrl)) throw new InvalidOperationException("Eclipse system baseUrl is not set.");
        var http = handler is null ? new HttpClient() : new HttpClient(handler);
        http.BaseAddress = new Uri(system.BaseUrl.TrimEnd('/') + "/");
        http.Timeout = TimeSpan.FromSeconds(timeoutSec);
        if (!string.IsNullOrEmpty(system.ApiKey)) http.DefaultRequestHeaders.Add("X-API-Key", system.ApiKey);
        return http;
    }

    public Task<JsonObject> GetAsync(string path, CancellationToken ct) =>
        SendAsync(new HttpRequestMessage(HttpMethod.Get, Rel(path)), path, ct);

    public Task<JsonObject> PostAsync(string path, object body, CancellationToken ct) =>
        SendAsync(new HttpRequestMessage(HttpMethod.Post, Rel(path)) { Content = JsonContent.Create(body) }, path, ct);

    /// <summary>Generic passthrough for MAITE.Agent commands that have no typed route.</summary>
    public Task<JsonObject> RunAsync(string command, IEnumerable<string> args, CancellationToken ct) =>
        PostAsync("run", new { command, patient_id = _patientId, args = args.ToArray() }, ct);

    public string PatientPath(string rest) => $"patients/{Uri.EscapeDataString(_patientId)}/{rest}";

    private static string Rel(string path) => "api/v1/eclipse/" + path.TrimStart('/');

    private async Task<JsonObject> SendAsync(HttpRequestMessage req, string path, CancellationToken ct)
    {
        using var _ = req;
        HttpResponseMessage resp;
        try { resp = await _http.SendAsync(req, ct); }
        catch (HttpRequestException ex) { throw new TpsException($"Eclipse service unreachable ({Command(path)}): {Scrub(ex.Message)}"); }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested) { throw new TpsException($"Eclipse service timed out ({Command(path)})."); }

        using (resp)
        {
            var text = await resp.Content.ReadAsStringAsync(ct);
            JsonNode? node = null;
            try { node = string.IsNullOrWhiteSpace(text) ? null : JsonNode.Parse(text); } catch (JsonException) { }

            if (!resp.IsSuccessStatusCode)
            {
                var detail = node?["detail"]?.ToString() ?? node?["message"]?.ToString() ?? resp.ReasonPhrase ?? "";
                var hint = resp.StatusCode switch
                {
                    HttpStatusCode.Unauthorized => " Check the API key for this system.",
                    HttpStatusCode.Conflict => " The patient is open in another Eclipse command; retry later.",
                    HttpStatusCode.GatewayTimeout => " The Eclipse command timed out on the server.",
                    HttpStatusCode.ServiceUnavailable => " ESAPI / MAITE.Agent is not available on the server.",
                    _ => "",
                };
                throw new TpsException($"Eclipse {Command(path)} failed ({(int)resp.StatusCode}): {Scrub(detail)}.{hint}");
            }
            if (node is not JsonObject obj)
                throw new TpsException($"Eclipse {Command(path)} returned a non-object response.");
            if (obj["status"]?.ToString() is "error")
                throw new TpsException($"Eclipse {Command(path)} failed: {Scrub(obj["message"]?.ToString() ?? "error")}");
            return obj;
        }
    }

    // Request paths can contain the patient ID (patients/{id}/...); scrub them like any other error text.
    private string Command(string path) => Scrub(path.Split('?')[0]);

    internal string Scrub(string text) =>
        string.IsNullOrEmpty(_patientId) ? text : text.Replace(_patientId, _pseudonym, StringComparison.OrdinalIgnoreCase);
}
