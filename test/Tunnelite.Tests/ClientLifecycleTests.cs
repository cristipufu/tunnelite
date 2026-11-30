using Tunnelite.Sdk;
using Tunnelite.Tests.Infrastructure;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Logging;
using Tunnelite.Server;
using HttpTunnelHub = Tunnelite.Server.HttpTunnel.HttpTunnelHub;
using Microsoft.AspNetCore.SignalR;

namespace Tunnelite.Tests;

public class ClientLifecycleTests(BareTunnelHost host) : IClassFixture<BareTunnelHost>
{
    [Fact]
    public async Task Connected_means_the_endpoint_url_is_ready()
    {
        await using var client = new HttpTunnelClient(new HttpTunnelRequest
        {
            ClientId = Guid.NewGuid(), LocalUrl = host.App.Url, PublicUrl = host.PublicUrl,
        }, null);
        string? notifiedUrl = null;
        client.Connected += () => { notifiedUrl = client.TunnelUrl; return Task.CompletedTask; };
        await client.ConnectAsync().WaitAsync(TestData.Timeout);
        Assert.Equal(host.PublicUrl, notifiedUrl);
    }

    [Fact]
    public async Task Concurrent_connect_calls_share_one_registration_and_ready_notification()
    {
        await using var client = new HttpTunnelClient(new HttpTunnelRequest { LocalUrl = host.App.Url, PublicUrl = host.PublicUrl }, null);
        var notifications = 0;
        client.Connected += () => { Interlocked.Increment(ref notifications); return Task.CompletedTask; };
        await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => client.ConnectAsync())).WaitAsync(TestData.Timeout);
        Assert.Equal(1, notifications);
        Assert.Equal(host.PublicUrl, client.TunnelUrl);
    }

    [Fact]
    public async Task A_failing_diagnostic_callback_does_not_block_traffic()
    {
        await using var client = new HttpTunnelClient(new HttpTunnelRequest { LocalUrl = host.App.Url, PublicUrl = host.PublicUrl }, null);
        client.LogRequest += (_, _) => throw new InvalidOperationException("Broken diagnostic subscriber.");
        client.LogException += _ => throw new InvalidOperationException("Broken error subscriber.");
        await client.ConnectAsync().WaitAsync(TestData.Timeout);
        using var browser = new HttpClient { Timeout = TestData.Timeout };
        Assert.Equal("hello from local app", await browser.GetStringAsync(host.PublicUrl + "/hello"));
    }

    [Fact]
    public async Task Initial_connection_retry_can_be_cancelled_and_disposed()
    {
        await using var client = new HttpTunnelClient(new HttpTunnelRequest
        {
            ClientId = Guid.NewGuid(), LocalUrl = host.App.Url, PublicUrl = "http://127.0.0.1:1",
        }, null);
        using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.ConnectAsync(cancellation.Token));
        await client.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(3));
    }

    [Fact]
    public async Task Protected_clients_refuse_a_relay_that_does_not_advertise_protection()
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { Args = ["--urls", "http://127.0.0.1:0"] });
        builder.Logging.ClearProviders();
        builder.AddHttpTunneling();
        builder.ConfigureSignalR();
        await using var legacy = builder.Build();
        legacy.MapHub<HttpTunnelHub>("/wsshttptunnel");
        legacy.MapPost("/tunnelite/tunnel", () => new { tunnelUrl = host.PublicUrl, subdomain = "legacy" });
        await legacy.StartAsync();
        await using var client = new HttpTunnelClient(new HttpTunnelRequest
        {
            OwnerToken = TunnelIdentity.Create().Secret, LocalUrl = host.App.Url,
            PublicUrl = "http://localhost:" + new Uri(legacy.Urls.First()).Port,
        }, null);
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.ConnectAsync());
        await client.DisposeAsync();
        await legacy.StopAsync();
    }

    [Fact]
    public async Task A_taken_subdomain_is_replaced_with_one_the_relay_assigns()
    {
        await using var holder = new HttpTunnelClient(new HttpTunnelRequest
        {
            ClientId = Guid.NewGuid(), Subdomain = "held-name", LocalUrl = host.App.Url, PublicUrl = host.PublicUrl,
        }, null);
        await holder.ConnectAsync().WaitAsync(TestData.Timeout);
        await using var replacement = new HttpTunnelClient(new HttpTunnelRequest
        {
            ClientId = Guid.NewGuid(), Subdomain = "held-name", LocalUrl = host.App.Url, PublicUrl = host.PublicUrl,
        }, null);
        await replacement.ConnectAsync().WaitAsync(TestData.Timeout);

        Assert.Equal("held-name", holder.Subdomain);
        Assert.NotEqual("held-name", replacement.Subdomain);
        Assert.False(string.IsNullOrWhiteSpace(replacement.Subdomain));
    }

    [Fact]
    public async Task A_running_client_reregisters_the_same_subdomain_after_the_relay_restarts()
    {
        WebApplication? first = TunneliteServer.Build([
            "--urls", "http://127.0.0.1:0",
            "--contentRoot", AppContext.BaseDirectory,
            "--Logging:LogLevel:Default=Warning",
        ]);
        await first.StartAsync();
        var port = new Uri(first.Urls.First()).Port;
        var url = $"http://localhost:{port}";
        await using var app = await LocalApp.StartAsync();
        await using var client = new HttpTunnelClient(new HttpTunnelRequest
        {
            ClientId = Guid.NewGuid(), Subdomain = "stay-put", LocalUrl = app.Url, PublicUrl = url,
        }, null);
        WebApplication? second = null;
        try
        {
            await client.ConnectAsync().WaitAsync(TestData.Timeout);
            Assert.Equal("stay-put", client.Subdomain);
            await AssertHelloAsync(url, "stay-put");

            // The first Connected already happened. Arm the signal for the registration after the relay is gone.
            var reregistered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            client.Connected += () => { reregistered.TrySetResult(); return Task.CompletedTask; };
            await first.StopAsync();
            await first.DisposeAsync();
            first = null;

            second = TunneliteServer.Build([
                "--urls", $"http://127.0.0.1:{port}",
                "--contentRoot", AppContext.BaseDirectory,
                "--Logging:LogLevel:Default=Warning",
            ]);
            await second.StartAsync();
            await reregistered.Task.WaitAsync(TestData.Timeout);
            Assert.Equal("stay-put", client.Subdomain);
            await AssertHelloAsync(url, "stay-put");
        }
        finally
        {
            if (first is not null) { await first.StopAsync(); await first.DisposeAsync(); }
            if (second is not null) { await second.StopAsync(); await second.DisposeAsync(); }
        }
    }

    private static async Task AssertHelloAsync(string url, string subdomain)
    {
        using var http = new HttpClient { Timeout = TestData.Timeout };
        using var request = new HttpRequestMessage(HttpMethod.Get, url + "/hello");
        request.Headers.Host = subdomain + ".localhost";
        using var response = await http.SendAsync(request);
        Assert.Equal("hello from local app", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Tcp_tunnel_client_notifies_connected_and_supports_cancellation()
    {
        await using var client = new TcpTunnelClient(new TcpTunnelRequest
        {
            ClientId = Guid.NewGuid(),
            LocalUrl = $"tcp://localhost:{host.App.TcpPort}",
            Host = "localhost",
            LocalPort = host.App.TcpPort,
            PublicUrl = host.PublicUrl,
        }, null);
        string? notifiedUrl = null;
        client.Connected += () => { notifiedUrl = client.TunnelUrl; return Task.CompletedTask; };
        await client.ConnectAsync(CancellationToken.None).WaitAsync(TestData.Timeout);
        Assert.NotNull(notifiedUrl);
        Assert.Equal(client.TunnelUrl, notifiedUrl);

        await using var unreachable = new TcpTunnelClient(new TcpTunnelRequest
        {
            ClientId = Guid.NewGuid(),
            LocalUrl = $"tcp://localhost:{host.App.TcpPort}",
            Host = "localhost",
            LocalPort = host.App.TcpPort,
            PublicUrl = "http://127.0.0.1:1",
        }, null);
        using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => unreachable.ConnectAsync(cancellation.Token));
        await unreachable.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(3));
    }
}
