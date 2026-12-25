using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Certes;
using Certes.Acme;
using Certes.Acme.Resource;
using ExitLink.Web.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace ExitLink.Infrastructure.Tests;

public sealed class AcmeChallengeValidatorTests
{
    private static readonly IPAddress Address = IPAddress.Parse("192.0.2.7");
    private const string Name = "7.2.0.192.in-addr.arpa";
    private static readonly SslApplicationProtocol Acme = new("acme-tls/1");

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task HttpIsPreferred_AndCaRejectionDoesNotTriggerTls(bool valid)
    {
        var cancellation = TestContext.Current.CancellationToken;
        using var http = Reserve();
        using var tls = Reserve();
        var endpoint = (IPEndPoint)http.LocalEndpoint;
        await using var redirect = HttpListener(http);
        var validator = new AcmeChallengeValidator(redirect, (IPEndPoint)tls.LocalEndpoint);
        using var client = new HttpClient(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false })
            { BaseAddress = new Uri($"http://{endpoint}") };
        var challenge = new ChallengeStub(ChallengeTypes.Http01, async () =>
        {
            Assert.Equal(ChallengeStub.Answer, await client.GetStringAsync("/.well-known/acme-challenge/test", cancellation));
            using var response = await client.GetAsync("/setup", cancellation);
            Assert.Equal(HttpStatusCode.TemporaryRedirect, response.StatusCode);
            Assert.Equal("https://192.0.2.7:5080/setup", response.Headers.Location?.AbsoluteUri);
            return valid ? ChallengeStatus.Valid : ChallengeStatus.Invalid;
        });
        var fallback = new ChallengeStub(ChallengeTypes.TlsAlpn01);
        http.Stop();
        await redirect.StartAsync(cancellation);
        using var before = await client.GetAsync("/", cancellation);
        Assert.Equal(HttpStatusCode.TemporaryRedirect, before.StatusCode);
        Task Validate() => validator.ValidateAsync(Address, [fallback, challenge], NullLogger.Instance, cancellation);
        if (valid) await Validate();
        else await Assert.ThrowsAsync<AcmeException>(Validate);
        Assert.Equal(1, challenge.Calls);
        Assert.Equal(0, fallback.Calls);
        using var after = await client.GetAsync("/.well-known/acme-challenge/test", cancellation);
        Assert.Equal(HttpStatusCode.NotFound, after.StatusCode);
        await redirect.StopAsync(cancellation);
        using var released = new TcpListener(endpoint);
        released.Start();
    }

    [Fact]
    public async Task HttpBusy_ProvesIpOverTls_AndReleasesPort()
    {
        var cancellation = TestContext.Current.CancellationToken;
        using var http = Reserve();
        using var tls = Reserve();
        var endpoint = (IPEndPoint)tls.LocalEndpoint;
        await using var redirect = HttpListener(http);
        var validator = new AcmeChallengeValidator(redirect, endpoint);
        var primary = new ChallengeStub(ChallengeTypes.Http01);
        var fallback = new ChallengeStub(ChallengeTypes.TlsAlpn01, async () =>
        {
            using var client = new TcpClient();
            await client.ConnectAsync(endpoint, cancellation);
            using var stream = new SslStream(client.GetStream(), false, (_, _, _, _) => true);
            await stream.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = Name, ApplicationProtocols = [Acme], AllowTlsResume = false
            }, cancellation);
            Assert.Equal(Acme, stream.NegotiatedApplicationProtocol);
            var certificate = Assert.IsType<X509Certificate2>(stream.RemoteCertificate);
            var san = Assert.Single(certificate.Extensions.OfType<X509SubjectAlternativeNameExtension>());
            Assert.Equal(Address, Assert.Single(san.EnumerateIPAddresses()));
            Assert.Empty(san.EnumerateDnsNames());
            var proof = certificate.Extensions["1.3.6.1.5.5.7.1.31"]!;
            Assert.True(proof.Critical);
            var hash = SHA256.HashData(Encoding.ASCII.GetBytes(ChallengeStub.Answer));
            Assert.Equal(new byte[] { 0x04, 0x20 }.Concat(hash), proof.RawData);
            return ChallengeStatus.Valid;
        });
        tls.Stop();
        await validator.ValidateAsync(Address, [primary, fallback], NullLogger.Instance, cancellation);
        Assert.Equal(0, primary.Calls);
        Assert.Equal(1, fallback.Calls);
        Assert.True(http.Server.IsBound);
        using var released = new TcpListener(endpoint);
        released.Start();
    }

    [Fact]
    public async Task BothBusy_DoesNotSubmitEitherChallenge()
    {
        using var http = Reserve();
        using var tls = Reserve();
        await using var redirect = HttpListener(http);
        var validator = new AcmeChallengeValidator(redirect, (IPEndPoint)tls.LocalEndpoint);
        var primary = new ChallengeStub(ChallengeTypes.Http01);
        var fallback = new ChallengeStub(ChallengeTypes.TlsAlpn01);
        var error = await Assert.ThrowsAsync<AcmeException>(() => validator.ValidateAsync(Address,
            [primary, fallback], NullLogger.Instance, TestContext.Current.CancellationToken));
        Assert.Contains("both in use", error.Message);
        Assert.Equal(0, primary.Calls);
        Assert.Equal(0, fallback.Calls);
        Assert.True(http.Server.IsBound && tls.Server.IsBound);
    }

    [Fact]
    public async Task XrayReservedPort_IsNotBorrowedWhileItsListenerIsDown()
    {
        using var http = Reserve();
        using var tls = Reserve();
        var endpoint = (IPEndPoint)tls.LocalEndpoint;
        await using var redirect = HttpListener(http);
        var validator = new AcmeChallengeValidator(redirect, endpoint,
            (port, _) => Task.FromResult(port == endpoint.Port));
        var primary = new ChallengeStub(ChallengeTypes.Http01);
        var fallback = new ChallengeStub(ChallengeTypes.TlsAlpn01);
        tls.Stop();
        var error = await Assert.ThrowsAsync<AcmeException>(() => validator.ValidateAsync(Address,
            [primary, fallback], NullLogger.Instance, TestContext.Current.CancellationToken));
        Assert.Contains("reserved for Xray", error.Message);
        Assert.Equal(0, primary.Calls);
        Assert.Equal(0, fallback.Calls);
    }

    private static PanelHttpListener HttpListener(TcpListener http) =>
        new((IPEndPoint)http.LocalEndpoint, Address, NullLogger<PanelHttpListener>.Instance);

    private static TcpListener Reserve()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return listener;
    }

    private sealed class ChallengeStub(string type, Func<Task<ChallengeStatus>>? check = null) : IChallengeContext
    {
        public const string Answer = "test.thumbprint";
        public string Type => type;
        public string Token => "test";
        public string KeyAuthz => Answer;
        public int Calls { get; private set; }
        public Uri Location => throw new NotSupportedException();
        public int RetryAfter => 0;
        public Task<Challenge> Resource() => throw new NotSupportedException();
        public async Task<Challenge> Validate()
        {
            Calls++;
            return new Challenge { Status = await check!() };
        }
    }
}
