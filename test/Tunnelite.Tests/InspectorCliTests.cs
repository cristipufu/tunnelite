using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Tunnelite.Tests.Infrastructure;

namespace Tunnelite.Tests;

[Trait("Category", "Cli")]
public class InspectorCliTests(BareTunnelHost host) : IClassFixture<BareTunnelHost>
{
    [CliFact]
    public async Task The_inspector_lists_a_forwarded_request_and_replay_hits_the_local_app()
    {
        await using var cli = await RunningCli.StartAsync(host, json: false, name: null);
        await cli.WaitForAsync(cli.Output, "Public URL: ");
        var inspectorLine = await cli.WaitForAsync(cli.Output, "Inspector: ");
        var inspectorUrl = inspectorLine["Inspector: ".Length..].Trim();
        Assert.StartsWith("http://127.0.0.1:", inspectorUrl, StringComparison.Ordinal);

        using var http = new HttpClient { Timeout = TestData.Timeout };
        using var echo = new HttpRequestMessage(HttpMethod.Post, host.PublicUrl + "/echo")
        {
            Content = new StringContent("ping-inspector"),
        };
        using var echoed = await http.SendAsync(echo);
        Assert.Equal(HttpStatusCode.Created, echoed.StatusCode);
        Assert.Equal("ping-inspector", await echoed.Content.ReadAsStringAsync());

        string page;
        using (var timeout = new CancellationTokenSource(TestData.Timeout))
        {
            while (true)
            {
                page = await http.GetStringAsync(inspectorUrl);
                if (page.Contains("ping-inspector", StringComparison.Ordinal)) break;
                timeout.Token.ThrowIfCancellationRequested();
                await Task.Delay(50, timeout.Token);
            }
        }
        Assert.Contains("Request inspector", page, StringComparison.Ordinal);
        Assert.Contains("POST", page, StringComparison.Ordinal);
        Assert.Contains("/echo", page, StringComparison.Ordinal);
        Assert.Contains(">201<", page, StringComparison.Ordinal);
        var id = Regex.Match(page, "action=\"/[^\"]+/replay/(\\d+)\"").Groups[1].Value;
        Assert.False(string.IsNullOrEmpty(id));

        using var replayClient = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TestData.Timeout };
        using var replay = await replayClient.PostAsync(inspectorUrl + "/replay/" + id, content: null);
        Assert.Equal(HttpStatusCode.SeeOther, replay.StatusCode);
        Assert.Contains("Replayed " + id + ": 201", await replay.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        var location = replay.Headers.Location;
        Assert.NotNull(location);
        var replayedPage = await http.GetStringAsync(location.IsAbsoluteUri ? location : new Uri(new Uri(inspectorUrl), location));
        Assert.Contains("Replay sent.", replayedPage, StringComparison.Ordinal);

        using var leaked = await http.GetAsync(host.PublicUrl + new Uri(inspectorUrl).AbsolutePath);
        Assert.Equal(HttpStatusCode.NotFound, leaked.StatusCode);
        Assert.DoesNotContain("Request inspector", await leaked.Content.ReadAsStringAsync(), StringComparison.Ordinal);

        using var rebound = new HttpRequestMessage(HttpMethod.Get, inspectorUrl);
        rebound.Headers.Host = "evil.example";
        using var rejectedRebind = await http.SendAsync(rebound);
        Assert.Equal((HttpStatusCode)421, rejectedRebind.StatusCode);

        await cli.QuitAsync();
    }

    [CliFact]
    public async Task Json_mode_prints_the_url_on_stdout_and_stays_alive()
    {
        var directory = Path.Combine(Path.GetTempPath(), "tunnelite-cli-json-" + Guid.NewGuid());
        var path = Path.Combine(directory, "hooks.json");
        try
        {
            await using var cli = await RunningCli.StartAsync(host, json: true, name: "hooks", identityFile: path);
            var line = await cli.WaitForAsync(cli.Stdout, "{");
            Assert.False(cli.HasExited);
            Assert.DoesNotContain("\u001b", line, StringComparison.Ordinal);
            Assert.DoesNotContain("Public URL", line, StringComparison.Ordinal);
            Assert.DoesNotContain("\n", line, StringComparison.Ordinal);

            using var document = JsonDocument.Parse(line);
            var root = document.RootElement;
            Assert.Equal("ready", root.GetProperty("event").GetString());
            var url = root.GetProperty("url").GetString();
            var subdomain = root.GetProperty("subdomain").GetString();
            Assert.False(string.IsNullOrEmpty(url));
            Assert.False(string.IsNullOrEmpty(subdomain));
            Assert.StartsWith("http://", url, StringComparison.Ordinal);
            Assert.Equal("hooks", root.GetProperty("name").GetString());
            Assert.StartsWith("http://127.0.0.1:", root.GetProperty("inspector").GetString(), StringComparison.Ordinal);

            await cli.WaitForAsync(cli.Stderr, "Public URL: ");
            await cli.QuitAsync();
            Assert.DoesNotContain(cli.Stdout, entry => entry.Contains("Public URL", StringComparison.Ordinal) || entry.Contains('\u001b') || entry.Contains("Tunnelite |", StringComparison.Ordinal));
            Assert.All(cli.Stdout, entry =>
            {
                using var parsed = JsonDocument.Parse(entry);
                Assert.False(string.IsNullOrEmpty(parsed.RootElement.GetProperty("url").GetString()));
            });
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    private sealed class RunningCli : IAsyncDisposable
    {
        private readonly Process _process;
        private RunningCli(Process process) => _process = process;

        public ConcurrentQueue<string> Output { get; } = new();
        public ConcurrentQueue<string> Stdout { get; } = new();
        public ConcurrentQueue<string> Stderr { get; } = new();
        public bool HasExited => _process.HasExited;

        public static async Task<RunningCli> StartAsync(BareTunnelHost host, bool json, string? name, string? identityFile = null)
        {
            var info = new ProcessStartInfo(Environment.GetEnvironmentVariable(CliFactAttribute.EnvironmentVariable)!)
            {
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
            };
            info.ArgumentList.Add(host.App.Url);
            info.ArgumentList.Add("--publicUrl");
            info.ArgumentList.Add(host.PublicUrl);
            if (json) info.ArgumentList.Add("--json");
            if (name is not null)
            {
                info.ArgumentList.Add("--name");
                info.ArgumentList.Add(name);
            }
            if (identityFile is not null)
            {
                info.ArgumentList.Add("--identity-file");
                info.ArgumentList.Add(identityFile);
            }

            var process = new Process { StartInfo = info };
            var running = new RunningCli(process);
            process.OutputDataReceived += (_, e) =>
            {
                if (e.Data is null) return;
                running.Stdout.Enqueue(e.Data);
                running.Output.Enqueue(e.Data);
            };
            process.ErrorDataReceived += (_, e) =>
            {
                if (e.Data is null) return;
                running.Stderr.Enqueue(e.Data);
                running.Output.Enqueue(e.Data);
            };
            process.Start();
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
            try
            {
                await running.WaitForAsync(json ? running.Stdout : running.Output, json ? "{" : "Inspector: ");
                return running;
            }
            catch
            {
                await running.DisposeAsync();
                throw;
            }
        }

        public async Task<string> WaitForAsync(ConcurrentQueue<string> lines, string prefix)
        {
            using var timeout = new CancellationTokenSource(TestData.Timeout);
            while (!timeout.IsCancellationRequested)
            {
                var line = lines.FirstOrDefault(entry => entry.StartsWith(prefix, StringComparison.Ordinal));
                if (line is not null) return line;
                if (_process.HasExited) throw new InvalidOperationException("CLI exited before " + prefix + ": " + string.Join("\n", Output));
                await Task.Delay(50, timeout.Token);
            }
            throw new TimeoutException("CLI did not print " + prefix);
        }

        public async Task QuitAsync()
        {
            await _process.StandardInput.WriteLineAsync("q");
            await _process.StandardInput.FlushAsync();
            await _process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(0, _process.ExitCode);
        }

        public async ValueTask DisposeAsync()
        {
            if (!_process.HasExited)
            {
                _process.Kill(entireProcessTree: true);
                await _process.WaitForExitAsync();
            }
            _process.Dispose();
        }
    }
}
