using Spectre.Console;
using Tunnelite.Client;
using Tunnelite.Sdk;

namespace Tunnelite.Tests;

public class CliActivityTests
{
    [Fact]
    public async Task Concurrent_requests_are_counted_without_retaining_a_request_log()
    {
        var activity = new CliActivity();
        await Task.WhenAll(Enumerable.Range(0, 8).Select(worker => Task.Run(() =>
        {
            for (var index = 0; index < 100; index++) activity.Request("GET", $"http://localhost:1430/asset-{worker}-{index}.js?token=secret");
            activity.Failure("GET", "/missing");
            for (var index = 0; index < 10; index++) activity.Error("backend unavailable");
        })));
        var snapshot = activity.Snapshot();
        Assert.Equal(800, snapshot.Requests);
        Assert.Equal(8, snapshot.Failures);
        Assert.Equal(3, snapshot.Errors.Length);
        Assert.DoesNotContain("secret", snapshot.Latest);
        activity.Request("GET", "/good.js");
        Assert.Equal(3, activity.Snapshot().Errors.Length); // Successful assets must not hide failures.
        activity.Clear();
        Assert.Equal(0, activity.Snapshot().Requests);
        Assert.Empty(activity.Snapshot().Errors);
    }

    [Fact]
    public void The_request_log_keeps_the_newest_hundred_exchanges()
    {
        var log = new RequestLog();
        for (var index = 0; index < 150; index++)
            log.Add(new HttpExchange { Method = "GET", Path = "/n/" + index });

        var snapshot = log.Snapshot();
        Assert.Equal(RequestLog.Limit, snapshot.Length);
        Assert.Equal(51, snapshot[0].Id);
        Assert.Equal(150, snapshot[^1].Id);
        Assert.Equal("/n/149", snapshot[^1].Exchange.Path);
        Assert.Equal("/n/50", snapshot[0].Exchange.Path);
    }

    [Fact]
    public void Inspector_html_strips_control_characters_and_escapes_markup()
    {
        var html = RequestInspector.Render("tok_en", [
            new LoggedRequest
            {
                Id = 7,
                At = new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.Zero),
                Exchange = new HttpExchange
                {
                    Method = "POST\u001b[2J",
                    Path = "not-a-url <script>\u202e",
                    Status = 201,
                    RequestBody = "<b>hi</b>"u8.ToArray(),
                },
            },
        ], "note <ok>");

        Assert.Contains("<title>Request inspector</title>", html);
        Assert.DoesNotContain("\u001b", html, StringComparison.Ordinal);
        Assert.DoesNotContain("\u202e", html, StringComparison.Ordinal);
        Assert.DoesNotContain("<script>", html, StringComparison.Ordinal);
        Assert.Contains("POST[2J", html, StringComparison.Ordinal);
        Assert.Contains("&lt;script&gt;", html, StringComparison.Ordinal);
        Assert.Contains("&lt;b&gt;hi&lt;/b&gt;", html, StringComparison.Ordinal);
        Assert.Contains("action=\"/tok_en/replay/7\"", html, StringComparison.Ordinal);
        Assert.Contains("note &lt;ok&gt;", html, StringComparison.Ordinal);
    }

    [Fact]
    public void Redirected_output_batches_a_burst_and_preserves_a_complete_url()
    {
        var output = new StringWriter();
        var display = new CliDisplay(AnsiConsole.Console, "http://localhost:1430", paired: true, live: false, output);
        var link = "https://example.tunnelite.com/_tunnelite/pair#code=" + new string('a', 43);
        display.Ready("https://example.tunnelite.com", link);
        for (var index = 0; index < 100; index++) display.Request("GET", $"/asset-{index}.js");
        display.RefreshPlain(force: true);
        display.RefreshPlain(force: true);
        var text = output.ToString();
        Assert.Contains("Pairing URL: " + link + Environment.NewLine, text);
        Assert.Contains("Requests: 100 | Proxy errors: 0 | Latest: GET /asset-99.js", text);
        Assert.Equal(1, text.Split(Environment.NewLine).Count(line => line.StartsWith("Requests:")));
        Assert.DoesNotContain("\u001b", text, StringComparison.Ordinal);
    }
}
