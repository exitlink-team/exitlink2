#if EXITLINK_COMMERCIAL_POLICY
using System.Net;
using System.Security.Cryptography;
using System.Text;
using ExitLink.Application.IpPool;
using ExitLink.Web.Services;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace ExitLink.Infrastructure.Tests;

public sealed class PublicVerificationTests
{
    [Fact]
    public async Task DirectRequest_OnlyUniqueNamesAndToken_OnlyReturnedBooleansCount()
    {
        using var api = new Provider("""{"code":1,"data":{"A":{"valid":true},"abc":{"valid":false},"e":{"valid":"false"},"x":{"valid":true}}}""");
        using var services = Setup(api);
        var verifier = services.GetRequiredService<IAccountVerifier>();
        var result = await verifier.VerifyAsync(["A", "a", "abc", "A", "a,b", "e"], TestContext.Current.CancellationToken);
        Assert.Equal("A,a,abc,e", Assert.Single(api.Batches));
        Assert.Equal(2, result.Count);
        Assert.True(result["A"]);
        Assert.False(result["abc"]);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task DisabledOrDamagedCredentialMakesNoRequest(bool enabled, bool damaged)
    {
        using var api = new Provider("{}");
        using var services = Setup(api, enabled, damaged);
        var verifier = services.GetRequiredService<IAccountVerifier>();
        Assert.Null(verifier.Endpoint);
        Assert.Empty(await verifier.VerifyAsync(["a"], TestContext.Current.CancellationToken));
        Assert.Empty(api.Batches);
    }

    [Theory]
    [InlineData(401, "{}")]
    [InlineData(403, "{}")]
    [InlineData(429, "{}")]
    [InlineData(200, """{"code":0,"data":{"a":{"valid":false}}}""")]
    [InlineData(200, """{"code":1,"data":{"a":{"valid":true,"valid":false}}}""")]
    [InlineData(200, "not json")]
    public async Task RateLimitsAndUnexpectedRepliesAreUnknownAndTriggerCooldown(int status, string payload)
    {
        using var api = new Provider(payload, status);
        using var services = Setup(api);
        var verifier = services.GetRequiredService<IAccountVerifier>();
        Assert.Empty(await verifier.VerifyAsync(["a"], TestContext.Current.CancellationToken));
        Assert.Empty(await verifier.VerifyAsync(["b"], TestContext.Current.CancellationToken));
        Assert.Single(api.Batches);
    }

    [Fact]
    public async Task RetryTransientFailureOnlyOnce()
    {
        using var api = new Provider("{}", 503);
        using var services = Setup(api);
        var verifier = services.GetRequiredService<IAccountVerifier>();
        Assert.Empty(await verifier.VerifyAsync(["a"], TestContext.Current.CancellationToken));
        Assert.Empty(await verifier.VerifyAsync(["b"], TestContext.Current.CancellationToken));
        Assert.Equal(["a", "a"], api.Batches);
    }

    [Fact]
    public async Task DirectClientNoLongerStopsAtThreeRequests()
    {
        using var api = new Provider("""{"code":1,"data":{}}""");
        using var services = Setup(api);
        var verifier = services.GetRequiredService<IAccountVerifier>();
        await verifier.VerifyAsync(Enumerable.Range(1, 401).Select(i => $"n{i}"), TestContext.Current.CancellationToken);
        Assert.Equal(5, api.Batches.Count);
        Assert.Equal("n401", api.Batches[^1]);
    }

    private static ServiceProvider Setup(Provider provider, bool enabled = true, bool damaged = false)
    {
        var file = Path.GetTempFileName();
        try
        {
            var token = "test-only"u8;
            var bytes = new byte[64 + token.Length];
            "ELV1"u8.CopyTo(bytes);
            RandomNumberGenerator.Fill(bytes.AsSpan(4, 44));
            using var aes = new AesGcm(bytes.AsSpan(4, 32), 16);
            aes.Encrypt(bytes.AsSpan(36, 12), token, bytes.AsSpan(64), bytes.AsSpan(48, 16),
                "ExitLink.Commercial.Policy/account-verify/v1"u8);
            if (damaged) bytes[^1] ^= 1;
            File.WriteAllBytes(file, bytes);
            var services = new ServiceCollection().AddLogging().AddInventoryPolicy();
            services.Configure<IpEntryServiceOptions>(o => { o.AccountVerificationEnabled = enabled; o.AccountVerifyCredentialFile = file; });
            services.AddSingleton<IHttpClientFactory>(provider);
            var resolved = services.BuildServiceProvider();
            _ = resolved.GetRequiredService<IAccountVerifier>();
            return resolved;
        }
        finally { File.Delete(file); }
    }

    private sealed class Provider(string payload, int status = 200) : HttpMessageHandler, IHttpClientFactory
    {
        public List<string> Batches { get; } = [];
        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            const string prefix = "https://admin.quanqiudaili.com/externalapi/tool/account_verify?custom_usernames=";
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.StartsWith(prefix, request.RequestUri!.AbsoluteUri, StringComparison.Ordinal);
            Assert.Equal("test-only", Assert.Single(request.Headers.GetValues("token")));
            Assert.Null(request.Content);
            Batches.Add(request.RequestUri.AbsoluteUri[prefix.Length..]);
            return Task.FromResult(new HttpResponseMessage((HttpStatusCode)status) { Content = new StringContent(payload, Encoding.UTF8, "application/json") });
        }
    }
}
#endif
