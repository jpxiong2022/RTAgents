using System.Collections.Concurrent;
using RTAgents.Client;
using RTAgents.Core.Api;

namespace RTAgents.Tests;

/// <summary>The shared client library (used by the web and desktop apps) against the real server, in memory.</summary>
public class ClientTests : IClassFixture<ServerFactory>
{
    private readonly ServerFactory _f;
    public ClientTests(ServerFactory f) => _f = f;

    private sealed record Ui(SessionViewModel Session, JobListViewModel List, JobDetailViewModel Detail, RTAgentsApi Api, DevIdentity Identity);

    private async Task<Ui> SignIn(string user)
    {
        var identity = new DevIdentity();
        var http = new HttpClient(new DevIdentityHandler(identity) { InnerHandler = _f.Server.CreateHandler() }) { BaseAddress = _f.Server.BaseAddress };
        var api = new RTAgentsApi(http);
        var session = new SessionViewModel(api, identity);
        await session.InitializeAsync();
        Assert.True(session.IsDevelopmentSignIn);
        await session.SignInAsAsync(SessionViewModel.DevUsers.Single(u => u.Name == user));
        return new Ui(session, new JobListViewModel(api), new JobDetailViewModel(api, session), api, identity);
    }

    [Fact]
    public async Task Web_app_shell_is_served_without_sign_in_but_data_is_not()
    {
        var anon = _f.CreateClient();
        var html = await anon.GetStringAsync("/");
        Assert.Contains("<title>RTAgents</title>", html);
        Assert.Contains("blazor.webassembly", html);
        Assert.Contains("RTAgents", await anon.GetStringAsync("/jobs/anything"));     // client-side route → app shell
        Assert.Equal(System.Net.HttpStatusCode.Unauthorized, (await anon.GetAsync("/api/jobs")).StatusCode);
    }

    [Fact]
    public async Task Session_exposes_role_dashboard_and_permissions()
    {
        var planner = await SignIn("alice");
        Assert.Equal("alice", planner.Session.Me!.Name);
        Assert.True(planner.Session.Has("job.start"));
        Assert.True(planner.Session.Shows("AgentActivity"));
        Assert.False(planner.Session.Shows("AuditTrail"));

        var checker = await SignIn("bob");
        Assert.True(checker.Session.Shows("AuditTrail"));
        Assert.False(checker.Session.Has("job.start"));
        var refused = await checker.List.StartAsync(new StartJobRequest("x"));
        Assert.Null(refused);
        Assert.Contains("job.start", checker.List.Error);
    }

    [Fact]
    public async Task Reviewers_work_through_the_chain_with_view_models()
    {
        var alice = await SignIn("alice");
        var dana = await SignIn("dana");     // planner + plan checker
        var bob = await SignIn("bob");
        var carol = await SignIn("carol");
        var sam = await SignIn("sam");

        var job = await alice.List.StartAsync(new StartJobRequest("vm test"));
        Assert.NotNull(job);
        Assert.Equal(job!.Id, alice.List.Jobs[0].Id);

        // Spec review: the physician can act, the CT simulator sees why not.
        await WaitPending(carol, "spec");
        await sam.Detail.LoadAsync(job.Id);
        Assert.False(sam.Detail.CanReview);
        Assert.Contains("spec.approve", sam.Detail.ReviewHint);
        Assert.True(carol.Detail.CanReview);
        Assert.NotNull(carol.Detail.Context?.Spec);
        await carol.Detail.ApproveAsync("goals ok");

        // Plan step 1 (Planner): dana approves; DVH and goals are available for review.
        await WaitPending(dana, "plan", "Planner");
        Assert.NotEmpty(dana.Detail.Goals);
        Assert.NotNull(dana.Detail.Dvh);
        Assert.Contains(dana.Detail.Dvh!.Curves, c => c.StructureId == "RECTUM" && c.Points.Count > 10);
        Assert.Equal([ApprovalStepState.AwaitingReview, ApprovalStepState.Waiting, ApprovalStepState.Waiting],
            dana.Detail.ApprovalSteps.Select(s => s.State));
        await dana.Detail.ApproveAsync(null);

        // Step 2 (PlanChecker): dana is a checker too, but the four-eyes rule applies.
        await WaitPending(dana, "plan", "PlanChecker");
        Assert.False(dana.Detail.CanReview);
        Assert.Contains("another person", dana.Detail.ReviewHint);
        await WaitPending(bob, "plan", "PlanChecker");
        Assert.True(bob.Detail.CanReview);
        await bob.Detail.RequestChangesAsync("spare rectum more");
        Assert.Equal("Changes requested.", bob.Detail.ActionMessage);

        // New round: chain restarts; previous round's change request is visible until the new step 1 is decided.
        await WaitPending(alice, "plan", "Planner", minReviews: 3);
        Assert.Equal(ApprovalStepState.AwaitingReview, alice.Detail.ApprovalSteps[0].State);
        await alice.Detail.ApproveAsync(null);
        await WaitPending(bob, "plan", "PlanChecker");
        await bob.Detail.ApproveAsync(null);
        await WaitPending(carol, "plan", "Physician");
        await carol.Detail.ApproveAsync("ready for sign-off in Eclipse");

        await WaitUntil(carol, d => d.Job?.Status == JobStatus.Completed);
        Assert.All(carol.Detail.ApprovalSteps, s => Assert.Equal(ApprovalStepState.Approved, s.State));
        Assert.Contains("DRAFT", carol.Detail.ReportMarkdown);
        Assert.NotNull(carol.Detail.Selected);
        Assert.False(carol.Detail.CanCancel);
    }

    [Fact]
    public async Task Live_updates_arrive_over_signalr()
    {
        var alice = await SignIn("alice");
        var received = new ConcurrentQueue<JobEventMessage>();
        await using var live = new JobUpdatesClient(new Uri(_f.Server.BaseAddress, "hubs/jobs"),
            JobUpdatesClient.DevHeaders(alice.Identity, () => _f.Server.CreateHandler()));
        live.Received += received.Enqueue;
        await live.StartAsync();

        var job = await alice.List.StartAsync(new StartJobRequest("live"));
        var deadline = DateTime.UtcNow.AddSeconds(20);
        while (DateTime.UtcNow < deadline && !received.Any(m => m.JobId == job!.Id && m.Kind == "review.pending"))
            await Task.Delay(50);
        Assert.Contains(received, m => m.JobId == job!.Id && m.Kind == "created");
        Assert.Contains(received, m => m.JobId == job!.Id && m.Kind == "review.pending" && m.Status == JobStatus.AwaitingReview);

        // The list view-model applies live status changes without a reload.
        alice.List.Apply(received.Last(m => m.JobId == job!.Id));
        Assert.Equal(JobStatus.AwaitingReview, alice.List.Jobs.First(j => j.Id == job!.Id).Status);
        await alice.Api.CancelAsync(job!.Id);
    }

    private static Task WaitPending(Ui ui, string kind, string? role = null, int minReviews = 0) =>
        WaitUntil(ui, d => d.Pending?.Kind == kind && (role is null || d.Pending.Role == role) && (d.Detail?.Reviews.Count ?? 0) >= minReviews);

    private static async Task WaitUntil(Ui ui, Func<JobDetailViewModel, bool> condition)
    {
        var jobId = ui.Detail.JobId ?? ui.List.Jobs.FirstOrDefault()?.Id;
        if (ui.Detail.JobId is null)
        {
            var jobs = await ui.Api.GetJobsAsync();
            jobId = jobs.OrderByDescending(j => j.CreatedUtc).First().Id;
        }
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (DateTime.UtcNow < deadline)
        {
            if (ui.Detail.JobId != jobId) await ui.Detail.LoadAsync(jobId!);
            else await ui.Detail.RefreshAsync(full: true);
            if (condition(ui.Detail)) return;
            if (ui.Detail.Job?.Status is JobStatus.Failed or JobStatus.Interrupted) Assert.Fail($"Job ended: {ui.Detail.Job.FailureReason}");
            await Task.Delay(50);
        }
        Assert.Fail($"Timed out; pending={ui.Detail.Pending}, status={ui.Detail.Job?.Status}");
    }
}

public class JobDetailViewModelTests
{
    [Fact]
    public async Task Overlapping_refreshes_do_not_duplicate_events()
    {
        await using var f = new ServerFactory();
        var identity = new DevIdentity { User = "alice", Groups = ["RT-Planners"] };
        var api = new RTAgentsApi(new HttpClient(new DevIdentityHandler(identity) { InnerHandler = f.Server.CreateHandler() }) { BaseAddress = f.Server.BaseAddress });
        var session = new SessionViewModel(api, identity);
        await session.InitializeAsync();
        var job = await api.StartJobAsync(new StartJobRequest("dup"));
        var vm = new JobDetailViewModel(api, session);
        await Task.Delay(500);

        await Task.WhenAll(vm.LoadAsync(job.Id), vm.RefreshAsync(), vm.RefreshAsync(full: true), vm.RefreshAsync());
        Assert.Equal(vm.Events.Count, vm.Events.Select(e => e.Id).Distinct().Count());
        await api.CancelAsync(job.Id);
    }
}
