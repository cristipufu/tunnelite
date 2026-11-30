using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.SignalR.Client;
using Tunnelite.Sdk;
using Tunnelite.Tests.Infrastructure;

namespace Tunnelite.Tests;

[Trait("Category", "Cli")]
public class NamedTunnelCliTests(BareTunnelHost host) : IClassFixture<BareTunnelHost>
{
    [CliFact]
    public async Task A_named_public_tunnel_keeps_a_protected_address_that_other_clients_cannot_claim()
    {
        var directory = Path.Combine(Path.GetTempPath(), "tunnelite-cli-name-" + Guid.NewGuid());
        var path = Path.Combine(directory, "stripe.json");
        try
        {
            string subdomain;
            string secret;
            await using (var first = await RunningCli.StartAsync(host, path))
            {
                using var state = JsonDocument.Parse(await File.ReadAllTextAsync(path));
                secret = state.RootElement.GetProperty("secret").GetString()!;
                var identity = new TunnelIdentity(secret);
                subdomain = identity.Subdomain;
                Assert.StartsWith("p-", subdomain, StringComparison.Ordinal);
                if (!OperatingSystem.IsWindows())
                    Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(path));
                await AssertHelloAsync(subdomain);
                await first.QuitAsync();
            }

            // Even while the owner CLI is offline, an unauthenticated client cannot squat the protected subdomain.
            var squatterId = Guid.NewGuid();
            await using (var squatterHub = new HubConnectionBuilder()
                .WithUrl($"{host.PublicUrl}/wsshttptunnel?clientId={squatterId}").Build())
            {
                await squatterHub.StartAsync().WaitAsync(TestData.Timeout);
                using var http = new HttpClient { Timeout = TestData.Timeout };
                using var hijack = await http.PostAsJsonAsync($"{host.PublicUrl}/tunnelite/tunnel", new
                {
                    clientId = squatterId,
                    subdomain,
                    localUrl = host.App.Url,
                    protocolVersion = 2,
                    connectionId = squatterHub.ConnectionId,
                });
                Assert.Equal(HttpStatusCode.Unauthorized, hijack.StatusCode);
            }

            await using (var second = await RunningCli.StartAsync(host, path))
            {
                using var restored = JsonDocument.Parse(await File.ReadAllTextAsync(path));
                Assert.Equal(secret, restored.RootElement.GetProperty("secret").GetString());
                await AssertHelloAsync(subdomain);
                await second.QuitAsync();
            }
        }
        finally { if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true); }
    }

    private async Task AssertHelloAsync(string subdomain)
    {
        using var http = new HttpClient { Timeout = TestData.Timeout };
        using var request = new HttpRequestMessage(HttpMethod.Get, host.PublicUrl + "/hello");
        request.Headers.Host = subdomain + ".localhost";
        using var response = await http.SendAsync(request);
        Assert.Equal("hello from local app", await response.Content.ReadAsStringAsync());
    }

    private sealed class RunningCli : IAsyncDisposable
    {
        private readonly Process _process;
        private readonly ConcurrentQueue<string> _output = new();
        private RunningCli(Process process) => _process = process;

        public static async Task<RunningCli> StartAsync(BareTunnelHost host, string path)
        {
            var info = new ProcessStartInfo(Environment.GetEnvironmentVariable(CliFactAttribute.EnvironmentVariable)!)
            {
                RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false,
            };
            foreach (var arg in new[] { host.App.Url, "--publicUrl", host.PublicUrl, "--name", "stripe", "--identity-file", path })
                info.ArgumentList.Add(arg);
            var process = new Process { StartInfo = info };
            var running = new RunningCli(process);
            process.OutputDataReceived += (_, e) => { if (e.Data is not null) running._output.Enqueue(e.Data); };
            process.ErrorDataReceived += (_, e) => { if (e.Data is not null) running._output.Enqueue(e.Data); };
            process.Start();
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
            try
            {
                await running.WaitForAsync("Public URL: ");
                return running;
            }
            catch { await running.DisposeAsync(); throw; }
        }

        public async Task<string> WaitForAsync(string prefix)
        {
            using var timeout = new CancellationTokenSource(TestData.Timeout);
            while (!timeout.IsCancellationRequested)
            {
                var line = _output.FirstOrDefault(s => s.StartsWith(prefix, StringComparison.Ordinal));
                if (line is not null) return line;
                if (_process.HasExited) throw new InvalidOperationException("CLI exited before " + prefix + ": " + string.Join("\n", _output));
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
            if (!_process.HasExited) { _process.Kill(entireProcessTree: true); await _process.WaitForExitAsync(); }
            _process.Dispose();
        }
    }
}
