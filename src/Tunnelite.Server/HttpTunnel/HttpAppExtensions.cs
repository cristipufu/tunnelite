using System.Buffers;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.Server.Kestrel.Core.Features;
using Tunnelite.Protocol;

namespace Tunnelite.Server.HttpTunnel;

public static class HttpAppExtensions
{
    private const int Status425TooEarly = 425;
    private static readonly string[] SupportedMethods = ["GET", "POST", "PUT", "DELETE", "PATCH", "OPTIONS", "HEAD"];

    public static void UseHttpTunneling(this WebApplication app)
    {
        app.MapPost("/tunnelite/tunnel", (HttpContext context, [FromBody] HttpTunnelRequest payload, HttpTunnelStore tunnelStore, ILogger<Program> logger) =>
            RegisterTunnelAsync(context, payload, tunnelStore, logger));

        app.MapGet("/tunnelite/request/{requestId}", (HttpContext context, [FromRoute] Guid requestId, HttpRequestsQueue requestsQueue, ILogger<Program> logger) =>
            GetRequestBodyAsync(context, requestId, requestsQueue, logger));

        app.MapPost("/tunnelite/request/{requestId}", (HttpContext context, [FromRoute] Guid requestId, HttpRequestsQueue requestsQueue, ILogger<Program> logger) =>
            ForwardResponseBodyAsync(context, requestId, requestsQueue, logger));

        app.MapDelete("/tunnelite/request/{requestId}", (HttpContext context, [FromRoute] Guid requestId, HttpRequestsQueue requestsQueue, ILogger<Program> logger) =>
            AbortRequestAsync(context, requestId, requestsQueue, logger));

        app.MapMethods(
            pattern: "/",
            httpMethods: SupportedMethods,
            handler: (HttpContext context, IHubContext<HttpTunnelHub> hubContext, HttpRequestsQueue requestsQueue, HttpTunnelStore connectionStore, ILogger<Program> logger) =>
                TunnelRequestAsync(app, context, hubContext, requestsQueue, connectionStore, path: string.Empty, logger));

        app.MapMethods(
            pattern: "/{**path}",
            httpMethods: SupportedMethods,
            handler: (HttpContext context, IHubContext<HttpTunnelHub> hubContext, HttpRequestsQueue requestsQueue, HttpTunnelStore connectionStore, string path, ILogger<Program> logger) =>
                TunnelRequestAsync(app, context, hubContext, requestsQueue, connectionStore, path, logger));

        app.MapHub<HttpTunnelHub>("/wsshttptunnel");
    }

    private static async Task RegisterTunnelAsync(HttpContext context, HttpTunnelRequest payload, HttpTunnelStore tunnelStore, ILogger<Program> logger)
    {
        try
        {
            if (!Uri.TryCreate(payload.LocalUrl, UriKind.Absolute, out var local) || local.Scheme is not ("http" or "https"))
            {
                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                await context.Response.WriteAsync("Missing or invalid 'LocalUrl' property.");
                return;
            }

            if (payload.ClientId == Guid.Empty)
            {
                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                await context.Response.WriteAsync("Missing or invalid 'ClientId' property.");
                return;
            }

            if (EndpointIdentity.IsProtected(payload.ClientId) || EndpointIdentity.IsProtected(payload.Subdomain ?? ""))
            {
                if (!EndpointIdentity.TryDerive(EndpointIdentityMiddleware.Bearer(context), out var ownerId, out var name)
                    || ownerId != payload.ClientId || !string.Equals(name, payload.Subdomain, StringComparison.OrdinalIgnoreCase)
                    || payload.ProtocolVersion < 2)
                {
                    context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                    return;
                }
                payload.Subdomain = name;
                if (payload.RequirePairing) payload.ViewerKey = EndpointIdentity.ViewerKey(EndpointIdentityMiddleware.Bearer(context)!);
            }
            else if (payload.RequirePairing)
            {
                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                return;
            }

            // Allow the hub's OnConnected callback to finish, without retaining registrations for absent clients.
            HttpTunnelSession? session = null;
            for (var attempt = 0; attempt < 10; attempt++)
            {
                if (tunnelStore.Connections.TryGetValue(payload.ClientId, out session)
                    && (payload.ConnectionId is null || payload.ConnectionId == session.ConnectionId)) break;
                session = null;
                await Task.Delay(10, context.RequestAborted);
            }
            if (session is null) { context.Response.StatusCode = Status425TooEarly; return; }

            if (string.IsNullOrEmpty(payload.Subdomain))
            {
                do { payload.Subdomain = RandomSubdomain(); }
                while (ReservedSubdomains.Contains(payload.Subdomain) || tunnelStore.Tunnels.ContainsKey(payload.Subdomain));
            }
            else
            {
                payload.Subdomain = payload.Subdomain.ToLowerInvariant();
                if (payload.Subdomain.Length > 63 || payload.Subdomain.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '-')
                    || payload.Subdomain.StartsWith('-') || payload.Subdomain.EndsWith('-'))
                {
                    context.Response.StatusCode = StatusCodes.Status400BadRequest;
                    return;
                }

                if (ReservedSubdomains.Contains(payload.Subdomain))
                {
                    payload.Subdomain = RandomSubdomain();
                }

                // Don't hijack existing subdomain from another client.
                // 400 keeps older clients failing the registration; the code tells a current client to ask for a new name.
                if (tunnelStore.Tunnels.TryGetValue(payload.Subdomain, out var tunnel) && tunnel.ClientId != payload.ClientId)
                {
                    context.Response.StatusCode = StatusCodes.Status400BadRequest;
                    await context.Response.WriteAsJsonAsync(new { code = "subdomain_taken" });
                    return;
                }
            }

            payload.LocalUrl = payload.LocalUrl.TrimEnd(['/']);
            payload.IsLoopback = HttpTunnelStore.IsLoopbackHost(context);

            var status = await session.RegisterAsync(payload, tunnelStore, context.RequestAborted);
            if (status != StatusCodes.Status201Created) { context.Response.StatusCode = status; return; }

            var tunnelUrl = payload.IsLoopback
                ? $"{context.Request.Scheme}://{context.Request.Host}{context.Request.PathBase}"
                : $"{context.Request.Scheme}://{payload.Subdomain}.{context.Request.Host}{context.Request.PathBase}";

            context.Response.StatusCode = StatusCodes.Status201Created;
            await context.Response.WriteAsJsonAsync(new
            {
                TunnelUrl = tunnelUrl,
                payload.Subdomain,
                SupportsWebSocketClose = true,
                ProtectedEndpoint = EndpointIdentity.IsProtected(payload.ClientId),
                payload.RequirePairing,
            });
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested) { }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error creating tunnel: {Message}", ex.Message);

            if (context.Response.HasStarted) { context.Abort(); return; }
            context.Response.StatusCode = StatusCodes.Status500InternalServerError;
            await context.Response.WriteAsJsonAsync(new
            {
                Message = "An error occurred while creating the tunnel",
            });
        }
    }

    private static async Task GetRequestBodyAsync(HttpContext context, Guid requestId, HttpRequestsQueue requestsQueue, ILogger<Program> logger)
    {
        HttpContext? deferredHttpContext = null;
        try
        {
            deferredHttpContext = requestsQueue.GetHttpContext(requestId);
            if (deferredHttpContext == null)
            {
                context.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }

            context.Response.Headers.Append("X-T-Method", deferredHttpContext.Request.Method);

            foreach (var header in deferredHttpContext.Request.Headers)
            {
                context.Response.Headers.Append($"X-TR-{header.Key}", header.Value.ToString());
            }

            using var linked = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted, deferredHttpContext.RequestAborted);
            await deferredHttpContext.Request.Body.CopyToAsync(context.Response.Body, linked.Token);
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested || deferredHttpContext?.RequestAborted.IsCancellationRequested == true)
        {
            context.Abort();
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error fetching request body: {Message}", ex.Message);

            if (context.Response.HasStarted) { context.Abort(); return; }
            context.Response.StatusCode = StatusCodes.Status500InternalServerError;
            await context.Response.WriteAsJsonAsync(new
            {
                Message = "An error occurred while fetching the request body",
            });
        }
    }

    private static async Task ForwardResponseBodyAsync(HttpContext context, Guid requestId, HttpRequestsQueue requestsQueue, ILogger<Program> logger)
    {
        HttpContext? deferredHttpContext = null;
        try
        {
            deferredHttpContext = requestsQueue.ClaimResponseHttpContext(requestId);
            if (deferredHttpContext == null)
            {
                context.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }

            if (context.Request.Headers.TryGetValue("X-T-Status", out var statusCodeHeader)
                && int.TryParse(statusCodeHeader, out var statusCode))
            {
                deferredHttpContext.Response.StatusCode = statusCode;
            }
            else
            {
                deferredHttpContext.Response.StatusCode = StatusCodes.Status200OK;
            }

            // Ordinal-insensitive on purpose: header names arrive lowercased from any client that
            // normalises them, which is every browser's fetch and every HTTP/2 client.
            foreach (var header in context.Request.Headers)
            {
                if (header.Key.StartsWith("X-TR-", StringComparison.OrdinalIgnoreCase)
                    || header.Key.StartsWith("X-TC-", StringComparison.OrdinalIgnoreCase))
                {
                    var headerKey = header.Key[5..];
                    if (!NotAllowedHeaders.Contains(headerKey))
                    {
                        deferredHttpContext.Response.Headers.TryAdd(headerKey, header.Value);
                    }
                }
            }

            // SSE is a long-lived, possibly idle response transported as this request body.
            // Change limits for this transfer only; ordinary requests retain Kestrel's limits.
            if (deferredHttpContext.Response.ContentType?.Split(';')[0].Trim()
                .Equals("text/event-stream", StringComparison.OrdinalIgnoreCase) == true)
            {
                if (context.Features.Get<IHttpMinRequestBodyDataRateFeature>() is { } rate) rate.MinDataRate = null;
                if (context.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } size)
                    size.MaxRequestBodySize = null;
            }

            using var transferLifetime = CancellationTokenSource.CreateLinkedTokenSource(
                context.RequestAborted,
                deferredHttpContext.RequestAborted);
            var buffer = ArrayPool<byte>.Shared.Rent(TunnelProtocol.ChunkSize);
            try
            {
                int read;
                while ((read = await context.Request.Body.ReadAsync(buffer.AsMemory(0, TunnelProtocol.ChunkSize), transferLifetime.Token)) != 0)
                {
                    await deferredHttpContext.Response.Body.WriteAsync(buffer.AsMemory(0, read), transferLifetime.Token);
                    await deferredHttpContext.Response.Body.FlushAsync(transferLifetime.Token);
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }

            context.Response.StatusCode = StatusCodes.Status200OK;
            await context.Response.WriteAsJsonAsync(new { Message = "Ok" });
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested || deferredHttpContext?.RequestAborted.IsCancellationRequested == true)
        {
            deferredHttpContext?.Abort();
            context.Abort();
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error forwarding response body: {Message}", ex.Message);
            if (deferredHttpContext is not null)
            {
                try
                {
                    if (deferredHttpContext.Response.HasStarted) deferredHttpContext.Abort();
                    else await ServerErrorAsync(deferredHttpContext);
                }
                catch (Exception failure) when (failure is IOException or OperationCanceledException)
                { deferredHttpContext.Abort(); }
            }

            if (context.Response.HasStarted) { context.Abort(); return; }
            context.Response.StatusCode = StatusCodes.Status500InternalServerError;
            await context.Response.WriteAsJsonAsync(new
            {
                Message = "An error occurred while forwarding the response body",
            });
        }
        finally
        {
            if (deferredHttpContext is not null) await requestsQueue.CompleteAsync(requestId);
        }
    }

    private static async Task AbortRequestAsync(HttpContext context, Guid requestId, HttpRequestsQueue requestsQueue, ILogger<Program> logger)
    {
        try
        {
            var deferredHttpContext = requestsQueue.ClaimResponseHttpContext(requestId);
            if (deferredHttpContext == null)
            {
                context.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }

            if (deferredHttpContext.Response.HasStarted) deferredHttpContext.Abort();
            else await ServerErrorAsync(deferredHttpContext);

            await requestsQueue.CompleteAsync(requestId);

            context.Response.StatusCode = StatusCodes.Status200OK;
            await context.Response.WriteAsJsonAsync(new { Message = "Ok" });
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested) { }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error forwarding response body: {Message}", ex.Message);

            if (context.Response.HasStarted) { context.Abort(); return; }
            context.Response.StatusCode = StatusCodes.Status500InternalServerError;
            await context.Response.WriteAsJsonAsync(new
            {
                Message = "An error occurred while forwarding the response body",
            });
        }
    }

    static async Task TunnelRequestAsync(WebApplication app, HttpContext context, IHubContext<HttpTunnelHub> hubContext, HttpRequestsQueue requestsQueue, HttpTunnelStore tunnelStore, string path, ILogger<Program> logger)
    {
        var requestId = Guid.Empty;
        try
        {
            var host = context.Request.Host.Host;

            if (host.Length > 4 && host.StartsWith("www.", StringComparison.OrdinalIgnoreCase))
            {
                var apexHost = host[4..];
                var hostHeader = context.Request.Host.Port is int port
                    ? new HostString(apexHost, port)
                    : new HostString(apexHost);
                var targetUrl = $"{context.Request.Scheme}://{hostHeader}{context.Request.PathBase}{context.Request.Path}{context.Request.QueryString}";

                context.Response.Redirect(targetUrl, permanent: true);
                return;
            }

            if (tunnelStore.IsApexHost(host))
            {
                if (path.Equals("health", StringComparison.OrdinalIgnoreCase))
                {
                    await WriteHealthAsync(context, tunnelStore);
                    return;
                }

                await LandingSiteAsync(app, context, path);
                return;
            }

            if (path.Equals("health", StringComparison.OrdinalIgnoreCase) && System.Net.IPAddress.TryParse(host, out _))
            {
                await WriteHealthAsync(context, tunnelStore);
                return;
            }

            if (!tunnelStore.TryResolveActiveTunnel(context, out var tunnel, out var connectionId))
            {
                await NotFoundAsync(context);
                return;
            }

            requestId = Guid.NewGuid();
            using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted, connectionId.Disconnected);

            var streaming = context.Request.Headers.Accept.Any(h => h?.Contains("text/event-stream", StringComparison.OrdinalIgnoreCase) == true);
            var completionTask = requestsQueue.WaitForCompletionAsync(requestId, context, timeout: streaming ? null : TimeSpan.FromSeconds(30), lifetime.Token, tunnel.ClientId, connectionId.ConnectionId);

            await hubContext.Clients.Client(connectionId.ConnectionId).SendAsync("NewHttpConnection", new HttpConnection
            {
                RequestId = requestId,
                ContentType = context.Request.ContentType,
                Method = context.Request.Method,
                Path = $"{tunnel.LocalUrl}/{path}{context.Request.QueryString}",
            }, lifetime.Token);

            await completionTask;
        }
        catch (OperationCanceledException)
        {
            // ignore
        }
        catch (Exception ex)
        {
            if (!context.Response.HasStarted)
            {
                context.Response.StatusCode = StatusCodes.Status500InternalServerError;
                await context.Response.WriteAsync("An error occurred while processing the tunnel.");
            }

            logger.LogError(ex, "Error processing request tunnel: {Message}", ex.Message);
        }
        finally { if (requestId != Guid.Empty) await requestsQueue.CompleteAsync(requestId); }
    }

    static readonly HashSet<string> ReservedSubdomains = new(StringComparer.OrdinalIgnoreCase)
    {
        "localhost",
        "tunnelite",
        "webhooks",
        "www",
    };

    // Files that belong to the landing site. They are only served on the root domain (tunnelite.com),
    // never on tunnel subdomains, so they can't shadow a tunneled application's own robots.txt, llms.txt, etc.
    static readonly Dictionary<string, string> LandingSiteFiles = new(StringComparer.OrdinalIgnoreCase)
    {
        ["robots.txt"] = "text/plain; charset=utf-8",
        ["sitemap.xml"] = "application/xml; charset=utf-8",
        ["llms.txt"] = "text/plain; charset=utf-8",
        ["llms-full.txt"] = "text/plain; charset=utf-8",
        ["og-image.png"] = "image/png",
        ["apple-touch-icon.png"] = "image/png",
        ["favicon.ico"] = "image/x-icon",
        ["install.sh"] = "text/plain; charset=utf-8",
        ["site.css"] = "text/css; charset=utf-8",
        ["github-webhooks"] = "text/html; charset=utf-8",
        ["stripe-webhooks"] = "text/html; charset=utf-8",
        ["phone"] = "text/html; charset=utf-8",
        ["self-host"] = "text/html; charset=utf-8",
    };

    static async Task WriteHealthAsync(HttpContext context, HttpTunnelStore tunnelStore)
    {
        context.Response.Headers.CacheControl = "no-store";
        var version = typeof(HttpTunnelStore).Assembly.GetName().Version?.ToString(3) ?? "0.0.0";
        await context.Response.WriteAsJsonAsync(new { version, tunnels = tunnelStore.ActiveTunnels }, context.RequestAborted);
    }

    static async Task LandingSiteAsync(WebApplication app, HttpContext context, string path)
    {
        // Keep the existing root-domain preview URLs, including the historical 500.html name.
        // Tunnel requests never reach this branch, so these cannot shadow the local app's pages.
        var errorPreview = path.Equals("404.html", StringComparison.OrdinalIgnoreCase) ? ErrorPages.NotFound
            : path.Equals("500.html", StringComparison.OrdinalIgnoreCase) ? ErrorPages.BadGateway : null;
        if (errorPreview is not null)
        {
            context.Response.ContentType = "text/html; charset=utf-8";
            context.Response.Headers.CacheControl = "public, max-age=3600";
            await context.Response.WriteAsync(errorPreview, context.RequestAborted);
            return;
        }

        if (string.IsNullOrEmpty(path))
        {
            var filePath = Path.Combine(app.Environment.WebRootPath, "index.html");
            context.Response.ContentType = "text/html; charset=utf-8";
            await context.Response.SendFileAsync(filePath);
            return;
        }

        if (LandingSiteFiles.TryGetValue(path, out var contentType))
        {
            var diskName = path.ToLowerInvariant();
            if (contentType.StartsWith("text/html", StringComparison.OrdinalIgnoreCase) && !diskName.Contains('.'))
                diskName += ".html";
            var sitePath = Path.Combine(app.Environment.WebRootPath, diskName);
            context.Response.ContentType = contentType;
            context.Response.Headers.CacheControl = "public, max-age=3600";
            await context.Response.SendFileAsync(sitePath);
            return;
        }

        await NotFoundAsync(context);
    }

    static async Task NotFoundAsync(HttpContext context)
    {
        context.Response.StatusCode = StatusCodes.Status404NotFound;
        context.Response.ContentType = "text/html; charset=utf-8";
        await context.Response.WriteAsync(ErrorPages.NotFound, context.RequestAborted);
    }

    static async Task ServerErrorAsync(HttpContext context)
    {
        context.Response.Clear();
        context.Response.StatusCode = StatusCodes.Status502BadGateway;
        context.Response.ContentType = "text/html; charset=utf-8";
        await context.Response.WriteAsync(ErrorPages.BadGateway, context.RequestAborted);
    }

    static string RandomSubdomain(int length = 8)
    {
        const string chars = "abcdefghijklmnopqrstuvwxyz0123456789";
        return new(Enumerable.Range(0, length).Select(_ => chars[System.Security.Cryptography.RandomNumberGenerator.GetInt32(chars.Length)]).ToArray());
    }

    // Case-insensitive for the same reason the prefixes above are: these names arrive lowercased from
    // any client that normalises them, and a hop-by-hop header that slips the filter lands on the
    // response.
    static readonly HashSet<string> NotAllowedHeaders = new(StringComparer.OrdinalIgnoreCase)
        { "Connection", "Transfer-Encoding", "Keep-Alive", "Upgrade", "Proxy-Connection" };
}
