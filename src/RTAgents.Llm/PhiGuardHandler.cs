using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using RTAgents.Core.Audit;
using RTAgents.Core.Privacy;

namespace RTAgents.Llm;

/// <summary>
/// HTTP handler under every LLM SDK client (Anthropic and OpenAI-compatible). It sees the exact bytes about
/// to be sent, after the SDK has built the request, so nothing reaches a model provider without being scanned —
/// whichever agent, tool result or prompt produced it.
/// On a finding it logs a <c>phi.blocked</c> audit event (kind only, never the value) and throws
/// <see cref="PhiLeakException"/>; the request is not sent.
/// </summary>
public sealed class PhiGuardHandler(PhiGuard guard, IAuditSink audit, string jobId, HttpMessageHandler inner)
    : DelegatingHandler(inner)
{
    // Opaque SDK fields: tool-call ids and thinking signatures are provider-generated, may contain digit runs,
    // and never carry patient data.
    private static readonly HashSet<string> SkippedKeys = new(StringComparer.Ordinal)
        { "id", "tool_use_id", "tool_call_id", "call_id", "signature", "encrypted_content" };

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        if (request.Content is { } content)
        {
            var bytes = await content.ReadAsByteArrayAsync(ct);
            var finding = ScanBody(bytes, content.Headers.ContentType);
            if (finding is not null)
            {
                var destination = request.RequestUri?.Host ?? "the model provider";
                await audit.LogAsync(jobId, "phi.blocked", "PhiGuard", new { finding.Kind, destination }, ct);
                throw new PhiLeakException(finding.Kind, destination);
            }
            // The SDK's content stream was consumed by the read; send an identical buffered copy.
            var copy = new ByteArrayContent(bytes);
            foreach (var h in content.Headers) copy.Headers.TryAddWithoutValidation(h.Key, h.Value);
            request.Content = copy;
        }
        return await base.SendAsync(request, ct);
    }

    /// <summary>JSON bodies: every string value (decoded, so "é" escapes can't hide a name). Otherwise raw text.</summary>
    public PhiFinding? ScanBody(byte[] body, MediaTypeHeaderValue? contentType = null)
    {
        if (body.Length == 0) return null;
        try
        {
            using var doc = JsonDocument.Parse(body);
            return ScanElement(doc.RootElement);
        }
        catch (JsonException)
        {
            return guard.Scan(Encoding.UTF8.GetString(body));
        }
    }

    private PhiFinding? ScanElement(JsonElement e)
    {
        switch (e.ValueKind)
        {
            case JsonValueKind.String:
                return guard.Scan(e.GetString()!);
            case JsonValueKind.Number:
                return guard.Scan(e.GetRawText()); // an MRN sent as a bare JSON number
            case JsonValueKind.Array:
                foreach (var item in e.EnumerateArray())
                    if (ScanElement(item) is { } f) return f;
                return null;
            case JsonValueKind.Object:
                foreach (var p in e.EnumerateObject())
                {
                    if (SkippedKeys.Contains(p.Name) && p.Value.ValueKind == JsonValueKind.String) continue;
                    if (guard.Scan(p.Name) is { } keyFinding) return keyFinding;
                    if (ScanElement(p.Value) is { } f) return f;
                }
                return null;
            default:
                return null;
        }
    }
}
