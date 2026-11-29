using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using RTAgents.Core;

namespace RTAgents.Tests;

public class AtomicFileTests
{
    [Fact]
    public async Task Readers_never_see_a_partial_or_locked_file_while_it_is_rewritten()
    {
        var path = Path.Combine(Path.GetTempPath(), $"rtagents-atomic-{Guid.NewGuid():N}.json");
        try
        {
            await AtomicFile.WriteAllTextAsync(path, JsonSerializer.Serialize(new { n = 0, pad = new string('x', 200_000) }));
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            int reads = 0;

            var writer = Task.Run(async () =>
            {
                for (int n = 1; !cts.IsCancellationRequested; n++)
                    await AtomicFile.WriteAllTextAsync(path, JsonSerializer.Serialize(new { n, pad = new string('x', 200_000 + n % 1000) }));
            });
            var readers = Enumerable.Range(0, 4).Select(_ => Task.Run(async () =>
            {
                while (!cts.IsCancellationRequested)
                {
                    using var doc = JsonDocument.Parse(await AtomicFile.ReadAllTextAsync(path));   // throws on partial content
                    Assert.True(doc.RootElement.GetProperty("n").GetInt32() >= 0);
                    Interlocked.Increment(ref reads);
                }
            })).ToList();

            await Task.WhenAll(readers.Append(writer));
            Assert.True(reads > 20, $"only {reads} reads");
            Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(path)!, $".{Path.GetFileName(path)}.*.tmp"));   // no temp files left
        }
        finally { File.Delete(path); }
    }
}

public class RunFilePollingTests : IClassFixture<ServerFactory>
{
    private readonly ServerFactory _f;
    public RunFilePollingTests(ServerFactory f) => _f = f;

    [Fact]
    public async Task Polling_run_files_while_the_job_checkpoints_never_fails()
    {
        var alice = _f.As("alice", "RT-Planners");
        var job = await (await alice.PostAsJsonAsync("/api/jobs", new { mode = "offline" })).Content.ReadFromJsonAsync<JsonObject>();
        var id = job!["id"]!.ToString();
        var statuses = new List<HttpStatusCode>();

        // Poll hard through intake/protocol checkpoints, approve the spec, and keep polling through optimization.
        var deadline = DateTime.UtcNow.AddSeconds(20);
        bool approved = false;
        while (DateTime.UtcNow < deadline)
        {
            var polls = await Task.WhenAll(
                alice.GetAsync($"/api/jobs/{id}/context"), alice.GetAsync($"/api/jobs/{id}/context"),
                alice.GetAsync($"/api/jobs/{id}/report"), alice.GetAsync($"/api/jobs/{id}/dvh"));
            statuses.AddRange(polls.Select(p => p.StatusCode));
            var detail = await alice.GetFromJsonAsync<JsonObject>($"/api/jobs/{id}");
            var pending = detail!["job"]!["pendingReview"]?["kind"]?.ToString();
            if (pending == "spec" && !approved) { await alice.PostAsJsonAsync($"/api/jobs/{id}/review", new { approve = true }); approved = true; }
            if (pending == "plan") break;
        }

        Assert.True(approved);
        Assert.DoesNotContain(statuses, s => (int)s >= 500);
        Assert.Contains(HttpStatusCode.OK, statuses);
        await alice.PostAsync($"/api/jobs/{id}/cancel", null);
    }
}
