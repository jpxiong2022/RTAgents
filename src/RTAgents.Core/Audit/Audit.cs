using System.Text.Json;

namespace RTAgents.Core.Audit;

/// <summary>One audit record: LLM call, tool call, TPS mutation, phase change, human action.</summary>
public sealed record AuditEvent(
    DateTimeOffset Timestamp,
    string JobId,
    string Kind,
    string Actor,
    object? Data);

public interface IAuditSink
{
    Task WriteAsync(AuditEvent evt, CancellationToken ct = default);
}

public sealed class NullAuditSink : IAuditSink
{
    public static NullAuditSink Instance { get; } = new();
    public Task WriteAsync(AuditEvent evt, CancellationToken ct = default) => Task.CompletedTask;
}

/// <summary>Append-only JSON Lines audit log (one file per job). Thread-safe.</summary>
public sealed class JsonlAuditSink(string path) : IAuditSink
{
    private readonly SemaphoreSlim _lock = new(1, 1);

    public async Task WriteAsync(AuditEvent evt, CancellationToken ct = default)
    {
        var line = JsonSerializer.Serialize(evt, RtJson.Compact) + Environment.NewLine;
        await _lock.WaitAsync(ct);
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
            await File.AppendAllTextAsync(path, line, ct);
        }
        finally { _lock.Release(); }
    }
}

public static class AuditExtensions
{
    public static Task LogAsync(this IAuditSink sink, string jobId, string kind, string actor, object? data = null,
        CancellationToken ct = default) =>
        sink.WriteAsync(new AuditEvent(DateTimeOffset.UtcNow, jobId, kind, actor, data), ct);
}
