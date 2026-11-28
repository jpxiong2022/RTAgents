using System.Text.Json;
using Microsoft.Data.Sqlite;
using RTAgents.Core.Api;

namespace RTAgents.Server.Jobs;

/// <summary>
/// Durable job state in SQLite: jobs, their progress events and every review decision (who, what, when).
/// Planning artifacts (report.md, context.json, audit.jsonl, reports/) stay in each job's run directory.
/// </summary>
public sealed class JobStore
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly string _connectionString;

    public JobStore(string databasePath)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(databasePath))!);
        _connectionString = new SqliteConnectionStringBuilder { DataSource = databasePath, Cache = SqliteCacheMode.Shared }.ToString();
        using var c = Open();
        Exec(c, """
            PRAGMA journal_mode=WAL;
            CREATE TABLE IF NOT EXISTS jobs(
              id TEXT PRIMARY KEY, label TEXT NOT NULL, created_by TEXT NOT NULL, created_utc TEXT NOT NULL, updated_utc TEXT NOT NULL,
              status TEXT NOT NULL, phase TEXT NOT NULL, mode TEXT NOT NULL, tps TEXT NOT NULL,
              pending_review TEXT NULL, failure_reason TEXT NULL, run_directory TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS events(
              id INTEGER PRIMARY KEY AUTOINCREMENT, job_id TEXT NOT NULL, utc TEXT NOT NULL, kind TEXT NOT NULL, actor TEXT NOT NULL, message TEXT NOT NULL);
            CREATE INDEX IF NOT EXISTS ix_events_job ON events(job_id, id);
            CREATE TABLE IF NOT EXISTS chat(
              id INTEGER PRIMARY KEY AUTOINCREMENT, job_id TEXT NOT NULL, role TEXT NOT NULL, author TEXT NOT NULL, text TEXT NOT NULL,
              iterations TEXT NOT NULL, suggestion TEXT NULL, utc TEXT NOT NULL);
            CREATE INDEX IF NOT EXISTS ix_chat_job ON chat(job_id, id);
            CREATE TABLE IF NOT EXISTS reviews(
              job_id TEXT NOT NULL, round INTEGER NOT NULL, kind TEXT NOT NULL, step INTEGER NOT NULL, role TEXT NULL,
              user TEXT NOT NULL, approved INTEGER NOT NULL, comment TEXT NULL, utc TEXT NOT NULL);
            """);
    }

    public void Insert(JobRecord j)
    {
        using var c = Open();
        Exec(c, """
            INSERT INTO jobs(id,label,created_by,created_utc,updated_utc,status,phase,mode,tps,pending_review,failure_reason,run_directory)
            VALUES($id,$label,$by,$created,$updated,$status,$phase,$mode,$tps,NULL,NULL,$dir)
            """, ("$id", j.Id), ("$label", j.Label), ("$by", j.CreatedBy), ("$created", j.CreatedUtc.ToString("O")),
            ("$updated", j.UpdatedUtc.ToString("O")), ("$status", j.Status.ToString()), ("$phase", j.Phase),
            ("$mode", j.Mode), ("$tps", j.Tps), ("$dir", j.RunDirectory));
    }

    public void Update(string id, JobStatus? status = null, string? phase = null, PendingReview? pending = null,
        bool clearPending = false, string? failure = null)
    {
        using var c = Open();
        Exec(c, """
            UPDATE jobs SET updated_utc=$u,
              status=COALESCE($status,status), phase=COALESCE($phase,phase),
              pending_review=CASE WHEN $clear=1 THEN NULL WHEN $pending IS NOT NULL THEN $pending ELSE pending_review END,
              failure_reason=COALESCE($failure,failure_reason)
            WHERE id=$id
            """, ("$id", id), ("$u", DateTimeOffset.UtcNow.ToString("O")), ("$status", status?.ToString()), ("$phase", phase),
            ("$pending", pending is null ? null : JsonSerializer.Serialize(pending, Json)), ("$clear", clearPending ? 1 : 0),
            ("$failure", failure));
    }

    public JobRecord? Get(string id) => Query("SELECT * FROM jobs WHERE id=$id", ("$id", id)).FirstOrDefault();

    public IReadOnlyList<JobRecord> List(int limit = 200) => Query("SELECT * FROM jobs ORDER BY created_utc DESC LIMIT $n", ("$n", limit));

    public long AddEvent(string jobId, string kind, string actor, string message)
    {
        using var c = Open();
        using var cmd = Command(c, "INSERT INTO events(job_id,utc,kind,actor,message) VALUES($j,$u,$k,$a,$m); SELECT last_insert_rowid();",
            ("$j", jobId), ("$u", DateTimeOffset.UtcNow.ToString("O")), ("$k", kind), ("$a", actor), ("$m", message));
        return (long)cmd.ExecuteScalar()!;
    }

    public IReadOnlyList<JobEvent> Events(string jobId, long afterId = 0)
    {
        using var c = Open();
        using var cmd = Command(c, "SELECT id,job_id,utc,kind,actor,message FROM events WHERE job_id=$j AND id>$a ORDER BY id", ("$j", jobId), ("$a", afterId));
        using var r = cmd.ExecuteReader();
        var list = new List<JobEvent>();
        while (r.Read())
            list.Add(new JobEvent(r.GetInt64(0), r.GetString(1), DateTimeOffset.Parse(r.GetString(2)), r.GetString(3), r.GetString(4), r.GetString(5)));
        return list;
    }

    public void AddReview(ReviewRecord rv)
    {
        using var c = Open();
        Exec(c, "INSERT INTO reviews(job_id,round,kind,step,role,user,approved,comment,utc) VALUES($j,$r,$k,$s,$role,$u,$a,$c,$t)",
            ("$j", rv.JobId), ("$r", rv.Round), ("$k", rv.Kind), ("$s", rv.Step), ("$role", rv.Role), ("$u", rv.User),
            ("$a", rv.Approved ? 1 : 0), ("$c", rv.Comment), ("$t", rv.Utc.ToString("O")));
    }

    public IReadOnlyList<ReviewRecord> Reviews(string jobId)
    {
        using var c = Open();
        using var cmd = Command(c, "SELECT job_id,round,kind,step,role,user,approved,comment,utc FROM reviews WHERE job_id=$j ORDER BY rowid", ("$j", jobId));
        using var r = cmd.ExecuteReader();
        var list = new List<ReviewRecord>();
        while (r.Read())
            list.Add(new ReviewRecord(r.GetString(0), r.GetInt32(1), r.GetString(2), r.GetInt32(3), r.IsDBNull(4) ? null : r.GetString(4),
                r.GetString(5), r.GetInt32(6) == 1, r.IsDBNull(7) ? null : r.GetString(7), DateTimeOffset.Parse(r.GetString(8))));
        return list;
    }

    public ChatMessage AddChat(string jobId, string role, string author, string text, IReadOnlyList<int> iterations, string? suggestion)
    {
        var utc = DateTimeOffset.UtcNow;
        using var c = Open();
        using var cmd = Command(c, "INSERT INTO chat(job_id,role,author,text,iterations,suggestion,utc) VALUES($j,$r,$a,$t,$i,$s,$u); SELECT last_insert_rowid();",
            ("$j", jobId), ("$r", role), ("$a", author), ("$t", text), ("$i", JsonSerializer.Serialize(iterations)), ("$s", suggestion), ("$u", utc.ToString("O")));
        return new ChatMessage((long)cmd.ExecuteScalar()!, jobId, role, author, text, iterations, suggestion, utc);
    }

    public IReadOnlyList<ChatMessage> Chat(string jobId)
    {
        using var c = Open();
        using var cmd = Command(c, "SELECT id,job_id,role,author,text,iterations,suggestion,utc FROM chat WHERE job_id=$j ORDER BY id", ("$j", jobId));
        using var r = cmd.ExecuteReader();
        var list = new List<ChatMessage>();
        while (r.Read())
            list.Add(new ChatMessage(r.GetInt64(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4),
                JsonSerializer.Deserialize<List<int>>(r.GetString(5)) ?? [], r.IsDBNull(6) ? null : r.GetString(6), DateTimeOffset.Parse(r.GetString(7))));
        return list;
    }

    /// <summary>
    /// Jobs that were running when the server stopped cannot continue (the workflow lived in memory).
    /// Mark them Interrupted so nobody waits for them. Resuming from the checkpoint is a later step.
    /// </summary>
    public int MarkUnfinishedAsInterrupted()
    {
        using var c = Open();
        using var cmd = Command(c, """
            UPDATE jobs SET status='Interrupted', pending_review=NULL, updated_utc=$u,
              failure_reason=COALESCE(failure_reason,'Server restarted while the job was running.')
            WHERE status IN ('Queued','Running','AwaitingReview')
            """, ("$u", DateTimeOffset.UtcNow.ToString("O")));
        return cmd.ExecuteNonQuery();
    }

    private IReadOnlyList<JobRecord> Query(string sql, params (string, object?)[] args)
    {
        using var c = Open();
        using var cmd = Command(c, sql, args);
        using var r = cmd.ExecuteReader();
        var list = new List<JobRecord>();
        while (r.Read())
        {
            string S(string col) => r.GetString(r.GetOrdinal(col));
            string? N(string col) => r.IsDBNull(r.GetOrdinal(col)) ? null : r.GetString(r.GetOrdinal(col));
            list.Add(new JobRecord(S("id"), S("label"), S("created_by"), DateTimeOffset.Parse(S("created_utc")), DateTimeOffset.Parse(S("updated_utc")),
                Enum.Parse<JobStatus>(S("status")), S("phase"), S("mode"), S("tps"),
                N("pending_review") is { } p ? JsonSerializer.Deserialize<PendingReview>(p, Json) : null,
                N("failure_reason"), S("run_directory")));
        }
        return list;
    }

    private SqliteConnection Open()
    {
        var c = new SqliteConnection(_connectionString);
        c.Open();
        return c;
    }

    private static SqliteCommand Command(SqliteConnection c, string sql, params (string Name, object? Value)[] args)
    {
        var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (n, v) in args) cmd.Parameters.AddWithValue(n, v ?? DBNull.Value);
        return cmd;
    }

    private static void Exec(SqliteConnection c, string sql, params (string, object?)[] args)
    {
        using var cmd = Command(c, sql, args);
        cmd.ExecuteNonQuery();
    }
}
