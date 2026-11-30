using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using RTAgents.Core.Api;
using RTAgents.Core.Contracts;
using RTAgents.Core.Domain;

namespace RTAgents.Client;

// View-models shared by the Blazor web app and the Avalonia desktop app: same behaviour on every platform.
// The server enforces every permission; the CanXxx properties here only decide what to show.

/// <summary>Runs callbacks on the UI thread (Avalonia: Dispatcher.UIThread; Blazor WebAssembly: inline).</summary>
public interface IUiDispatcher { void Post(Action action); }

public sealed class InlineDispatcher : IUiDispatcher
{
    public static InlineDispatcher Instance { get; } = new();
    public void Post(Action action) => action();
}

public sealed record DevUser(string Name, string Description, IReadOnlyList<string> Groups);

/// <summary>Who is signed in, their roles/permissions and dashboard. Offers a "sign in as" list in Development.</summary>
public sealed partial class SessionViewModel(RTAgentsApi api, DevIdentity devIdentity) : ObservableObject
{
    /// <summary>Example users for the default role configuration (appsettings.json). Development sign-in only.</summary>
    public static IReadOnlyList<DevUser> DevUsers { get; } =
    [
        new("alice", "Planner", ["RT-Planners"]),
        new("dana", "Planner + plan checker", ["RT-Planners", "RT-Physics"]),
        new("bob", "Plan checker (physics)", ["RT-Physics"]),
        new("carol", "Physician", ["RT-Physicians"]),
        new("sam", "CT simulator", ["RT-Therapists-Sim"]),
    ];

    [ObservableProperty] private string? _authMode;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(IsSignedIn), nameof(Dashboard))] private MeResponse? _me;
    [ObservableProperty] private string? _error;

    public bool IsDevelopmentSignIn => string.Equals(AuthMode, "Development", StringComparison.OrdinalIgnoreCase);
    public bool IsSignedIn => Me is not null;
    public IReadOnlyList<WidgetInfo> Dashboard => Me?.Dashboard ?? [];
    public DevIdentity DevIdentity => devIdentity;

    public bool Has(string permission) => Me?.Permissions.Contains(permission) == true;
    public bool InRole(string role) => Me?.Roles.Contains(role, StringComparer.OrdinalIgnoreCase) == true;
    public bool Shows(string widgetId) => Dashboard.Any(w => w.Id == widgetId);

    /// <summary>Production: the OS/browser has already signed in, so this just loads /api/me.</summary>
    public async Task InitializeAsync()
    {
        try
        {
            AuthMode = (await api.GetAuthModeAsync()).Mode;
            OnPropertyChanged(nameof(IsDevelopmentSignIn));
            if (!IsDevelopmentSignIn || devIdentity.User is not null) await RefreshAsync();
        }
        catch (Exception ex) { Error = ex.Message; }
    }

    public async Task SignInAsAsync(DevUser user)
    {
        devIdentity.User = user.Name;
        devIdentity.Groups = user.Groups;
        await RefreshAsync();
    }

    public void SignOut()
    {
        devIdentity.User = null;
        devIdentity.Groups = [];
        Me = null;
    }

    private async Task RefreshAsync()
    {
        try { Me = await api.GetMeAsync(); Error = null; }
        catch (ApiException ex) { Me = null; Error = ex.Message; }
    }
}

/// <summary>Job queue widget: list, start, live status.</summary>
public sealed partial class JobListViewModel(RTAgentsApi api, IUiDispatcher? dispatcher = null) : ObservableObject
{
    private readonly IUiDispatcher _ui = dispatcher ?? InlineDispatcher.Instance;

    public ObservableCollection<JobRecord> Jobs { get; } = [];
    [ObservableProperty] private string? _error;
    [ObservableProperty] private bool _busy;

    // Jobs started here, numbered, so a list request that was already in flight cannot drop them (see LoadAsync).
    private readonly List<(long Seq, JobRecord Job)> _startedHere = [];
    private long _startSeq;

    [RelayCommand]
    public async Task LoadAsync()
    {
        var since = Interlocked.Read(ref _startSeq);
        try
        {
            var jobs = await api.GetJobsAsync();
            _ui.Post(() =>
            {
                Jobs.Clear();
                foreach (var j in jobs) Jobs.Add(j);
                // A job started after this request was sent may be missing from its (older) answer: keep it.
                lock (_startedHere)
                    foreach (var (_, job) in _startedHere.Where(s => s.Seq > since && jobs.All(j => j.Id != s.Job.Id)).OrderBy(s => s.Seq))
                        Jobs.Insert(0, job);
                Error = null;
            });
        }
        catch (ApiException ex) { _ui.Post(() => Error = ex.Message); }
    }

    public async Task<JobRecord?> StartAsync(StartJobRequest request)
    {
        Busy = true;
        try
        {
            var job = await api.StartJobAsync(request);
            lock (_startedHere) _startedHere.Add((Interlocked.Increment(ref _startSeq), job));
            _ui.Post(() => { if (Jobs.All(j => j.Id != job.Id)) Jobs.Insert(0, job); });
            Error = null;
            return job;
        }
        catch (ApiException ex) { Error = ex.Message; return null; }
        finally { Busy = false; }
    }

    /// <summary>Applies a live update: status/phase change of a listed job, or reload for an unknown one.</summary>
    public void Apply(JobEventMessage m)
    {
        _ui.Post(() =>
        {
            var i = Jobs.ToList().FindIndex(j => j.Id == m.JobId);
            if (i < 0) { _ = LoadAsync(); return; }
            var j = Jobs[i];
            if (m.Status is { } s && (s != j.Status || m.Phase != j.Phase))
                Jobs[i] = j with { Status = s, Phase = m.Phase ?? j.Phase, UpdatedUtc = DateTimeOffset.UtcNow };
        });
    }
}

public enum ApprovalStepState { Waiting, AwaitingReview, Approved, ChangesRequested }

public sealed record ApprovalStep(int Step, string Role, ApprovalStepState State, string? User, string? Comment, DateTimeOffset? Utc);

/// <summary>One job: status, approval chain, goals/DVH/QA of the selected plan, events, review actions.</summary>
public sealed partial class JobDetailViewModel(RTAgentsApi api, SessionViewModel session, IUiDispatcher? dispatcher = null) : ObservableObject
{
    private readonly IUiDispatcher _ui = dispatcher ?? InlineDispatcher.Instance;
    private long _lastEventId;

    [ObservableProperty] private string? _jobId;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(Pending), nameof(CanReview), nameof(ReviewHint), nameof(ApprovalSteps), nameof(CanCancel))]
    private JobDetail? _detail;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(Selected), nameof(Goals), nameof(Iterations))] private PlanningContext? _context;
    [ObservableProperty] private DvhExport? _dvh;
    [ObservableProperty] private string? _reportMarkdown;
    [ObservableProperty] private string? _error;
    [ObservableProperty] private string? _actionMessage;
    [ObservableProperty] private bool _busy;
    /// <summary>Comment box of the review controls (the plan chat can pre-fill it with a suggested change request).</summary>
    [ObservableProperty] private string _draftComment = "";
    public ObservableCollection<JobEvent> Events { get; } = [];

    public JobRecord? Job => Detail?.Job;
    public PendingReview? Pending => Detail?.Job.PendingReview;
    public OptimizationIteration? Selected => Context?.SelectedIteration;
    public IReadOnlyList<GoalEvaluation> Goals => Selected?.Evaluations ?? [];
    public IReadOnlyList<OptimizationIteration> Iterations => Context?.Iterations ?? [];
    public bool CanCancel => Job?.IsActive == true && session.Has("job.cancel");

    /// <summary>Show the approve / request-changes controls for this user? (The server checks again.)</summary>
    public bool CanReview => ReviewBlocker is null;

    /// <summary>Why this user can't act on the pending review, or what they are reviewing.</summary>
    public string? ReviewHint => Pending is null ? null : ReviewBlocker ?? (Pending.Kind == "spec"
        ? "Review the planning goals before anything is changed in the plan."
        : $"Plan review step {Pending.Step} of {Pending.TotalSteps}{(Pending.Role is null ? "" : $" ({Pending.Role})")}.");

    private string? ReviewBlocker
    {
        get
        {
            if (Pending is not { } p) return "Nothing is awaiting review.";
            if (!session.Has(p.RequiredPermission)) return $"Waiting for someone with '{p.RequiredPermission}'.";
            if (p.Role is { } role && !session.InRole(role)) return $"Waiting for the {role} step.";
            if (p.Kind == "plan" && ApprovedEarlierStepThisRound()) return "You approved an earlier step of this review; another person must approve this one.";
            return null;
        }
    }

    public IReadOnlyList<ApprovalStep> ApprovalSteps
    {
        get
        {
            if (Detail is null) return [];
            var plan = Detail.Reviews.Where(r => r.Kind == "plan").ToList();
            var round = plan.Count == 0 ? 1 : plan.Max(r => r.Round);
            // A change request ends a round; if the newest review requested changes, the chain restarts in the next round.
            if (plan.LastOrDefault() is { Approved: false } && Pending?.Kind == "plan") round++;
            var steps = new List<ApprovalStep>();
            for (int i = 0; i < Detail.ApprovalChain.Count; i++)
            {
                var r = plan.LastOrDefault(x => x.Round == round && x.Step == i + 1);
                var state = r is null
                    ? (Pending is { Kind: "plan" } p && p.Step == i + 1 ? ApprovalStepState.AwaitingReview : ApprovalStepState.Waiting)
                    : r.Approved ? ApprovalStepState.Approved : ApprovalStepState.ChangesRequested;
                steps.Add(new ApprovalStep(i + 1, Detail.ApprovalChain[i], state, r?.User, r?.Comment, r?.Utc));
            }
            return steps;
        }
    }

    public async Task LoadAsync(string jobId)
    {
        JobId = jobId;
        _lastEventId = 0;
        _ui.Post(() => Events.Clear());
        await RefreshAsync(full: true);
    }

    public async Task RefreshAsync(bool full = false)
    {
        if (JobId is null) return;
        try
        {
            var detail = await api.GetJobAsync(JobId);
            var events = await api.GetEventsAsync(JobId, _lastEventId);
            PlanningContext? ctx = null; DvhExport? dvh = null; string? report = null;
            if (full || detail.Job.PendingReview is not null || !detail.Job.IsActive)
            {
                ctx = await api.GetContextAsync(JobId);
                dvh = await api.GetDvhAsync(JobId);
                report = await api.GetReportAsync(JobId);
            }
            _ui.Post(() =>
            {
                Detail = detail;
                // Refreshes can overlap (page load + live updates); only append events not seen yet.
                foreach (var e in events.Where(e => e.Id > _lastEventId).OrderBy(e => e.Id))
                {
                    Events.Add(e);
                    _lastEventId = e.Id;
                }
                if (ctx is not null) Context = ctx;
                if (dvh is not null) Dvh = dvh;
                if (report is not null) ReportMarkdown = report;
                Error = null;
                OnPropertyChanged(nameof(Job));
            });
        }
        catch (ApiException ex) { _ui.Post(() => Error = ex.Message); }
    }

    /// <summary>Live update for this job: fetch what changed.</summary>
    public void Apply(JobEventMessage m)
    {
        if (m.JobId != JobId) return;
        _ = RefreshAsync(full: m.Kind is "review.pending" or "completed" or "failed" or "cancelled");
    }

    /// <summary>Call when the signed-in user changes: drop the previous user's messages and re-evaluate what they may do.</summary>
    public void OnUserChanged()
    {
        ActionMessage = null;
        OnPropertyChanged(nameof(CanReview));
        OnPropertyChanged(nameof(ReviewHint));
        OnPropertyChanged(nameof(CanCancel));
        if (JobId is not null) _ = RefreshAsync(full: true);
    }

    public Task ApproveAsync(string? comment) => ReviewAsync(true, comment);
    public Task RequestChangesAsync(string comment) => ReviewAsync(false, comment);

    public async Task CancelAsync()
    {
        if (JobId is null) return;
        var r = await api.CancelAsync(JobId);
        ActionMessage = r.Ok ? "Cancellation requested." : r.Message;
        await RefreshAsync();
    }

    private async Task ReviewAsync(bool approve, string? comment)
    {
        if (JobId is null) return;
        Busy = true;
        try
        {
            var r = await api.ReviewAsync(JobId, approve, comment);
            ActionMessage = r.Message;
            if (r.Ok) DraftComment = "";
            await RefreshAsync(full: true);
        }
        finally { Busy = false; }
    }

    private bool ApprovedEarlierStepThisRound()
    {
        if (Detail is null || session.Me is null) return false;
        var plan = Detail.Reviews.Where(r => r.Kind == "plan").ToList();
        if (plan.Count == 0) return false;
        var round = plan.Max(r => r.Round);
        if (plan[^1] is { Approved: false }) return false;   // newest decision was a change request → new round
        return plan.Any(r => r.Round == round && r.Approved && r.User.Equals(session.Me.Name, StringComparison.OrdinalIgnoreCase));
    }
}

/// <summary>
/// "Ask about this plan": the conversation with the read-only plan assistant for one job. Asking needs plan.ask; anyone who
/// can view the job can read it. A suggested change request is only copied into the review comment box — a person
/// still decides whether to submit it.
/// </summary>
public sealed partial class PlanChatViewModel(RTAgentsApi api, SessionViewModel session, JobDetailViewModel detail, IUiDispatcher? dispatcher = null) : ObservableObject
{
    private readonly IUiDispatcher _ui = dispatcher ?? InlineDispatcher.Instance;

    public ObservableCollection<ChatMessage> Messages { get; } = [];
    [ObservableProperty] private string? _jobId;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(CanSend))] private string _draft = "";
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(CanSend))] private bool _busy;
    [ObservableProperty] private string? _error;

    public bool CanAsk => session.Has("plan.ask");
    public bool CanSend => CanAsk && !Busy && !string.IsNullOrWhiteSpace(Draft) && JobId is not null;

    public static IReadOnlyList<string> ExampleQuestions { get; } =
    [
        "Why is the rectum V60Gy so close to its limit?",
        "What changed between the first and the selected iteration?",
        "Which goals have the least margin, and what would it cost to improve them?",
        "What did the critic and the automated checks say?",
    ];

    public async Task LoadAsync(string jobId)
    {
        JobId = jobId;
        try
        {
            var msgs = await api.GetChatAsync(jobId);
            _ui.Post(() => { Messages.Clear(); foreach (var m in msgs) Messages.Add(m); Error = null; });
        }
        catch (ApiException ex) { _ui.Post(() => Error = ex.Message); }
    }

    public async Task SendAsync()
    {
        if (!CanSend) return;
        var question = Draft.Trim();
        Busy = true;
        Error = null;
        try
        {
            var (answer, result) = await api.AskAsync(JobId!, question);
            if (answer is null) { Error = result.Message; return; }
            Draft = "";
            await LoadAsync(JobId!);   // picks up the stored question and answer (and anything others asked meanwhile)
        }
        finally { Busy = false; }
    }

    public void UseSuggestion(ChatMessage m)
    {
        if (m.SuggestedChangeRequest is { } s) detail.DraftComment = s;
    }

    public void OnUserChanged()
    {
        Error = null;
        OnPropertyChanged(nameof(CanAsk));
        OnPropertyChanged(nameof(CanSend));
    }

    /// <summary>Live update: another viewer asked or the assistant answered.</summary>
    public void Apply(JobEventMessage m)
    {
        if (m.Kind == "chat" && m.JobId == JobId && !Busy) _ = LoadAsync(m.JobId);
    }
}
