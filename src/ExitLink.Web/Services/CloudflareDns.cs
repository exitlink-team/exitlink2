using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json.Serialization;

namespace ExitLink.Web.Services;

/// <summary>
/// 用 Cloudflare API Token（Zone → DNS → Edit 权限）写 / 删 _acme-challenge TXT 记录，
/// 给 DNS-01 签证书用。这样机器上不需要开放 80 端口。
/// </summary>
internal sealed class CloudflareDns(HttpClient http, string token, ILogger logger)
{
    private sealed record Zone(string Id, string Name);
    private sealed record Record(string Id, string Name, string Type, string Content);
    private sealed record Envelope<T>(bool Success, T? Result, List<object>? Errors);

    /// <summary>返回 (记录 id, 完整记录名)。同一名字已有 TXT 时先删旧的，避免多条冲突。</summary>
    public async Task<(string RecordId, string Fqdn)> UpsertTxtAsync(string domain, string value, CancellationToken ct)
    {
        var zone = await FindZoneAsync(domain, ct);
        var fqdn = $"_acme-challenge.{domain.TrimEnd('.')}";
        await DeleteTxtAsync(zone, fqdn, ct);

        var resp = await SendAsync<Record>(HttpMethod.Post, $"zones/{zone.Id}/dns_records",
            new { type = "TXT", name = fqdn, content = value, ttl = 60 }, ct);
        if (resp?.Id is null) throw new InvalidOperationException("Cloudflare 创建 TXT 记录失败");
        logger.LogInformation("DNS-01：已写入 TXT {Fqdn}", fqdn);
        return (resp.Id, fqdn);
    }

    public async Task DeleteRecordAsync(string zoneName, string recordId, CancellationToken ct)
    {
        var zone = await FindZoneAsync(zoneName, ct);
        await SendAsync<Record>(HttpMethod.Delete, $"zones/{zone.Id}/dns_records/{recordId}", null, ct);
    }

    private async Task DeleteTxtAsync(Zone zone, string fqdn, CancellationToken ct)
    {
        var list = await SendAsync<List<Record>>(HttpMethod.Get,
            $"zones/{zone.Id}/dns_records?type=TXT&name={Uri.EscapeDataString(fqdn)}", null, ct);
        foreach (var record in list ?? [])
            await SendAsync<Record>(HttpMethod.Delete, $"zones/{zone.Id}/dns_records/{record.Id}", null, ct);
    }

    /// <summary>从最长后缀往前试，找到这个域名挂在哪一区。</summary>
    private async Task<Zone> FindZoneAsync(string domain, CancellationToken ct)
    {
        var labels = domain.TrimEnd('.').Split('.');
        for (var take = labels.Length - 1; take >= 2; take--)
        {
            var candidate = string.Join('.', labels[^take..]);
            var zones = await SendAsync<List<Zone>>(HttpMethod.Get,
                $"zones?name={Uri.EscapeDataString(candidate)}", null, ct);
            var zone = zones?.FirstOrDefault(z => string.Equals(z.Name, candidate, StringComparison.OrdinalIgnoreCase));
            if (zone is not null) return zone;
        }

        var all = await SendAsync<List<Zone>>(HttpMethod.Get, "zones?per_page=50", null, ct);
        var best = all?.Where(z => domain.EndsWith(z.Name, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(z => z.Name.Length).FirstOrDefault();
        return best ?? throw new InvalidOperationException($"Cloudflare 里找不到 {domain} 所在的域名区，检查 Token 权限或域名是否在该账号下");
    }

    private async Task<T?> SendAsync<T>(HttpMethod method, string path, object? body, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(method, "https://api.cloudflare.com/client/v4/" + path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (body is not null) request.Content = JsonContent.Create(body);
        using var response = await http.SendAsync(request, ct);
        var envelope = await response.Content.ReadFromJsonAsync<Envelope<T>>(ct);
        if (envelope is null || !envelope.Success)
        {
            var detail = envelope?.Errors is null ? response.StatusCode.ToString()
                : string.Join("; ", envelope.Errors.Select(e => e.ToString()));
            throw new InvalidOperationException($"Cloudflare API 失败（{method} {path}）：{detail}");
        }
        return envelope.Result;
    }
}
