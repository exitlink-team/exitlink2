using System.Net;
using System.Net.Sockets;
using ExitLink.Infrastructure.Xray;
using Microsoft.AspNetCore.Connections;
using Microsoft.AspNetCore.Server.Kestrel.Core;

namespace ExitLink.Web.Services;

// A separate HTTP-only host keeps port 80 optional and never exposes panel endpoints.
internal sealed class PanelHttpListener(IPEndPoint endpoint, IPAddress? address,
    ILogger<PanelHttpListener> logger, Func<int, CancellationToken, Task<bool>>? reserved = null)
    : IHostedService, IXrayPortListener, IAsyncDisposable
{
    private const string Prefix = "/.well-known/acme-challenge/";
    private readonly SemaphoreSlim gate = new(1, 1);
    private WebApplication? listener;
    private sealed record Proof(string Path, string Answer);
    private volatile Proof? current;
    private bool unavailable;
    public int Port => endpoint.Port;

    public async Task StartAsync(CancellationToken ct)
    {
        try { await SetReservedAsync(reserved != null && await reserved(Port, ct), ct); }
        catch (Exception e) when (!ct.IsCancellationRequested)
        {
            unavailable = true;
            logger.LogWarning("无法检查 HTTP 跳转端口，跳过监听 ({Reason})。", e.GetType().Name);
        }
    }

    public Task StopAsync(CancellationToken ct) => SetReservedAsync(true, ct);
    public async ValueTask DisposeAsync() => await StopAsync(CancellationToken.None);

    public async Task SetReservedAsync(bool isReserved, CancellationToken ct)
    {
        await gate.WaitAsync(ct);
        try
        {
            unavailable = isReserved;
            if (isReserved && listener is { } active)
            {
                listener = null;
                try { await active.StopAsync(TimeSpan.FromSeconds(2)); }
                finally { await active.DisposeAsync(); }
            }
            else if (!isReserved && listener is null)
            {
                try
                {
                    if (!await TryListenAsync(ct))
                        logger.LogWarning("TCP {Port} 已被占用，跳过该端口的 HTTP 跳转。", Port);
                }
                catch (Exception e) when (!ct.IsCancellationRequested)
                {
                    logger.LogWarning("无法启动 HTTP 跳转 ({Reason})，HTTPS 面板不受影响。", e.GetType().Name);
                }
            }
        }
        finally { gate.Release(); }
    }

    public async Task<bool> TryServeProofAsync(string token, string answer, Func<Task> validate, CancellationToken ct)
    {
        await gate.WaitAsync(ct);
        try
        {
            if (unavailable || (listener is null && !await TryListenAsync(ct))) return false;
            if (current != null) throw new InvalidOperationException("HTTP-01 already in progress.");
            current = new Proof(Prefix + token, answer);
        }
        finally { gate.Release(); }
        try { await validate(); }
        finally { current = null; }
        return true;
    }

    private async Task<bool> TryListenAsync(CancellationToken ct)
    {
        var app = BuildListener(endpoint, _ => { });
        app.Run(HandleAsync);
        try
        {
            if (!await TryStartAsync(app, ct)) return false;
            listener = app;
            return true;
        }
        finally { if (listener is null) await app.DisposeAsync(); }
    }

    private Task HandleAsync(HttpContext context)
    {
        var path = context.Request.Path.Value ?? "";
        if (!path.StartsWith(Prefix, StringComparison.Ordinal)) return PanelHttp.Redirect(context, address);
        var challenge = current;
        if (challenge is not null && HttpMethods.IsGet(context.Request.Method) && path == challenge.Path)
        {
            context.Response.ContentType = "application/octet-stream";
            context.Response.Headers.CacheControl = "no-store";
            return context.Response.WriteAsync(challenge.Answer, context.RequestAborted);
        }
        context.Response.StatusCode = StatusCodes.Status404NotFound;
        return Task.CompletedTask;
    }

    internal static WebApplication BuildListener(IPEndPoint bind, Action<ListenOptions> configure)
    {
        var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions());
        builder.WebHost.UseKestrelCore().UseSockets().ConfigureKestrel(server =>
        {
            server.AddServerHeader = false;
            server.Limits.MaxConcurrentConnections = 64;
            server.Limits.RequestHeadersTimeout = TimeSpan.FromSeconds(5);
            server.Limits.KeepAliveTimeout = TimeSpan.FromSeconds(10);
            server.Listen(bind, configure);
        });
        return builder.Build();
    }

    internal static async Task<bool> TryStartAsync(WebApplication app, CancellationToken ct)
    {
        try { await app.StartAsync(ct); return true; }
        catch (IOException ex) when (ex.InnerException is AddressInUseException ||
            ex.GetBaseException() is SocketException { SocketErrorCode: SocketError.AddressAlreadyInUse })
        {
            return false;
        }
    }
}
