using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Net;

namespace Tunnelite.Server.HttpTunnel;

public class HttpTunnelStore
{
    // subdomain, [clientId, localUrl]
    public ConcurrentDictionary<string, HttpTunnelRequest> Tunnels { get; } = new(StringComparer.OrdinalIgnoreCase);

    // clientId, connectionId
    public ConcurrentDictionary<Guid, HttpTunnelSession> Connections { get; } = new();

    private int _activeTunnels;

    /// <summary>Optional self-hosted apex domain (e.g. <c>tunnel.example.com</c>) so <c>/</c> and <c>/health</c> work there too.</summary>
    public string? PublicDomain { get; init; }

    /// <summary>Tunnels currently registered on this process. Maintained on register and teardown.</summary>
    public int ActiveTunnels => Volatile.Read(ref _activeTunnels);

    public bool IsApexHost(string host) =>
        (!string.IsNullOrEmpty(PublicDomain) && host.Equals(PublicDomain, StringComparison.OrdinalIgnoreCase))
        || host.Split('.')[0].Equals("tunnelite", StringComparison.OrdinalIgnoreCase);

    /// <summary>Inserts a new tunnel or replaces this connection's own registration. The count changes only when a dictionary entry is added.</summary>
    internal bool TryRegister(string subdomain, HttpTunnelRequest payload, Func<HttpTunnelRequest, bool> canReplace, out HttpTunnelRequest registered)
    {
        while (true)
        {
            if (Tunnels.TryAdd(subdomain, payload))
            {
                Interlocked.Increment(ref _activeTunnels);
                registered = payload;
                return true;
            }

            if (!Tunnels.TryGetValue(subdomain, out var current)) continue;
            if (!canReplace(current))
            {
                registered = current;
                return false;
            }

            if (!Tunnels.TryUpdate(subdomain, payload, current)) continue;
            registered = payload;
            return true;
        }
    }

    /// <summary>Removes this registration only. A replacement that already owns the name stays counted.</summary>
    internal bool TryRemoveRegistration(string subdomain, HttpTunnelRequest payload)
    {
        if (!Tunnels.TryRemove(new KeyValuePair<string, HttpTunnelRequest>(subdomain, payload))) return false;
        Interlocked.Decrement(ref _activeTunnels);
        return true;
    }

    /// <summary>
    /// True only when the request targets a bare <c>localhost</c> host header over a direct loopback connection
    /// (without reverse-proxy forwarding headers). Prevents <c>localhost.tunnelite.com</c> or spoofed remote
    /// <c>Host: localhost</c> headers from matching customer tunnels on a multi-tenant server.
    /// </summary>
    public static bool IsLoopbackHost(HttpContext context) =>
        context.Request.Host.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
        && !context.Request.Headers.ContainsKey("X-Forwarded-For")
        && !context.Request.Headers.ContainsKey("X-Forwarded-Host")
        && !context.Request.Headers.ContainsKey("X-Forwarded-Proto")
        && !context.Request.Headers.ContainsKey("X-Original-For")
        && !context.Request.Headers.ContainsKey("X-ARR-SSL")
        && (context.Connection.RemoteIpAddress is null || IPAddress.IsLoopback(context.Connection.RemoteIpAddress));

    public HttpTunnelRequest? ResolveTunnel(HttpContext context)
    {
        if (IsLoopbackHost(context))
        {
            foreach (var (_, tunnel) in Tunnels)
            {
                if (tunnel.IsLoopback && Connections.ContainsKey(tunnel.ClientId))
                {
                    return tunnel;
                }
            }

            return null;
        }

        var host = context.Request.Host.Host;
        if (IsApexHost(host) || IPAddress.TryParse(host, out _)) return null;
        var dot = host.IndexOf('.');
        if (dot <= 0) return null;

        var subdomain = host[..dot];
        if (subdomain.Equals("localhost", StringComparison.OrdinalIgnoreCase)
            || subdomain.Equals("tunnelite", StringComparison.OrdinalIgnoreCase)
            || subdomain.Equals("www", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        return Tunnels.GetValueOrDefault(subdomain);
    }

    public bool TryResolveActiveTunnel(
        HttpContext context,
        [NotNullWhen(true)] out HttpTunnelRequest? tunnel,
        [NotNullWhen(true)] out HttpTunnelSession? session)
    {
        tunnel = ResolveTunnel(context);
        if (tunnel is not null && Connections.TryGetValue(tunnel.ClientId, out session))
        {
            return true;
        }

        session = null;
        return false;
    }
}

/// <summary>Owns one connection's registration. Only registration and teardown share its asynchronous gate.</summary>
public sealed class HttpTunnelSession(string connectionId, CancellationToken disconnected)
{
    private readonly SemaphoreSlim _registration = new(1, 1);
    private HttpTunnelRequest? _tunnel;
    private bool _closed;
    public string ConnectionId { get; } = connectionId;
    public CancellationToken Disconnected { get; } = disconnected;

    internal async Task<int> RegisterAsync(HttpTunnelRequest payload, HttpTunnelStore store, CancellationToken cancellationToken)
    {
        await _registration.WaitAsync(cancellationToken);
        try
        {
            if (_closed || Disconnected.IsCancellationRequested
                || (payload.ConnectionId is not null && payload.ConnectionId != ConnectionId)
                || !ReferenceEquals(store.Connections.GetValueOrDefault(payload.ClientId), this)) return 425;
            if (_tunnel is not null && _tunnel.Subdomain != payload.Subdomain) return 409;
            var owned = store.TryRegister(payload.Subdomain!, payload, previous =>
                previous.ClientId == payload.ClientId && ReferenceEquals(store.Connections.GetValueOrDefault(payload.ClientId), this),
                out var registered);
            if (!owned || !ReferenceEquals(registered, payload))
                return ReferenceEquals(store.Connections.GetValueOrDefault(payload.ClientId), this) ? 409 : 425;
            if (!ReferenceEquals(store.Connections.GetValueOrDefault(payload.ClientId), this))
            {
                store.TryRemoveRegistration(payload.Subdomain!, payload);
                return 425;
            }
            _tunnel = payload;
            return 201;
        }
        finally { _registration.Release(); }
    }

    internal async Task CloseAsync(HttpTunnelStore store)
    {
        await _registration.WaitAsync();
        try
        {
            _closed = true;
            if (_tunnel is not null) store.TryRemoveRegistration(_tunnel.Subdomain!, _tunnel);
        }
        finally { _registration.Release(); }
    }
}

public class HttpTunnelRequest
{
    public string? ConnectionId { get; set; }
    public bool RequirePairing { get; set; }
    [System.Text.Json.Serialization.JsonIgnore]
    public byte[]? ViewerKey { get; set; }
    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsLoopback { get; set; }
    public int ProtocolVersion { get; set; }
    public string? Subdomain { get; set; }

    public Guid ClientId { get; set; }

    public string? LocalUrl { get; set; }
}
