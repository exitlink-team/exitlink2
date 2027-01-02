using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text.Json;
using ExitLink.Application.IpPool;
using ExitLink.Domain.ValueObjects;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;

namespace ExitLink.Infrastructure.IpPool;

public static class IpInfoRegistration
{
    public static void AddIpInfoCountryLookup(this IServiceCollection services, string? token)
    {
        if (string.IsNullOrWhiteSpace(token)) return;

        services.AddHttpClient(nameof(IpInfoCountryLookup), client =>
        {
            client.BaseAddress = new Uri("https://api.ipinfo.io/");
            client.DefaultRequestHeaders.Authorization = new("Bearer", token.Trim());
            client.MaxResponseContentBufferSize = 256 * 1024;
        }).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
          .RemoveAllLoggers();
        services.AddSingleton<IOnlineCountryLookup, IpInfoCountryLookup>();
    }
}

internal sealed class IpInfoCountryLookup(IHttpClientFactory clients) : IOnlineCountryLookup, IDisposable
{
    private const string Field = "/country_code";
    private readonly MemoryCache _cache = new(new MemoryCacheOptions { SizeLimit = 20_000 });
    private readonly SemaphoreSlim _gate = new(1);

    public async Task<IReadOnlyDictionary<string, string>> LookupAsync(IEnumerable<string> hosts, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        // 同一 IP 的 IPv4 映射、IPv6 括号等写法共用一次查询，结果仍用节点原地址索引。
        var byIp = hosts.Distinct().ToLookup(PublicIp);
        var result = new Dictionary<string, string>();
        var missing = byIp.Select(group => group.Key).OfType<string>().ToList();

        bool ReadCached(string ip)
        {
            if (_cache.Get<string>(ip) is not { } code) return false;
            foreach (var host in byIp[ip]) result[host] = code;
            return true;
        }

        missing.RemoveAll(ReadCached);
        if (missing.Count == 0) return result;

        // 整次操作共用超时预算，避免筛选大列表时逐批累积等待时间。
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            await _gate.WaitAsync(timeout.Token);
            try
            {
                // 排队期间其他请求可能已查到同一个 IP。
                missing.RemoveAll(ReadCached);
                using var client = clients.CreateClient(nameof(IpInfoCountryLookup));
                foreach (var batch in missing.Chunk(1000))
                {
                    foreach (var (ip, value) in await FetchAsync(client, batch, timeout.Token))
                    {
                        if (value?.Trim() is not { Length: 2 } code || !code.All(char.IsAsciiLetter)) continue;
                        code = code.ToUpperInvariant();
                        foreach (var host in byIp[ip]) result[host] = code;
                        _cache.Set(ip, code, new MemoryCacheEntryOptions
                        {
                            AbsoluteExpirationRelativeToNow = TimeSpan.FromDays(1), Size = 1
                        });
                    }
                }
            }
            finally { _gate.Release(); }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or IOException) { }

        ct.ThrowIfCancellationRequested();
        return result;
    }

    private static async Task<List<(string Ip, string? Code)>> FetchAsync(HttpClient client, string[] ips, CancellationToken ct)
    {
        if (ips.Length == 1)
            return [(ips[0], await client.GetStringAsync($"lite/{ips[0]}{Field}", ct))];

        using var response = await client.PostAsJsonAsync("batch/lite", ips.Select(ip => ip + Field), ct);
        response.EnsureSuccessStatusCode();
        var data = await response.Content.ReadFromJsonAsync<Dictionary<string, JsonElement>>(ct);
        if (data is null) return [];
        var result = new List<(string, string?)>();
        foreach (var ip in ips)
            if (data.TryGetValue(ip + Field, out var value) && value.ValueKind == JsonValueKind.String)
                result.Add((ip, value.GetString()));
        return result;
    }

    private static string? PublicIp(string host)
    {
        if (!IpAddressLiteral.TryParse(host.Trim('[', ']'), out var ip)) return null;
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        if (ip.AddressFamily == AddressFamily.InterNetwork)
            return IpAddressLiteral.IsPublicIpv4(ip) ? ip.ToString() : null;

        // 仅允许全局单播 IPv6，排除文档地址和带本地接口标识的地址。
        if (ip.ScopeId != 0) return null;
        return ip.GetAddressBytes() switch
        {
            [0x20, 0x01, 0x0d, 0xb8, ..] or [0x3f, 0xff, < 0x10, ..] => null,
            [>= 0x20 and < 0x40, ..] => ip.ToString(),
            _ => null
        };
    }

    public void Dispose()
    {
        _gate.Dispose();
        _cache.Dispose();
    }
}
