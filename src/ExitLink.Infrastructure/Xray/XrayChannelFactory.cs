using Grpc.Net.Client;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace ExitLink.Infrastructure.Xray;

/// <summary>
/// 单例 GrpcChannel，复用 HTTP/2 连接 + keepalive。
/// </summary>
public sealed class XrayChannelFactory(IOptions<XrayOptions> opts, ILogger<XrayChannelFactory> log) : IDisposable
{
    private readonly Lazy<GrpcChannel> _channel = new(() =>
    {
        var ep = opts.Value.GrpcEndpoint;
        log.LogInformation("Creating Xray gRPC channel: {Endpoint}", ep);

        var handler = new SocketsHttpHandler
        {
            EnableMultipleHttp2Connections = true,
            KeepAlivePingDelay = TimeSpan.FromSeconds(30),
            KeepAlivePingTimeout = TimeSpan.FromSeconds(10),
            KeepAlivePingPolicy = HttpKeepAlivePingPolicy.WithActiveRequests
        };

        return GrpcChannel.ForAddress(ep, new GrpcChannelOptions
        {
            HttpHandler = handler,
            MaxReceiveMessageSize = 32 * 1024 * 1024,
            ThrowOperationCanceledOnCancellation = true
        });
    });

    public GrpcChannel Channel => _channel.Value;

    public void Dispose()
    {
        if (_channel.IsValueCreated) _channel.Value.Dispose();
    }
}
