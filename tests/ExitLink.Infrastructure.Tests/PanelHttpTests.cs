using System.Net;
using System.Net.Sockets;
using ExitLink.Web.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace ExitLink.Infrastructure.Tests;

public sealed class PanelHttpTests
{
    private static readonly IPAddress Address = IPAddress.Parse("192.0.2.7");

    [Fact]
    public async Task SamePort_RedirectsBeforeAllPanelRoutes_AndKeepsHttps()
    {
        var ct = TestContext.Current.CancellationToken;
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var tls = new PanelTls(dir.FullName, Address, PanelCertificate.Ensure(dir.FullName, Address));
            await using var app = PanelHttpListener.BuildListener(new IPEndPoint(IPAddress.Loopback, 0),
                endpoint => PanelHttp.ConfigureEndpoint(endpoint, tls));
            PanelHttp.RequireHttps(app, Address);
            var calls = 0;
            app.Run(context =>
            {
                Interlocked.Increment(ref calls);
                return context.Response.WriteAsync("secure", context.RequestAborted);
            });
            await app.StartAsync(ct);
            try
            {
                var url = new Uri(Assert.Single(app.Urls));
                using var client = new HttpClient(new HttpClientHandler
                {
                    UseProxy = false, AllowAutoRedirect = false,
                    ServerCertificateCustomValidationCallback = (_, cert, _, _) => cert?.MatchesHostname("127.0.0.1") == true
                });
                await CheckRedirectAsync(client, new UriBuilder(url) { Scheme = "http" }.Uri, ct);
                Assert.Equal(0, calls);
                Assert.Equal("secure", await client.GetStringAsync(url, ct));
                Assert.Equal(1, calls);
            }
            finally { await app.StopAsync(ct); }
        }
        finally { dir.Delete(recursive: true); }
    }

    [Fact]
    public async Task HttpOnly_YieldsPortToXray_ThenResumesRedirect()
    {
        var ct = TestContext.Current.CancellationToken;
        using var other = new TcpListener(IPAddress.Loopback, 0);
        other.Start();
        var endpoint = (IPEndPoint)other.LocalEndpoint;
        await using var listener = new PanelHttpListener(endpoint, Address, NullLogger<PanelHttpListener>.Instance);
        await listener.StartAsync(ct);
        Assert.True(other.Server.IsBound);
        other.Stop();
        using var client = new HttpClient(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false });
        await listener.SetReservedAsync(false, ct);
        await CheckRedirectAsync(client, new Uri($"http://{endpoint}"), ct);
        await listener.SetReservedAsync(true, ct);
        using (var xray = new TcpListener(endpoint)) xray.Start();
        await listener.SetReservedAsync(false, ct);
        await CheckRedirectAsync(client, new Uri($"http://{endpoint}"), ct);
    }

    private static async Task CheckRedirectAsync(HttpClient client, Uri origin, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(origin, "/setup?x=a%26b&next=%2F"));
        request.Headers.Host = "untrusted.example";
        using var response = await client.SendAsync(request, ct);
        Assert.Equal(HttpStatusCode.TemporaryRedirect, response.StatusCode);
        Assert.Equal("https://192.0.2.7:5080/setup?x=a%26b&next=%2F", response.Headers.Location?.AbsoluteUri);
        using var head = await client.SendAsync(new HttpRequestMessage(HttpMethod.Head, origin), ct);
        Assert.Equal("https://192.0.2.7:5080/", head.Headers.Location?.AbsoluteUri);
        using var post = await client.PostAsync(new Uri(origin, "/login"), new StringContent("test"), ct);
        Assert.Equal(HttpStatusCode.BadRequest, post.StatusCode);
        Assert.Null(post.Headers.Location);
    }
}
