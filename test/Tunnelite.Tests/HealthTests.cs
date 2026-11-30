using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Tunnelite.Sdk;
using Tunnelite.Tests.Infrastructure;
using HttpTunnelStore = Tunnelite.Server.HttpTunnel.HttpTunnelStore;

namespace Tunnelite.Tests;

public class HealthTests(BareTunnelHost host) : IClassFixture<BareTunnelHost>
{
    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true };

    [Fact]
    public async Task The_homepage_reads_a_live_tunnel_count_from_apex_health()
    {
        using var http = new HttpClient { BaseAddress = new Uri(host.PublicUrl), Timeout = TestData.Timeout };
        var store = host.ServerServices.GetRequiredService<HttpTunnelStore>();

        using (var page = await SendAsync(http, "/", "tunnelite.com"))
        {
            Assert.Equal(HttpStatusCode.OK, page.StatusCode);
            var html = await page.Content.ReadAsStringAsync();
            Assert.Contains("id=\"live-count\"", html, StringComparison.Ordinal);
            Assert.Contains("href=\"/site.css\"", html, StringComparison.Ordinal);
            Assert.Contains("fetch('/health'", html, StringComparison.Ordinal);
        }

        using (var css = await SendAsync(http, "/site.css", "tunnelite.com"))
        {
            Assert.Equal(HttpStatusCode.OK, css.StatusCode);
            Assert.Equal("text/css", css.Content.Headers.ContentType?.MediaType);
            Assert.Contains("live-pulse", await css.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        }

        var idle = await ReadHealthAsync(http);
        Assert.Equal(0, idle.Tunnels);
        Assert.False(string.IsNullOrWhiteSpace(idle.Version));
        Assert.Equal(0, store.ActiveTunnels);

        using (var probe = await SendAsync(http, "/health", "127.0.0.1"))
        {
            Assert.Equal(HttpStatusCode.OK, probe.StatusCode);
            var probeBody = await probe.Content.ReadFromJsonAsync<HealthBody>(Json);
            Assert.Equal(0, probeBody?.Tunnels);
        }

        await using var first = await ConnectAsync();
        Assert.Equal(1, store.ActiveTunnels);
        Assert.Equal(1, (await ReadHealthAsync(http)).Tunnels);
        Assert.True(store.Tunnels.TryGetValue(first.Subdomain!, out var registration));

        using (var repeat = await http.SendAsync(Registration(registration.ClientId, first.Subdomain!, first.Connection.ConnectionId)))
        {
            Assert.Equal(HttpStatusCode.Created, repeat.StatusCode);
        }
        Assert.Equal(1, store.ActiveTunnels);

        await using var second = await ConnectAsync();
        Assert.Equal(2, store.ActiveTunnels);
        Assert.Equal(2, (await ReadHealthAsync(http)).Tunnels);

        using (var onTunnel = await SendAsync(http, "/health", first.Subdomain + ".tunnelite.com"))
        {
            Assert.Equal(HttpStatusCode.NotFound, onTunnel.StatusCode);
            Assert.DoesNotContain("\"tunnels\"", await onTunnel.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        }

        await second.DisposeAsync();
        await WaitForCountAsync(store, 1);
        await first.DisposeAsync();
        await WaitForCountAsync(store, 0);
        Assert.Equal(0, (await ReadHealthAsync(http)).Tunnels);
    }

    private async Task<HttpTunnelClient> ConnectAsync()
    {
        var client = new HttpTunnelClient(new HttpTunnelRequest
        {
            LocalUrl = host.App.Url,
            PublicUrl = host.PublicUrl,
        }, null);
        try
        {
            await client.ConnectAsync().WaitAsync(TestData.Timeout);
            return client;
        }
        catch
        {
            await client.DisposeAsync();
            throw;
        }
    }

    private HttpRequestMessage Registration(Guid clientId, string subdomain, string? connectionId) => new(HttpMethod.Post, "/tunnelite/tunnel")
    {
        Content = JsonContent.Create(new
        {
            clientId,
            subdomain,
            localUrl = host.App.Url,
            protocolVersion = 2,
            connectionId,
        }),
    };

    private static async Task<HealthBody> ReadHealthAsync(HttpClient http)
    {
        using var response = await SendAsync(http, "/health", "tunnelite.com");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("application/json", response.Content.Headers.ContentType?.MediaType);
        Assert.Contains("no-store", response.Headers.CacheControl?.ToString(), StringComparison.Ordinal);
        var body = await response.Content.ReadFromJsonAsync<HealthBody>(Json);
        Assert.NotNull(body);
        return body;
    }

    private static async Task<HttpResponseMessage> SendAsync(HttpClient http, string path, string host)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Host = host;
        return await http.SendAsync(request);
    }

    private static async Task WaitForCountAsync(HttpTunnelStore store, int expected)
    {
        using var timeout = new CancellationTokenSource(TestData.Timeout);
        while (store.ActiveTunnels != expected)
            await Task.Delay(50, timeout.Token);
    }

    private sealed record HealthBody(string Version, int Tunnels);
}
