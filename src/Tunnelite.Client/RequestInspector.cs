using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using Tunnelite.Sdk;

namespace Tunnelite.Client;

/// <summary>Loopback page for the request log. It is not registered with the relay.</summary>
internal sealed class RequestInspector : IAsyncDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly RequestLog _log;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly HttpClient _replay;
    private readonly bool _allowUntrustedLocalCertificates;
    private readonly string _token;
    private int _port;
    private Task? _accept;

    private RequestInspector(RequestLog log, bool allowUntrustedLocalCertificates)
    {
        _log = log;
        _allowUntrustedLocalCertificates = allowUntrustedLocalCertificates;
        var handler = new HttpClientHandler { UseCookies = false, AllowAutoRedirect = false };
        if (allowUntrustedLocalCertificates)
            handler.ServerCertificateCustomValidationCallback = HttpClientHandler.DangerousAcceptAnyServerCertificateValidator;
        _replay = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(30) };
        _token = Convert.ToBase64String(RandomNumberGenerator.GetBytes(16)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }

    public string Url { get; private set; } = "";

    public static RequestInspector Start(RequestLog log, bool allowUntrustedLocalCertificates = false)
    {
        var inspector = new RequestInspector(log, allowUntrustedLocalCertificates);
        inspector._listener.Start();
        inspector._port = ((IPEndPoint)inspector._listener.LocalEndpoint).Port;
        inspector.Url = $"http://127.0.0.1:{inspector._port}/{inspector._token}";
        inspector._accept = Task.Run(() => inspector.AcceptAsync(inspector._lifetime.Token));
        return inspector;
    }

    public async Task<string> ReplayAsync(long id, CancellationToken cancellationToken)
    {
        if (!_log.TryGet(id, out var entry) || entry is null) return "No request " + id + ".";
        var exchange = entry.Exchange;
        if (!Uri.TryCreate(exchange.Path, UriKind.Absolute, out var target)) return "That request has no local URL.";
        if (_allowUntrustedLocalCertificates && !target.IsLoopback)
            return "Untrusted certificates are allowed only on loopback.";
        using var message = new HttpRequestMessage(new HttpMethod(string.IsNullOrEmpty(exchange.Method) ? "GET" : exchange.Method), target);
        if (exchange.RequestBody.Length > 0 || MethodHasBody(exchange.Method))
        {
            message.Content = new ByteArrayContent(exchange.RequestBody);
        }
        foreach (var header in exchange.RequestHeaders)
        {
            if (!message.Headers.TryAddWithoutValidation(header.Name, header.Value))
            {
                message.Content ??= new ByteArrayContent(exchange.RequestBody);
                message.Content.Headers.TryAddWithoutValidation(header.Name, header.Value);
            }
        }
        using var response = await _replay.SendAsync(message, cancellationToken);
        var note = exchange.RequestBodyTruncated ? " Captured body was truncated." : "";
        return $"Replayed {id}: {(int)response.StatusCode}.{note}";
    }

    internal static string Render(string token, IReadOnlyList<LoggedRequest> entries, string? note)
    {
        var rows = new StringBuilder();
        for (var index = entries.Count - 1; index >= 0; index--)
        {
            var entry = entries[index];
            var exchange = entry.Exchange;
            rows.Append("<article class=\"row\"><header><span class=\"id\">#").Append(entry.Id).Append("</span> ")
                .Append(Text(exchange.Method, 12)).Append(' ').Append(Text(PathOf(exchange.Path), 240))
                .Append(" <span class=\"status\">").Append(exchange.Status).Append("</span> <time>")
                .Append(Text(entry.At.ToString("HH:mm:ss"), 16)).Append("</time></header>");
            if (exchange.RequestBody.Length > 0)
                rows.Append("<pre>").Append(Text(BodyText(exchange.RequestBody), 4000)).Append("</pre>");
            if (exchange.RequestBodyTruncated)
                rows.Append("<p class=\"note\">Request body capped at ").Append(HttpExchange.BodyCap).Append(" bytes.</p>");
            AppendHeaders(rows, "Request headers", exchange.RequestHeaders);
            if (exchange.ResponseHeaders.Count > 0 || exchange.ResponseBody.Length > 0)
            {
                rows.Append("<details><summary>Response (").Append(exchange.Status).Append(")</summary>");
                AppendHeaders(rows, "Response headers", exchange.ResponseHeaders);
                if (exchange.ResponseBody.Length > 0)
                    rows.Append("<pre>").Append(Text(BodyText(exchange.ResponseBody), 4000)).Append("</pre>");
                if (exchange.ResponseBodyTruncated)
                    rows.Append("<p class=\"note\">Response body capped at ").Append(HttpExchange.BodyCap).Append(" bytes.</p>");
                rows.Append("</details>");
            }
            rows.Append("<form method=\"post\" action=\"/").Append(token).Append("/replay/").Append(entry.Id).Append("\"><button>Replay</button></form></article>");
        }
        if (entries.Count == 0) rows.Append("<p>Waiting for requests.</p>");
        var banner = string.IsNullOrEmpty(note) ? "" : "<p class=\"note\">" + Text(note, 240) + "</p>";
        return """
            <!DOCTYPE html>
            <html lang="en"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width, initial-scale=1">
            <title>Request inspector</title>
            <style>
            body{margin:0;font:15px/1.45 ui-sans-serif,system-ui,sans-serif;background:#f8fafc;color:#0f172a}
            main{max-width:880px;margin:0 auto;padding:24px}
            h1{font-size:22px;margin:0 0 8px} p{margin:0 0 12px;color:#475569}
            .row{background:#fff;border:1px solid rgba(15,23,42,.08);border-radius:12px;padding:12px 14px;margin:0 0 12px}
            .id,.status{font-weight:700} pre{white-space:pre-wrap;word-break:break-word;background:#f1f5f9;padding:8px;border-radius:8px;margin:8px 0}
            details{margin:8px 0;color:#334155} summary{cursor:pointer;font-size:13px;font-weight:600}
            button{font:inherit;background:#2563eb;color:#fff;border:0;border-radius:8px;padding:6px 12px;cursor:pointer;margin-top:6px}
            .note{color:#9a3412}
            </style></head><body><main><h1>Request inspector</h1>
            <p>This page is on your computer. Replay sends the captured request to the local app.</p>
            """ + banner + rows + "</main></body></html>";
    }

    private static void AppendHeaders(StringBuilder builder, string label, IReadOnlyList<HttpHeader> headers)
    {
        if (headers.Count == 0) return;
        builder.Append("<details><summary>").Append(label).Append(" (").Append(headers.Count).Append(")</summary><pre>");
        for (var i = 0; i < headers.Count; i++)
        {
            if (i > 0) builder.Append('\n');
            builder.Append(Text(headers[i].Name, 120)).Append(": ").Append(Text(headers[i].Value, 1024));
        }
        builder.Append("</pre></details>");
    }

    public async ValueTask DisposeAsync()
    {
        await _lifetime.CancelAsync();
        _listener.Stop();
        if (_accept is not null) try { await _accept; } catch (OperationCanceledException) { }
        _replay.Dispose();
        _lifetime.Dispose();
    }

    private async Task AcceptAsync(CancellationToken cancellationToken)
    {
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                var client = await _listener.AcceptTcpClientAsync(cancellationToken);
                _ = HandleAsync(client, cancellationToken);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch (SocketException) when (cancellationToken.IsCancellationRequested) { }
    }

    private async Task HandleAsync(TcpClient client, CancellationToken cancellationToken)
    {
        using (client)
        {
            if (client.Client.RemoteEndPoint is not IPEndPoint remote || !IPAddress.IsLoopback(remote.Address)) return;
            try
            {
                using var stream = client.GetStream();
                using var readLimit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                readLimit.CancelAfter(TimeSpan.FromSeconds(5));
                var headerBytes = await ReadUntilHeadersAsync(stream, readLimit.Token);
                var headerText = Encoding.ASCII.GetString(headerBytes);
                var lineEnd = headerText.IndexOf("\r\n", StringComparison.Ordinal);
                if (lineEnd <= 0) { await WriteAsync(stream, 400, "text/plain", "Bad request"); return; }
                if (!HasLoopbackHostHeader(headerText, _port))
                {
                    await WriteAsync(stream, 421, "text/plain", "Misdirected request");
                    return;
                }
                var parts = headerText[..lineEnd].Split(' ');
                if (parts.Length < 2) { await WriteAsync(stream, 400, "text/plain", "Bad request"); return; }
                var target = parts[1].Split('?')[0];
                var prefix = "/" + _token;
                if (!target.Equals(prefix, StringComparison.Ordinal) && !target.StartsWith(prefix + "/", StringComparison.Ordinal))
                {
                    await WriteAsync(stream, 404, "text/plain", "Not found");
                    return;
                }
                var rest = target.Length == prefix.Length ? "" : target[(prefix.Length + 1)..];
                if (parts[0].Equals("GET", StringComparison.OrdinalIgnoreCase) && rest.Length == 0)
                {
                    var note = parts[1].Contains("?replayed=", StringComparison.Ordinal) ? "Replay sent." : null;
                    await WriteAsync(stream, 200, "text/html; charset=utf-8", Render(_token, _log.Snapshot(), note));
                    return;
                }
                if (parts[0].Equals("POST", StringComparison.OrdinalIgnoreCase) && rest.StartsWith("replay/", StringComparison.Ordinal)
                    && long.TryParse(rest["replay/".Length..], out var id))
                {
                    var message = await ReplayAsync(id, cancellationToken);
                    await WriteAsync(stream, 303, "text/plain", message, "/" + _token + "?replayed=" + id);
                    return;
                }
                await WriteAsync(stream, 404, "text/plain", "Not found");
            }
            catch (Exception) when (!cancellationToken.IsCancellationRequested) { }
        }
    }

    private static bool HasLoopbackHostHeader(string headerText, int port)
    {
        foreach (var line in headerText.Split("\r\n"))
        {
            if (!line.StartsWith("Host:", StringComparison.OrdinalIgnoreCase)) continue;
            var host = line[5..].Trim();
            return host.Equals($"127.0.0.1:{port}", StringComparison.OrdinalIgnoreCase)
                || host.Equals($"localhost:{port}", StringComparison.OrdinalIgnoreCase)
                || host.Equals($"[::1]:{port}", StringComparison.OrdinalIgnoreCase)
                || host.Equals("127.0.0.1", StringComparison.OrdinalIgnoreCase)
                || host.Equals("localhost", StringComparison.OrdinalIgnoreCase);
        }
        return false;
    }

    private static async Task<byte[]> ReadUntilHeadersAsync(NetworkStream stream, CancellationToken cancellationToken)
    {
        using var buffer = new MemoryStream();
        var chunk = new byte[1024];
        while (buffer.Length < 16384)
        {
            var read = await stream.ReadAsync(chunk, cancellationToken);
            if (read == 0) break;
            buffer.Write(chunk, 0, read);
            var data = buffer.GetBuffer();
            var length = (int)buffer.Length;
            for (var index = 0; index + 3 < length; index++)
            {
                if (data[index] == '\r' && data[index + 1] == '\n' && data[index + 2] == '\r' && data[index + 3] == '\n')
                    return buffer.ToArray();
            }
        }
        return buffer.ToArray();
    }

    private static async Task WriteAsync(NetworkStream stream, int status, string contentType, string body, string? location = null)
    {
        var payload = Encoding.UTF8.GetBytes(body);
        var head = new StringBuilder()
            .Append("HTTP/1.1 ").Append(status).Append(status == 303 ? " See Other" : status == 200 ? " OK" : " Result").Append("\r\n")
            .Append("Content-Type: ").Append(contentType).Append("\r\n")
            .Append("Content-Length: ").Append(payload.Length).Append("\r\n")
            .Append("Content-Security-Policy: default-src 'none'; style-src 'unsafe-inline'; form-action 'self'\r\n")
            .Append("Referrer-Policy: no-referrer\r\n")
            .Append("X-Content-Type-Options: nosniff\r\n")
            .Append("Connection: close\r\n");
        if (location is not null) head.Append("Location: ").Append(location).Append("\r\n");
        head.Append("\r\n");
        await stream.WriteAsync(Encoding.ASCII.GetBytes(head.ToString()));
        await stream.WriteAsync(payload);
    }

    private static string PathOf(string path)
    {
        if (Uri.TryCreate(path, UriKind.Absolute, out var uri)) return uri.PathAndQuery;
        return path;
    }

    private static string BodyText(byte[] body)
    {
        if (body.Length == 0) return "";
        if (Array.IndexOf(body, (byte)0) >= 0) return body.Length + " bytes";
        return Encoding.UTF8.GetString(body);
    }

    private static string Text(string? value, int limit)
    {
        var text = new StringBuilder();
        foreach (var rune in (value ?? "").EnumerateRunes())
        {
            if (rune.Value is not ('\n' or '\t' or '\r') && (Rune.IsControl(rune) || Rune.GetUnicodeCategory(rune) == System.Globalization.UnicodeCategory.Format))
                continue;
            if (text.Length + rune.Utf16SequenceLength > limit) break;
            text.Append(rune);
        }
        return WebUtility.HtmlEncode(text.ToString());
    }

    private static bool MethodHasBody(string method) =>
        method.Equals("POST", StringComparison.OrdinalIgnoreCase)
        || method.Equals("PUT", StringComparison.OrdinalIgnoreCase)
        || method.Equals("PATCH", StringComparison.OrdinalIgnoreCase);
}
