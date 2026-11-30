using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.WebSockets;
using System.Text;
using Tunnelite.Tests.Infrastructure;
using Microsoft.AspNetCore.SignalR.Client;

namespace Tunnelite.Tests;

/// <summary>
/// HTTP, SSE and WebSocket traffic through an SDK tunnel, end to end: public client -> tunnel server -> SDK -> local app.
/// </summary>
public class HttpTunnelTests(TunnelHost host) : IClassFixture<TunnelHost>
{
    private readonly HttpClient _client = new() { BaseAddress = new Uri(host.PublicUrl), Timeout = TestData.Timeout };

    [Fact]
    public async Task Get_request_is_forwarded_to_the_local_app()
    {
        Assert.Equal("hello from local app", await _client.GetStringAsync("/hello"));
    }

    [Fact]
    public async Task Landing_site_files_do_not_shadow_the_local_app_on_tunnels()
    {
        Assert.Equal("User-agent: *\nDisallow: /local-secret", await _client.GetStringAsync("/robots.txt"));
        Assert.Equal("local-favicon", await _client.GetStringAsync("/favicon.ico"));
        Assert.Equal("local-404-page", await _client.GetStringAsync("/404.html"));
        Assert.Equal("local-500-page", await _client.GetStringAsync("/500.html"));
    }

    [Theory]
    [InlineData("/", HttpStatusCode.OK, "text/html")]
    [InlineData("/robots.txt", HttpStatusCode.OK, "text/plain")]
    [InlineData("/sitemap.xml", HttpStatusCode.OK, "application/xml")]
    [InlineData("/favicon.ico", HttpStatusCode.OK, "image/x-icon")]
    [InlineData("/nonexistent-page", HttpStatusCode.NotFound, "text/html")]
    public async Task Root_domain_serves_landing_site_and_returns_404_for_unknown_paths(
        string path,
        HttpStatusCode expectedStatus,
        string expectedMediaType)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Host = "tunnelite.com";

        using var response = await _client.SendAsync(request);

        Assert.Equal(expectedStatus, response.StatusCode);
        Assert.Equal(expectedMediaType, response.Content.Headers.ContentType?.MediaType);
    }

    [Fact]
    public async Task Www_subdomain_redirects_permanently_to_apex_domain()
    {
        using var handler = new HttpClientHandler { AllowAutoRedirect = false };
        using var noRedirectClient = new HttpClient(handler) { BaseAddress = new Uri(host.PublicUrl), Timeout = TestData.Timeout };

        using var request = new HttpRequestMessage(HttpMethod.Get, "/some-path?foo=bar");
        request.Headers.Host = "www.tunnelite.com";

        using var response = await noRedirectClient.SendAsync(request);

        Assert.Equal(HttpStatusCode.MovedPermanently, response.StatusCode);
        Assert.Equal("http://tunnelite.com/some-path?foo=bar", response.Headers.Location?.ToString());
    }

    [Fact]
    public async Task Bare_www_host_without_apex_does_not_throw()
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "/");
        request.Headers.Host = "www";

        using var response = await _client.SendAsync(request);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task Localhost_subdomain_on_a_public_domain_does_not_route_to_registered_tunnels()
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "/hello");
        request.Headers.Host = "localhost.tunnelite.com";

        using var response = await _client.SendAsync(request);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task Post_body_headers_and_status_round_trip()
    {
        var payload = TestData.Bytes(300_000);

        using var request = new HttpRequestMessage(HttpMethod.Post, "/echo") { Content = new ByteArrayContent(payload) };
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        request.Headers.Add("X-Echo", "round-trip");

        using var response = await _client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.Equal("round-trip", response.Headers.GetValues("X-Echo").Single());
        Assert.Equal("application/octet-stream", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal(payload, await response.Content.ReadAsByteArrayAsync());
    }

    [Theory]
    [InlineData(204)]
    [InlineData(404)]
    [InlineData(500)]
    [InlineData(502)]
    [InlineData(418)]
    [InlineData(503)]
    public async Task Status_codes_are_forwarded(int statusCode)
    {
        using var response = await _client.GetAsync($"/status/{statusCode}");

        Assert.Equal(statusCode, (int)response.StatusCode);
        Assert.Empty(await response.Content.ReadAsByteArrayAsync());
    }

    [Fact]
    public async Task Large_response_body_is_streamed_intact()
    {
        var body = await _client.GetByteArrayAsync("/large?bytes=2000000");

        Assert.Equal(TestData.Bytes(2_000_000), body);
    }

    [Fact]
    public async Task Concurrent_requests_are_all_served()
    {
        var responses = await Task.WhenAll(Enumerable.Range(0, 25).Select(i => _client.GetStringAsync($"/hello?i={i}")));

        Assert.All(responses, response => Assert.Equal("hello from local app", response));
    }

    [Fact]
    public async Task Sse_events_arrive_as_they_are_produced_and_the_client_reports_no_errors()
    {
        var failuresBefore = host.ClientFailures.Count;

        var (events, arrivals) = await ReadSseEventsAsync("/sse?count=3&size=16&delay=300", expected: 3);

        Assert.Equal(["aaaaaaaaaaaaaaaa", "bbbbbbbbbbbbbbbb", "cccccccccccccccc"], events);
        Assert.True(arrivals[2] - arrivals[0] >= 400, $"Events were buffered instead of streamed (arrival times: {string.Join(", ", arrivals)} ms).");

        // Regression: the SDK used to raise a HubException every time an SSE stream finished.
        await AssertNoNewClientFailuresAsync(failuresBefore);
    }

    [Fact]
    public async Task Sse_delivers_the_first_event_before_the_backend_is_allowed_to_finish()
    {
        using var timeout = new CancellationTokenSource(TestData.Timeout);
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, "/gated-sse");
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
            using var response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(timeout.Token));
            Assert.Equal("data: first", await reader.ReadLineAsync(timeout.Token));
            Assert.Equal("", await reader.ReadLineAsync(timeout.Token));
            host.App.ReleaseGatedSse();
            Assert.Equal("data: last", await reader.ReadLineAsync(timeout.Token));
            Assert.Equal("", await reader.ReadLineAsync(timeout.Token));
            Assert.Null(await reader.ReadLineAsync(timeout.Token));
        }
        finally { host.App.ReleaseGatedSse(); }
    }

    [Fact]
    public async Task Sse_events_larger_than_a_chunk_are_delivered_whole()
    {
        // 100 KB per event: several stream items per event and more than the 32 KB SignalR default limit.
        var (events, _) = await ReadSseEventsAsync("/sse?count=2&size=100000&delay=50", expected: 2);

        Assert.Equal([new string('a', 100_000), new string('b', 100_000)], events);
    }

    [Fact]
    public async Task WebSocket_text_message_is_echoed()
    {
        using var cts = new CancellationTokenSource(TestData.Timeout);
        using var socket = await ConnectWebSocketAsync("/ws", cts.Token);

        await socket.SendAsync(Encoding.UTF8.GetBytes("ping"), WebSocketMessageType.Text, true, cts.Token);
        var (data, type) = await TestData.ReceiveMessageAsync(socket, cts.Token);

        Assert.Equal(WebSocketMessageType.Text, type);
        Assert.Equal("ping", Encoding.UTF8.GetString(data));
    }

    [Fact]
    public async Task Concurrent_websockets_can_all_exchange_messages()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        await Task.WhenAll(Enumerable.Range(0, 8).Select(async index =>
        {
            using var socket = await ConnectWebSocketAsync("/ws", timeout.Token);
            var message = "concurrent-" + index;
            await socket.SendAsync(Encoding.UTF8.GetBytes(message), WebSocketMessageType.Text, true, timeout.Token);
            var (data, _) = await TestData.ReceiveMessageAsync(socket, timeout.Token);
            Assert.Equal(message, Encoding.UTF8.GetString(data));
            await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, null, timeout.Token);
        }));
    }

    [Theory]
    [InlineData(1_000)]
    [InlineData(100_000)]
    [InlineData(600_000)]
    public async Task WebSocket_binary_message_is_echoed_as_one_message(int size)
    {
        using var cts = new CancellationTokenSource(TestData.Timeout);
        using var socket = await ConnectWebSocketAsync("/ws", cts.Token);
        var payload = TestData.Bytes(size);

        await socket.SendAsync(payload, WebSocketMessageType.Binary, true, cts.Token);
        var (data, type) = await TestData.ReceiveMessageAsync(socket, cts.Token);

        Assert.Equal(WebSocketMessageType.Binary, type);
        Assert.Equal(payload.Length, data.Length);
        Assert.Equal(payload, data);
    }

    [Fact]
    public async Task WebSocket_large_text_keeps_multibyte_characters_intact()
    {
        // 120 KB of UTF-8, two bytes per character: splitting it at an arbitrary byte would produce invalid text frames.
        var text = new string('é', 60_000);
        using var cts = new CancellationTokenSource(TestData.Timeout);
        using var socket = await ConnectWebSocketAsync("/ws", cts.Token);

        await socket.SendAsync(Encoding.UTF8.GetBytes(text), WebSocketMessageType.Text, true, cts.Token);
        var (data, type) = await TestData.ReceiveMessageAsync(socket, cts.Token);

        Assert.Equal(WebSocketMessageType.Text, type);
        Assert.Equal(text, Encoding.UTF8.GetString(data));
    }

    [Fact]
    public async Task WebSocket_messages_keep_their_order()
    {
        const int count = 300;
        using var cts = new CancellationTokenSource(TestData.Timeout);
        using var socket = await ConnectWebSocketAsync("/ws", cts.Token);

        var sending = Task.Run(async () =>
        {
            for (var i = 0; i < count; i++)
            {
                await socket.SendAsync(Encoding.UTF8.GetBytes($"message-{i}"), WebSocketMessageType.Text, true, cts.Token);
            }
        }, cts.Token);

        for (var i = 0; i < count; i++)
        {
            var (data, _) = await TestData.ReceiveMessageAsync(socket, cts.Token);
            Assert.Equal($"message-{i}", Encoding.UTF8.GetString(data));
        }

        await sending;
    }

    [Fact]
    public async Task WebSocket_messages_pushed_by_the_local_app_arrive_and_its_close_is_forwarded()
    {
        using var cts = new CancellationTokenSource(TestData.Timeout);
        using var socket = await ConnectWebSocketAsync("/ws-push?count=5", cts.Token);

        for (var i = 1; i <= 5; i++)
        {
            var (data, _) = await TestData.ReceiveMessageAsync(socket, cts.Token);
            Assert.Equal($"push-{i}", Encoding.UTF8.GetString(data));
        }

        var result = await socket.ReceiveAsync(new byte[16], cts.Token);

        Assert.Equal(WebSocketMessageType.Close, result.MessageType);
        Assert.Equal(WebSocketCloseStatus.NormalClosure, socket.CloseStatus);

        await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, null, cts.Token);

        Assert.Equal(WebSocketState.Closed, socket.State);
    }

    [Theory]
    [InlineData(40_000)]
    [InlineData(500_000)]
    public async Task WebSocket_large_messages_pushed_by_the_local_app_arrive_whole(int size)
    {
        // The local app sends each message as one frame, so the SDK has to chunk it. Chunks used to be 32 KB,
        // which the server's SignalR limit rejected by closing the hub connection.
        using var cts = new CancellationTokenSource(TestData.Timeout);
        using var socket = await ConnectWebSocketAsync($"/ws-push?count=3&size={size}", cts.Token);

        for (var i = 1; i <= 3; i++)
        {
            var (data, type) = await TestData.ReceiveMessageAsync(socket, cts.Token);

            Assert.Equal(WebSocketMessageType.Binary, type);
            Assert.Equal(TestData.Bytes(size, seed: i), data);
        }

        var result = await socket.ReceiveAsync(new byte[16], cts.Token);
        Assert.Equal(WebSocketMessageType.Close, result.MessageType);
    }

    [Fact]
    public async Task WebSocket_subprotocol_is_negotiated_with_the_local_app()
    {
        // Vite's HMR client asks for "vite-hmr" and gives up unless the server confirms it; the local app only
        // accepts the connection when it is asked for. Both sides of the tunnel have to pass it through.
        using var cts = new CancellationTokenSource(TestData.Timeout);
        using var socket = new ClientWebSocket();
        socket.Options.AddSubProtocol("vite-hmr");

        await socket.ConnectAsync(new Uri(host.PublicUrl.Replace("http://", "ws://") + "/ws"), cts.Token);

        Assert.Equal("vite-hmr", socket.SubProtocol);

        await socket.SendAsync(Encoding.UTF8.GetBytes("subprotocol?"), WebSocketMessageType.Text, true, cts.Token);
        var (data, _) = await TestData.ReceiveMessageAsync(socket, cts.Token);

        Assert.Equal("vite-hmr", Encoding.UTF8.GetString(data));
    }

    [Fact]
    public async Task WebSocket_without_a_subprotocol_stays_without_one()
    {
        using var cts = new CancellationTokenSource(TestData.Timeout);
        using var socket = await ConnectWebSocketAsync("/ws", cts.Token);

        Assert.Null(socket.SubProtocol);

        await socket.SendAsync(Encoding.UTF8.GetBytes("subprotocol?"), WebSocketMessageType.Text, true, cts.Token);
        var (data, _) = await TestData.ReceiveMessageAsync(socket, cts.Token);

        Assert.Equal("(none)", Encoding.UTF8.GetString(data));
    }

    [Fact]
    public async Task WebSocket_close_from_the_public_client_completes_the_handshake_without_errors()
    {
        var failuresBefore = host.ClientFailures.Count;
        using var cts = new CancellationTokenSource(TestData.Timeout);
        using var socket = await ConnectWebSocketAsync("/ws", cts.Token);

        await socket.SendAsync(Encoding.UTF8.GetBytes("bye"), WebSocketMessageType.Text, true, cts.Token);
        await TestData.ReceiveMessageAsync(socket, cts.Token);

        // Only completes once the server answers with its own close frame.
        await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "bye", cts.Token);

        Assert.Equal(WebSocketState.Closed, socket.State);
        Assert.Equal(WebSocketCloseStatus.NormalClosure, socket.CloseStatus);

        await AssertNoNewClientFailuresAsync(failuresBefore);
    }

    private async Task<ClientWebSocket> ConnectWebSocketAsync(string path, CancellationToken cancellationToken)
    {
        var socket = new ClientWebSocket();
        await socket.ConnectAsync(new Uri(host.PublicUrl.Replace("http://", "ws://") + path), cancellationToken);
        return socket;
    }

    private async Task<(List<string> Events, List<long> ArrivalsMs)> ReadSseEventsAsync(string path, int expected)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));

        using var response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
        Assert.Equal("text/event-stream", response.Content.Headers.ContentType?.MediaType);

        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync());
        var stopwatch = Stopwatch.StartNew();
        var events = new List<string>();
        var arrivals = new List<long>();

        while (events.Count < expected)
        {
            var line = await reader.ReadLineAsync().WaitAsync(TestData.Timeout);
            Assert.NotNull(line);

            if (line.StartsWith("data: "))
            {
                events.Add(line[6..]);
                arrivals.Add(stopwatch.ElapsedMilliseconds);
            }
        }

        // The tunneled response ends when the local app's response ends.
        await reader.ReadToEndAsync().WaitAsync(TestData.Timeout);

        return (events, arrivals);
    }

    private async Task AssertNoNewClientFailuresAsync(int countBefore)
    {
        // Give the SDK a moment to process the hub completion that follows the end of a stream.
        await Task.Delay(500);

        var failures = host.ClientFailures.Skip(countBefore).ToList();

        Assert.True(failures.Count == 0, "The SDK reported failures:\n" + string.Join("\n", failures));
    }
}

public class SubdomainReservationTests(BareTunnelHost host) : IClassFixture<BareTunnelHost>
{
    private readonly HttpClient _client = new() { BaseAddress = new Uri(host.PublicUrl), Timeout = TestData.Timeout };

    [Theory]
    [InlineData("www")]
    [InlineData("tunnelite")]
    [InlineData("webhooks")]
    [InlineData("localhost")]
    public async Task Reserved_subdomains_cannot_be_claimed_by_clients(string reserved)
    {
        var id = Guid.NewGuid();
        await using var connection = new HubConnectionBuilder().WithUrl(host.PublicUrl + "/wsshttptunnel?clientId=" + id).Build();
        await connection.StartAsync();
        using var response = await _client.PostAsync(
            "/tunnelite/tunnel",
            new StringContent(
                $$"""{"clientId":"{{id}}","localUrl":"http://localhost:3000","subdomain":"{{reserved}}"}""",
                Encoding.UTF8,
                "application/json"));

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        Assert.DoesNotContain($"\"subdomain\":\"{reserved}\"", body, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task A_subdomain_held_by_another_client_returns_subdomain_taken()
    {
        var owner = Guid.NewGuid();
        await using var ownerConnection = new HubConnectionBuilder()
            .WithUrl(host.PublicUrl + "/wsshttptunnel?clientId=" + owner).Build();
        await ownerConnection.StartAsync();
        using var created = await _client.PostAsync(
            "/tunnelite/tunnel",
            new StringContent(
                $$"""{"clientId":"{{owner}}","localUrl":"http://localhost:3000","subdomain":"held-by-owner"}""",
                Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);

        var other = Guid.NewGuid();
        await using var otherConnection = new HubConnectionBuilder()
            .WithUrl(host.PublicUrl + "/wsshttptunnel?clientId=" + other).Build();
        await otherConnection.StartAsync();
        using var refused = await _client.PostAsync(
            "/tunnelite/tunnel",
            new StringContent(
                $$"""{"clientId":"{{other}}","localUrl":"http://localhost:3000","subdomain":"held-by-owner"}""",
                Encoding.UTF8, "application/json"));

        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        Assert.Contains("\"code\":\"subdomain_taken\"", await refused.Content.ReadAsStringAsync(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Multiple_tunnels_on_a_single_server_route_independently_and_isolate_disconnects()
    {
        await using var secondApp = await LocalApp.StartAsync();
        await using var firstTunnel = new Tunnelite.Sdk.HttpTunnelClient(new Tunnelite.Sdk.HttpTunnelRequest
        {
            ClientId = Guid.NewGuid(),
            Subdomain = "alpha-tenant",
            LocalUrl = host.App.Url,
            PublicUrl = host.PublicUrl,
        }, logLevel: null);
        await using var secondTunnel = new Tunnelite.Sdk.HttpTunnelClient(new Tunnelite.Sdk.HttpTunnelRequest
        {
            ClientId = Guid.NewGuid(),
            Subdomain = "beta-tenant",
            LocalUrl = secondApp.Url,
            PublicUrl = host.PublicUrl,
        }, logLevel: null);

        await Task.WhenAll(
            firstTunnel.ConnectAsync().WaitAsync(TestData.Timeout),
            secondTunnel.ConnectAsync().WaitAsync(TestData.Timeout));

        using var alphaRequest = new HttpRequestMessage(HttpMethod.Post, "/echo") { Content = new StringContent("from-alpha") };
        alphaRequest.Headers.Host = "alpha-tenant.tunnelite.com";
        using var betaRequest = new HttpRequestMessage(HttpMethod.Post, "/echo") { Content = new StringContent("from-beta") };
        betaRequest.Headers.Host = "beta-tenant.tunnelite.com";

        var responses = await Task.WhenAll(_client.SendAsync(alphaRequest), _client.SendAsync(betaRequest));
        using var alphaResponse = responses[0];
        using var betaResponse = responses[1];

        Assert.Equal("from-alpha", await alphaResponse.Content.ReadAsStringAsync());
        Assert.Equal("from-beta", await betaResponse.Content.ReadAsStringAsync());

        // A reverse-proxied request with Host: localhost must never match customer tunnels.
        using var spoofedLoopback = new HttpRequestMessage(HttpMethod.Get, "/hello");
        spoofedLoopback.Headers.Host = "localhost";
        spoofedLoopback.Headers.Add("X-Forwarded-For", "203.0.113.10");
        using var spoofedResponse = await _client.SendAsync(spoofedLoopback);
        Assert.Equal(HttpStatusCode.NotFound, spoofedResponse.StatusCode);

        // Disconnecting one tenant must not affect the other tenant on the same node.
        await firstTunnel.DisposeAsync();

        using var betaAfterDisconnect = new HttpRequestMessage(HttpMethod.Get, "/hello");
        betaAfterDisconnect.Headers.Host = "beta-tenant.tunnelite.com";
        using var betaStillAlive = await _client.SendAsync(betaAfterDisconnect);
        Assert.Equal(HttpStatusCode.OK, betaStillAlive.StatusCode);
        Assert.Equal("hello from local app", await betaStillAlive.Content.ReadAsStringAsync());
    }
}
