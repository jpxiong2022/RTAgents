using System.Collections.ObjectModel;
using System.Net;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using RTAgents.Client;
using RTAgents.Core.Api;

namespace RTAgents.Desktop.ViewModels;

public sealed class AvaloniaDispatcher : IUiDispatcher
{
    public void Post(Action action)
    {
        if (Dispatcher.UIThread.CheckAccess()) action();
        else Dispatcher.UIThread.Post(action);
    }
}

/// <summary>
/// Desktop shell. Uses the same RTAgents.Client view-models as the web dashboard, so permissions, approval-chain logic
/// and review rules behave identically; only the views differ.
/// </summary>
public sealed partial class MainViewModel : ObservableObject
{
    private readonly DevIdentity _identity = new();
    private JobUpdatesClient? _live;
    private readonly Func<HttpMessageHandler>? _hubHandler;

    /// <param name="handler">Replaces the network transport (tests run the server in memory).</param>
    public MainViewModel(string serverUrl, HttpMessageHandler? handler = null, Func<HttpMessageHandler>? hubHandler = null)
    {
        ServerUrl = serverUrl;
        _hubHandler = hubHandler;
        var dispatcher = new AvaloniaDispatcher();
        // Windows integrated sign-in (Negotiate) when the server runs in production; dev headers otherwise.
        var http = new HttpClient(new DevIdentityHandler(_identity) { InnerHandler = handler ?? new SocketsHttpHandler { Credentials = CredentialCache.DefaultCredentials } })
        {
            BaseAddress = new Uri(serverUrl.TrimEnd('/') + "/"),
        };
        Api = new RTAgentsApi(http);
        Session = new SessionViewModel(Api, _identity);
        Jobs = new JobListViewModel(Api, dispatcher);
        Detail = new JobDetailViewModel(Api, Session, dispatcher);
        Chat = new PlanChatViewModel(Api, Session, Detail, dispatcher);
        Conversation = new ConversationViewModel(Detail, Chat);
        Jobs.Jobs.CollectionChanged += (_, _) => RebuildRecentPlans();
        Session.PropertyChanged += async (_, e) =>
        {
            if (e.PropertyName != nameof(SessionViewModel.Me)) return;
            OnPropertyChanged(nameof(UserLabel));
            OnPropertyChanged(nameof(CanStartJobs));
            Detail.OnUserChanged();
            Chat.OnUserChanged();
            if (Session.Me is not null) { await Jobs.LoadAsync(); await ConnectLiveAsync(); }
        };
        _ = Session.InitializeAsync();
    }

    public string ServerUrl { get; }
    public RTAgentsApi Api { get; }
    public SessionViewModel Session { get; }
    public JobListViewModel Jobs { get; }
    public JobDetailViewModel Detail { get; }
    public PlanChatViewModel Chat { get; }
    public ConversationViewModel Conversation { get; }

    /// <summary>Jobs, most recently updated first (top-right list). Rebuilt on every change; the selection is kept by job ID.</summary>
    public ObservableCollection<JobRecord> RecentPlans { get; } = [];
    public ImagingViewModel Imaging { get; } = new();
    public IReadOnlyList<DevUser> DevUsers => SessionViewModel.DevUsers;

    public bool CanStartJobs => Session.Has("job.start");

    public string UserLabel => Session.Me is { } me ? $"{me.Name} · {(me.Roles.Count == 0 ? "no RTAgents role" : string.Join(", ", me.Roles))}" : "";

    [ObservableProperty] private JobRecord? _selectedJob;
    [ObservableProperty] private string _liveState = "Offline";
    [ObservableProperty] private string _newJobLabel = "";

    public bool HasSelection => SelectedJob is not null;

    private bool _rebuilding;
    private string? _loadedJobId;
    private string? _selectWhenListed;

    async partial void OnSelectedJobChanged(JobRecord? value)
    {
        OnPropertyChanged(nameof(HasSelection));
        // Same job again (the list was rebuilt with a newer record of it): nothing to reload.
        if (value is null || _rebuilding || value.Id == _loadedJobId) return;
        _loadedJobId = value.Id;
        await Detail.LoadAsync(value.Id);
        await Chat.LoadAsync(value.Id);
    }

    private void RebuildRecentPlans()
    {
        // The job shown in the workspace, not SelectedJob: a reload clears the list first, which drops the selection.
        var selectedId = _loadedJobId;
        _rebuilding = true;
        try
        {
            RecentPlans.Clear();
            foreach (var j in Jobs.Jobs.OrderByDescending(j => j.UpdatedUtc)) RecentPlans.Add(j);
            SelectedJob = selectedId is null ? null : RecentPlans.FirstOrDefault(j => j.Id == selectedId);
        }
        finally { _rebuilding = false; }
        if (_selectWhenListed is { } id && RecentPlans.FirstOrDefault(j => j.Id == id) is { } started)
        {
            _selectWhenListed = null;
            SelectedJob = started;   // outside the rebuild, so the workspace loads it
        }
    }

    [RelayCommand] private Task SignInAs(DevUser user) => Session.SignInAsAsync(user);
    [RelayCommand] private void SwitchUser() { Session.SignOut(); SelectedJob = null; _loadedJobId = null; }
    [RelayCommand] private void ToggleActivity() => Conversation.ShowActivity = !Conversation.ShowActivity;
    [RelayCommand] private Task Refresh() => Jobs.LoadAsync();

    [RelayCommand]
    private async Task StartJob()
    {
        var job = await Jobs.StartAsync(new StartJobRequest(string.IsNullOrWhiteSpace(NewJobLabel) ? null : NewJobLabel));
        if (job is null) return;
        // The job list adds the new job on the UI dispatcher, possibly after this line: select it now if it is there,
        // otherwise when it arrives (RebuildRecentPlans).
        _selectWhenListed = job.Id;
        if (RecentPlans.FirstOrDefault(j => j.Id == job.Id) is { } listed) { _selectWhenListed = null; SelectedJob = listed; }
    }

    [RelayCommand]
    private async Task Approve()
    {
        await Detail.ApproveAsync(string.IsNullOrWhiteSpace(Detail.DraftComment) ? null : Detail.DraftComment);
    }

    [RelayCommand]
    private async Task RequestChanges()
    {
        if (string.IsNullOrWhiteSpace(Detail.DraftComment)) { Detail.ActionMessage = "A comment is required to request changes."; return; }
        await Detail.RequestChangesAsync(Detail.DraftComment);
    }

    [RelayCommand] private Task CancelJob() => Detail.CancelAsync();
    [RelayCommand] private Task Ask() => Chat.SendAsync();
    [RelayCommand] private void UseExample(string question) => Chat.Draft = question;
    [RelayCommand] private void UseSuggestion(ChatMessage message) => Chat.UseSuggestion(message);

    private async Task ConnectLiveAsync()
    {
        if (_live is not null) await _live.DisposeAsync();
        _live = new JobUpdatesClient(new Uri(new Uri(ServerUrl.TrimEnd('/') + "/"), "hubs/jobs"),
            Session.IsDevelopmentSignIn ? JobUpdatesClient.DevHeaders(_identity, _hubHandler) : o => o.UseDefaultCredentials = true);
        _live.Received += m => { Jobs.Apply(m); Detail.Apply(m); Chat.Apply(m); };
        _live.StateChanged += s => Dispatcher.UIThread.Post(() => LiveState = s.ToString() == "Connected" ? "Live" : "Offline");
        try { await _live.StartAsync(); LiveState = "Live"; }
        catch { LiveState = "Offline"; }
    }
}
