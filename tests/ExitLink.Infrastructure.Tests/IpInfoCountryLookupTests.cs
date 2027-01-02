using System.Net;
using System.Net.Http.Json;
using ExitLink.Application.IpPool;
using ExitLink.Infrastructure.IpPool;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace ExitLink.Infrastructure.Tests;

public sealed class IpInfoCountryLookupTests
{
    [Fact]
    public void NoToken_KeepsLookupOffline()
    {
        var services = new ServiceCollection();
        services.AddIpInfoCountryLookup("  ");
        using var provider = services.BuildServiceProvider();
        Assert.Null(provider.GetService<IOnlineCountryLookup>());
    }

    [Fact]
    public async Task Single_RequestsOnlyCountryCodeAndCachesEquivalentAddresses()
    {
        var ct = TestContext.Current.CancellationToken;
        var calls = 0;
        using var provider = CreateProvider((request, _) =>
        {
            calls++;
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal("https://api.ipinfo.io/lite/8.8.8.8/country_code", request.RequestUri!.AbsoluteUri);
            Assert.Equal("Bearer test-token", request.Headers.Authorization?.ToString());
            return Task.FromResult(new HttpResponseMessage { Content = new StringContent("us\n") });
        });
        var lookup = provider.GetRequiredService<IOnlineCountryLookup>();
        var result = await lookup.LookupAsync(["8.8.8.8", "8.8.8.8", "::ffff:8.8.8.8", "example.org",
            "10.0.0.1", "127.0.0.1", "100.64.0.1", "192.0.2.1", "::1", "fc00::1", "fe80::1", "2001:db8::1"], ct);
        Assert.Equal(2, result.Count);
        Assert.Equal("US", result["8.8.8.8"]);
        Assert.Equal("US", result["::ffff:8.8.8.8"]);
        Assert.Equal("US", (await lookup.LookupAsync(["8.8.8.8"], ct))["8.8.8.8"]);
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task Batch_OnlyAcceptsValidCodesForRequestedAddresses()
    {
        var ct = TestContext.Current.CancellationToken;
        using var provider = CreateProvider(async (request, token) =>
        {
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal("https://api.ipinfo.io/batch/lite", request.RequestUri!.AbsoluteUri);
            var fields = await request.Content!.ReadFromJsonAsync<string[]>(token);
            Assert.Equal(new[] { "2001:4860:4860::8888/country_code", "1.1.1.1/country_code", "8.8.8.8/country_code" }, fields);
            return new HttpResponseMessage { Content = JsonContent.Create(new Dictionary<string, object>
            {
                ["2001:4860:4860::8888/country_code"] = "US",
                ["1.1.1.1/country_code"] = new { error = true },
                ["8.8.8.8/country_code"] = "U1",
                ["9.9.9.9/country_code"] = "DE"
            }) };
        });
        var result = await provider.GetRequiredService<IOnlineCountryLookup>().LookupAsync(
            ["[2001:4860:4860::8888]", "1.1.1.1", "8.8.8.8"], ct);
        Assert.Single(result);
        Assert.Equal("US", result["[2001:4860:4860::8888]"]);
    }

    [Fact]
    public async Task HttpErrors_LeaveNoOnlineResultButCallerCancellationPropagates()
    {
        using var provider = CreateProvider((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.TooManyRequests)));
        var lookup = provider.GetRequiredService<IOnlineCountryLookup>();
        Assert.Empty(await lookup.LookupAsync(["8.8.8.8"], TestContext.Current.CancellationToken));
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => lookup.LookupAsync(["8.8.8.8"], canceled.Token));
    }

    private static ServiceProvider CreateProvider(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send)
    {
        var services = new ServiceCollection();
        services.AddIpInfoCountryLookup("test-token");
        services.AddHttpClient(nameof(IpInfoCountryLookup)).ConfigurePrimaryHttpMessageHandler(() => new Handler(send));
        return services.BuildServiceProvider();
    }

    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => send(request, ct);
    }
}
