using System.Net;
using Tunnelite.Sdk;
using Tunnelite.Tests.Infrastructure;

namespace Tunnelite.Tests;

public class LandingPageTests(BareTunnelHost host) : IClassFixture<BareTunnelHost>
{
    [Fact]
    public async Task Apex_pages_describe_the_install_and_a_tunnel_host_does_not()
    {
        using var http = new HttpClient { BaseAddress = new Uri(host.PublicUrl), Timeout = TestData.Timeout };

        await AssertContainsAsync(http, "/", "tunnelite.com", "Your localhost");
        await AssertContainsAsync(http, "/", "tunnelite.com", "id=\"live-count\"");
        await AssertContainsAsync(http, "/", "tunnelite.com", "curl -fsSL https://tunnelite.com/install.sh | sh");
        await AssertContainsAsync(http, "/", "tunnelite.com", "brew install tunnelite");
        await AssertContainsAsync(http, "/", "tunnelite.com", "npx @tunnelite/cli http://localhost:3000");
        await AssertContainsAsync(http, "/", "tunnelite.com", "--name stripe");
        await AssertContainsAsync(http, "/install.sh", "tunnelite.com", "SHA256SUMS");
        await AssertContainsAsync(http, "/github-webhooks", "tunnelite.com", "--name github");
        await AssertContainsAsync(http, "/stripe-webhooks", "tunnelite.com", "--name stripe");
        await AssertContainsAsync(http, "/phone", "tunnelite.com", "tunnelite serve");
        await AssertContainsAsync(http, "/self-host", "tunnelite.com", "TUNNELITE_DOMAIN");
        await AssertContainsAsync(http, "/self-host", "tunnelite.com", "oci://ghcr.io/cristipufu/tunnelite-helm");

        await using var client = new HttpTunnelClient(new HttpTunnelRequest
        {
            LocalUrl = host.App.Url,
            PublicUrl = host.PublicUrl,
        }, null);
        await client.ConnectAsync().WaitAsync(TestData.Timeout);
        using var request = new HttpRequestMessage(HttpMethod.Get, "/github-webhooks");
        request.Headers.Host = client.Subdomain + ".tunnelite.com";
        using var response = await http.SendAsync(request);
        var body = await response.Content.ReadAsStringAsync();
        Assert.DoesNotContain("curl -fsSL https://tunnelite.com/install.sh", body, StringComparison.Ordinal);
        Assert.DoesNotContain("Your localhost", body, StringComparison.Ordinal);
    }

    private static async Task AssertContainsAsync(HttpClient http, string path, string hostName, string expected)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Host = hostName;
        using var response = await http.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains(expected, await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
    }
}
