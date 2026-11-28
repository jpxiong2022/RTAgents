using Microsoft.AspNetCore.SignalR.Client;
using RTAgents.Client;

namespace RTAgents.Web.Services;

/// <summary>Connects to the server's live-update hub for the signed-in user and forwards events to the view-models.</summary>
public sealed class LiveUpdates(Uri hubUrl, SessionViewModel session, JobListViewModel list, JobDetailViewModel detail, PlanChatViewModel chat) : IAsyncDisposable
{
    private JobUpdatesClient? _client;
    private string? _connectedAs;

    public event Action? Changed;
    public HubConnectionState State => _client?.State ?? HubConnectionState.Disconnected;

    /// <summary>(Re)connect when the signed-in user changes.</summary>
    public async Task EnsureConnectedAsync()
    {
        var who = session.Me?.Name;
        if (who is null || (who == _connectedAs && _client is not null)) return;
        if (_client is not null) await _client.DisposeAsync();

        _client = new JobUpdatesClient(hubUrl, session.IsDevelopmentSignIn ? JobUpdatesClient.DevHeaders(session.DevIdentity) : null);
        _client.Received += m => { list.Apply(m); detail.Apply(m); chat.Apply(m); };
        _client.StateChanged += _ => Changed?.Invoke();
        _connectedAs = who;
        try { await _client.StartAsync(); }
        catch (Exception) { /* shown as "offline"; the views still work by refreshing */ }
        Changed?.Invoke();
    }

    public async ValueTask DisposeAsync()
    {
        if (_client is not null) await _client.DisposeAsync();
    }
}
