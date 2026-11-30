using System.Net;
using System.Net.Http.Headers;
using Tunnelite.Sdk;
using Tunnelite.Tests.Infrastructure;

namespace Tunnelite.Tests;

public class ExchangeCaptureTests(BareTunnelHost host) : IClassFixture<BareTunnelHost>
{
    [Fact]
    public async Task Captured_bodies_keep_a_prefix_and_the_local_app_receives_the_full_request()
    {
        var seen = new TaskCompletionSource<HttpExchange>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var client = new HttpTunnelClient(new HttpTunnelRequest
        {
            LocalUrl = host.App.Url,
            PublicUrl = host.PublicUrl,
            OnExchange = exchange => seen.TrySetResult(exchange),
        }, null);
        await client.ConnectAsync().WaitAsync(TestData.Timeout);

        var payload = TestData.Bytes(HttpExchange.BodyCap + 16_000);
        var longHeader = new string('t', 600);
        using var http = new HttpClient { Timeout = TestData.Timeout };
        using var request = new HttpRequestMessage(HttpMethod.Post, host.PublicUrl + "/echo")
        {
            Content = new ByteArrayContent(payload),
        };
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        request.Content.Headers.ContentLanguage.Add("en-US");
        request.Headers.TryAddWithoutValidation("X-Echo", "round-trip");
        request.Headers.TryAddWithoutValidation("Stripe-Signature", longHeader);

        using var response = await http.SendAsync(request);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.Equal(payload, await response.Content.ReadAsByteArrayAsync());

        var exchange = await seen.Task.WaitAsync(TestData.Timeout);
        Assert.Equal("POST", exchange.Method);
        Assert.Contains("/echo", exchange.Path, StringComparison.Ordinal);
        Assert.Equal(201, exchange.Status);
        Assert.Equal(HttpExchange.BodyCap, exchange.RequestBody.Length);
        Assert.Equal(HttpExchange.BodyCap, exchange.ResponseBody.Length);
        Assert.True(exchange.RequestBodyTruncated);
        Assert.True(exchange.ResponseBodyTruncated);
        Assert.Equal(payload.AsSpan(0, HttpExchange.BodyCap).ToArray(), exchange.RequestBody);
        Assert.Equal(payload.AsSpan(0, HttpExchange.BodyCap).ToArray(), exchange.ResponseBody);
        Assert.Contains(exchange.RequestHeaders, header => header.Name.Equals("X-Echo", StringComparison.OrdinalIgnoreCase) && header.Value == "round-trip");
        Assert.Contains(exchange.RequestHeaders, header => header.Name.Equals("Stripe-Signature", StringComparison.OrdinalIgnoreCase) && header.Value == longHeader);
        Assert.Contains(exchange.RequestHeaders, header => header.Name.Equals("Content-Language", StringComparison.OrdinalIgnoreCase) && header.Value == "en-US");
        Assert.DoesNotContain(exchange.RequestHeaders, header => header.Name.Equals("Content-Length", StringComparison.OrdinalIgnoreCase)
            || header.Name.Equals("Host", StringComparison.OrdinalIgnoreCase)
            || header.Name.Equals("Transfer-Encoding", StringComparison.OrdinalIgnoreCase));
    }
}
