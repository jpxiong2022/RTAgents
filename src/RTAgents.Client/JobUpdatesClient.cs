using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.Http.Connections.Client;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.DependencyInjection;
using RTAgents.Core.Api;

namespace RTAgents.Client;

/// <summary>Live job updates from the server's SignalR hub (<c>/hubs/jobs</c>, message "jobEvent"). Reconnects automatically.</summary>
public sealed class JobUpdatesClient : IAsyncDisposable
{
    private readonly HubConnection _connection;

    public event Action<JobEventMessage>? Received;
    public event Action<HubConnectionState>? StateChanged;

    /// <param name="configure">
    /// Transport options. With Development header sign-in, use long polling and add the headers here (browsers can't
    /// put custom headers on WebSockets). With Windows sign-in the defaults work.
    /// </param>
    public JobUpdatesClient(Uri hubUrl, Action<HttpConnectionOptions>? configure = null)
    {
        _connection = new HubConnectionBuilder()
            .WithUrl(hubUrl, o => configure?.Invoke(o))
            .AddJsonProtocol(o => o.PayloadSerializerOptions.Converters.Add(new JsonStringEnumConverter()))
            .WithAutomaticReconnect()
            .Build();
        _connection.On<JobEventMessage>("jobEvent", m => Received?.Invoke(m));
        _connection.Reconnecting += _ => { StateChanged?.Invoke(_connection.State); return Task.CompletedTask; };
        _connection.Reconnected += _ => { StateChanged?.Invoke(_connection.State); return Task.CompletedTask; };
        _connection.Closed += _ => { StateChanged?.Invoke(_connection.State); return Task.CompletedTask; };
    }

    public HubConnectionState State => _connection.State;

    public async Task StartAsync(CancellationToken ct = default)
    {
        if (_connection.State != HubConnectionState.Disconnected) return;
        await _connection.StartAsync(ct);
        StateChanged?.Invoke(_connection.State);
    }

    /// <summary>Options for Development header sign-in: long polling + the dev identity's headers.</summary>
    public static Action<HttpConnectionOptions> DevHeaders(DevIdentity identity, Func<HttpMessageHandler>? handler = null) => o =>
    {
        o.Transports = HttpTransportType.LongPolling;
        if (!string.IsNullOrEmpty(identity.User)) o.Headers["X-RTAgents-User"] = identity.User;
        if (identity.Groups.Count > 0) o.Headers["X-RTAgents-Groups"] = string.Join(",", identity.Groups);
        if (handler is not null) o.HttpMessageHandlerFactory = _ => handler();
    };

    public ValueTask DisposeAsync() => _connection.DisposeAsync();
}
