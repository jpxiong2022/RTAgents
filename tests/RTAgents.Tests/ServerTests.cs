using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using RTAgents.Core.Api;
using RTAgents.Server.Jobs;
using RTAgents.Server.Security;

namespace RTAgents.Tests;

public sealed class ServerFactory : WebApplicationFactory<Program>
{
    public string DataDir { get; } = Path.Combine(Path.GetTempPath(), "rtagents-server-" + Guid.NewGuid().ToString("N")[..8]);

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Development");                 // header sign-in (appsettings.Development.json)
        builder.UseSetting("RTAgents:DataDirectory", DataDir);
    }

    public HttpClient As(string user, params string[] groups)
    {
        var c = CreateClient();
        c.DefaultRequestHeaders.Add("X-RTAgents-User", user);
        if (groups.Length > 0) c.DefaultRequestHeaders.Add("X-RTAgents-Groups", string.Join(",", groups));
        return c;
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        try { if (Directory.Exists(DataDir)) Directory.Delete(DataDir, true); } catch (IOException) { }
    }
}

public class ServerTests : IClassFixture<ServerFactory>
{
    private readonly ServerFactory _f;
    private readonly HttpClient _planner, _planner2, _checker, _physician, _sim, _plannerAndChecker;

    public ServerTests(ServerFactory f)
    {
        _f = f;
        _planner = f.As("alice", "RT-Planners");
        _planner2 = f.As("erin", "RT-Planners");
        _checker = f.As("bob", "RT-Physics");
        _physician = f.As("carol", "RT-Physicians");
        _sim = f.As("sam", "RT-Therapists-Sim");
        _plannerAndChecker = f.As("dana", "RT-Planners", "RT-Physics");
    }

    [Fact]
    public async Task Sign_in_is_required_except_for_health()
    {
        Assert.Equal(HttpStatusCode.OK, (await _f.CreateClient().GetAsync("/api/health")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await _f.CreateClient().GetAsync("/api/me")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await _f.CreateClient().GetAsync("/api/jobs")).StatusCode);
    }

    [Fact]
    public async Task Each_role_gets_its_own_dashboard_and_permissions()
    {
        var physician = await _physician.GetFromJsonAsync<JsonObject>("/api/me");
        Assert.Contains("Physician", physician!["roles"]!.AsArray().Select(r => r!.ToString()));
        Assert.Contains("InstitutionalReports", physician["dashboard"]!.AsArray().Select(w => w!["id"]!.ToString()));
        Assert.DoesNotContain("job.start", physician["permissions"]!.AsArray().Select(p => p!.ToString()));

        var sim = await _sim.GetFromJsonAsync<JsonObject>("/api/me");
        Assert.Equal(["SimQueue", "JobQueue"], sim!["dashboard"]!.AsArray().Select(w => w!["id"]!.ToString()));

        var nobody = await _f.As("mallory").GetFromJsonAsync<JsonObject>("/api/me");   // signed in, but in no RT group
        Assert.Empty(nobody!["roles"]!.AsArray());
        Assert.Equal(HttpStatusCode.Forbidden, (await _f.As("mallory").GetAsync("/api/jobs")).StatusCode);
    }

    [Fact]
    public async Task Only_roles_with_permission_can_start_jobs()
    {
        Assert.Equal(HttpStatusCode.Forbidden, (await _sim.PostAsJsonAsync("/api/jobs", new { mode = "offline" })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await _physician.PostAsJsonAsync("/api/jobs", new { mode = "offline" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await _planner.PostAsJsonAsync("/api/jobs", new { mode = "offline", tps = "esapi" })).StatusCode);
    }

    [Fact]
    public async Task Plan_goes_through_spec_review_and_the_full_approval_chain()
    {
        var id = await StartJob();

        await WaitFor(id, j => Pending(j)?["kind"]?.ToString() == "spec");
        Assert.Equal(HttpStatusCode.Forbidden, (await Review(_sim, id, true)).StatusCode);          // no spec.approve
        Assert.Equal(HttpStatusCode.OK, (await Review(_physician, id, true, "goals look right")).StatusCode);

        await WaitFor(id, j => Pending(j)?["role"]?.ToString() == "Planner");
        Assert.Equal(HttpStatusCode.Forbidden, (await Review(_checker, id, true)).StatusCode);      // step 1 belongs to Planner
        Assert.Equal(HttpStatusCode.OK, (await Review(_plannerAndChecker, id, true)).StatusCode);

        await WaitFor(id, j => Pending(j)?["role"]?.ToString() == "PlanChecker");
        var fourEyes = await Review(_plannerAndChecker, id, true);                                  // same person, second step
        Assert.Equal(HttpStatusCode.Forbidden, fourEyes.StatusCode);
        Assert.Contains("four-eyes", await fourEyes.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.OK, (await Review(_checker, id, true)).StatusCode);

        await WaitFor(id, j => Pending(j)?["role"]?.ToString() == "Physician");
        Assert.Equal(HttpStatusCode.OK, (await Review(_physician, id, true)).StatusCode);

        var done = await WaitFor(id, j => j["job"]!["status"]!.ToString() == "Completed");
        var reviews = done["reviews"]!.AsArray();
        Assert.Equal(["carol", "dana", "bob", "carol"], reviews.Select(r => r!["user"]!.ToString()));
        Assert.Equal(["spec", "plan", "plan", "plan"], reviews.Select(r => r!["kind"]!.ToString()));

        var report = await _checker.GetStringAsync($"/api/jobs/{id}/report");
        Assert.Contains("DRAFT — not approved for treatment", report);
        var events = await _checker.GetFromJsonAsync<JsonArray>($"/api/jobs/{id}/events");
        Assert.Contains(events!, e => e!["message"]!.ToString().Contains("Optimization"));
        Assert.Equal(HttpStatusCode.OK, (await _checker.GetAsync($"/api/jobs/{id}/audit")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await _planner.GetAsync($"/api/jobs/{id}/audit")).StatusCode);   // audit.view only
    }

    [Fact]
    public async Task Change_request_from_any_step_sends_the_plan_back_for_another_round()
    {
        var id = await StartJob();
        await WaitFor(id, j => Pending(j)?["kind"]?.ToString() == "spec");
        await Review(_planner, id, true);
        await WaitFor(id, j => Pending(j)?["role"]?.ToString() == "Planner");
        await Review(_planner, id, true);
        await WaitFor(id, j => Pending(j)?["role"]?.ToString() == "PlanChecker");

        Assert.Equal(HttpStatusCode.BadRequest, (await Review(_checker, id, false)).StatusCode);   // comment required
        Assert.Equal(HttpStatusCode.OK, (await Review(_checker, id, false, "spare rectum more")).StatusCode);

        // New optimization round, then the chain starts again at the Planner step; alice may approve again (new round).
        await WaitFor(id, j => Pending(j)?["role"]?.ToString() == "Planner" && j["reviews"]!.AsArray().Count == 3);
        Assert.Equal(HttpStatusCode.OK, (await Review(_planner, id, true)).StatusCode);
        var context = await _planner.GetFromJsonAsync<JsonObject>($"/api/jobs/{id}/context");
        Assert.Contains("spare rectum more", context!["humanComments"]!.AsArray().Select(c => c!.ToString()));

        Assert.Equal(HttpStatusCode.Accepted, (await _planner2.PostAsync($"/api/jobs/{id}/cancel", null)).StatusCode);
        await WaitFor(id, j => j["job"]!["status"]!.ToString() == "Cancelled");
        Assert.Equal(HttpStatusCode.Conflict, (await Review(_physician, id, true)).StatusCode);
    }

    private async Task<string> StartJob()
    {
        var resp = await _planner.PostAsJsonAsync("/api/jobs", new { label = "test", mode = "offline", seed = 42, maxOptimizations = 12 });
        Assert.Equal(HttpStatusCode.Created, resp.StatusCode);
        return (await resp.Content.ReadFromJsonAsync<JsonObject>())!["id"]!.ToString();
    }

    private Task<HttpResponseMessage> Review(HttpClient c, string id, bool approve, string? comment = null) =>
        c.PostAsJsonAsync($"/api/jobs/{id}/review", new { approve, comment });

    private static JsonNode? Pending(JsonObject j) => j["job"]!["pendingReview"];

    private async Task<JsonObject> WaitFor(string id, Func<JsonObject, bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(30);
        JsonObject? last = null;
        while (DateTime.UtcNow < deadline)
        {
            last = await _planner.GetFromJsonAsync<JsonObject>($"/api/jobs/{id}");
            if (condition(last!)) return last!;
            var status = last!["job"]!["status"]!.ToString();
            if (status is "Failed" or "Interrupted") Assert.Fail($"Job ended as {status}: {last["job"]!["failureReason"]}");
            await Task.Delay(50);
        }
        Assert.Fail($"Timed out waiting; last state: {last?.ToJsonString()}");
        return null!;
    }
}

public class ServerUnitTests
{
    [Fact]
    public void Jobs_running_at_shutdown_are_marked_interrupted_on_restart()
    {
        var db = Path.Combine(Path.GetTempPath(), $"rtagents-jobs-{Guid.NewGuid():N}.db");
        try
        {
            var store = new JobStore(db);
            var now = DateTimeOffset.UtcNow;
            store.Insert(new JobRecord("job-A", "a", "alice", now, now, JobStatus.AwaitingReview, "HumanReview", "offline", "simulator", null, null, "/tmp/a"));
            store.Insert(new JobRecord("job-B", "b", "alice", now, now, JobStatus.Completed, "Completed", "offline", "simulator", null, null, "/tmp/b"));

            Assert.Equal(1, new JobStore(db).MarkUnfinishedAsInterrupted());
            Assert.Equal(JobStatus.Interrupted, store.Get("job-A")!.Status);
            Assert.Equal(JobStatus.Completed, store.Get("job-B")!.Status);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            foreach (var f in Directory.GetFiles(Path.GetDirectoryName(db)!, Path.GetFileName(db) + "*")) File.Delete(f);
        }
    }

    [Fact]
    public void Access_configuration_errors_are_caught_at_startup()
    {
        var bad = new AccessOptions
        {
            Roles = new(StringComparer.OrdinalIgnoreCase)
            {
                ["Planner"] = new() { AdGroups = ["G"], Dashboard = ["NoSuchWidget"], Permissions = ["job.view", "plan.aprove"] },
                ["Checker"] = new() { AdGroups = [], Permissions = ["job.view"] },
            },
            ApprovalChain = ["Planner", "Checker", "Ghost"],
        };
        var problems = bad.Validate().ToList();
        Assert.Contains(problems, p => p.Contains("plan.aprove"));
        Assert.Contains(problems, p => p.Contains("NoSuchWidget"));
        Assert.Contains(problems, p => p.Contains("'Checker' has no adGroups"));
        Assert.Contains(problems, p => p.Contains("'Ghost' is not a defined role"));
        Assert.Contains(problems, p => p.Contains("'Checker' lacks"));
    }
}
