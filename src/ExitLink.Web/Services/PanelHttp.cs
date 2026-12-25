using System.Buffers;
using System.Net;
using Microsoft.AspNetCore.Connections;
using Microsoft.AspNetCore.Http.Extensions;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.AspNetCore.Server.Kestrel.Https;

namespace ExitLink.Web.Services;

internal static class PanelHttp
{
    // HTTP on :5080 never reaches :80. Peek before the TLS handshake, then let Kestrel
    // parse both kinds of requests. The first application middleware gates cleartext.
    public static void ConfigureEndpoint(ListenOptions endpoint, PanelTls tls)
    {
        ConnectionDelegate? http = null;
        endpoint.Use(https => async connection =>
        {
            var input = connection.Transport.Input;
            byte first;
            using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(connection.ConnectionClosed))
            {
                timeout.CancelAfter(TimeSpan.FromSeconds(10));
                try
                {
                    var read = await input.ReadAtLeastAsync(1, timeout.Token);
                    var found = new SequenceReader<byte>(read.Buffer).TryPeek(out first);
                    input.AdvanceTo(read.Buffer.Start);
                    if (!found || read.IsCanceled) return;
                }
                catch (OperationCanceledException) when (timeout.IsCancellationRequested) { return; }
            }
            await (first is >= (byte)'A' and <= (byte)'Z' ? http! : https)(connection);
        });
        endpoint.UseHttps(new TlsHandshakeCallbackOptions { OnConnection = tls.Handshake });
        // Kestrel builds the chain in reverse order. Only skip UseHttps for cleartext.
        endpoint.Use(next => http = next);
    }

    public static void RequireHttps(IApplicationBuilder app, IPAddress? address) =>
        app.Use((context, next) => context.Features.Get<ITlsConnectionFeature>() is null
            ? Redirect(context, address) : next(context));

    public static Task Redirect(HttpContext context, IPAddress? address)
    {
        var request = context.Request;
        var response = context.Response;
        response.Headers.CacheControl = "no-store";
        response.Headers.Connection = "close";
        // Never echo an untrusted Host or replay a plaintext form submission.
        address ??= context.Connection.LocalIpAddress;
        if (address is null || (!HttpMethods.IsGet(request.Method) && !HttpMethods.IsHead(request.Method)))
            response.StatusCode = StatusCodes.Status400BadRequest;
        else
            response.Redirect($"https://{address}:5080{request.GetEncodedPathAndQuery()}", preserveMethod: true, permanent: false);
        return Task.CompletedTask;
    }
}
