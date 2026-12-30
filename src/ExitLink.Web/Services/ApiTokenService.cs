using System.Security.Cryptography;
using ExitLink.Application.Data;
using ExitLink.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace ExitLink.Web.Services;

/// <summary>只读 API 令牌（v1.10 第三档）：给计费 / 客服脚本读节点和客户数据，不能改任何东西。</summary>
public sealed class ApiTokenService(IDbContextFactory<AppDbContext> dbf)
{
    public sealed record Row(long Id, string Name, string Token, bool Enabled, DateTime CreatedAt, DateTime? LastUsedAt, long Calls, DateTime? ExpiresAt, string Scopes = "summary,nodes,customers,usage")
    {
        public bool Expired => ExpiresAt is { } e && e <= DateTime.UtcNow;
        public IReadOnlyList<string> ScopeList => Scopes.Split(',', StringSplitOptions.RemoveEmptyEntries);
    }

    public static readonly (string Key, string Label)[] ScopeCatalog =
    [
        ("summary", "总览摘要"),
        ("nodes", "节点列表"),
        ("customers", "客户列表"),
        ("usage", "每日用量")
    ];

    /// <summary>只保留认识的 scope，非法值丢弃；全空时退回 summary，避免建出一个什么都读不了的令牌。</summary>
    public static string NormalizeScopes(IEnumerable<string>? scopes)
    {
        var set = (scopes ?? []).Where(k => ScopeCatalog.Any(c => c.Key == k)).Distinct().ToArray();
        return set.Length == 0 ? "summary" : string.Join(',', set);
    }

    public static bool HasScope(string scopes, string key)
        => scopes.Split(',', StringSplitOptions.RemoveEmptyEntries).Contains(key, StringComparer.OrdinalIgnoreCase);

    public async Task<IReadOnlyList<Row>> ListAsync(CancellationToken ct)
    {
        await using var db = await dbf.CreateDbContextAsync(ct);
        return await db.ApiTokens.AsNoTracking().OrderByDescending(t => t.Id)
            .Select(t => new Row(t.Id, t.Name, t.Token, t.Enabled, t.CreatedAt, t.LastUsedAt, t.Calls, t.ExpiresAt, t.Scopes))
            .ToListAsync(ct);
    }

    /// <summary>新建令牌：返回明文，只在创建时显示一次。days 为空表示永久有效。</summary>
    public async Task<Row> CreateAsync(string name, int? days, IEnumerable<string>? scopes, CancellationToken ct)
    {
        var clean = (name ?? "").Trim();
        if (clean.Length is 0 or > 40) throw new InvalidOperationException("名字写 1~40 个字");
        await using var db = await dbf.CreateDbContextAsync(ct);
        var row = new ApiToken
        {
            Name = clean,
            Token = NewToken(),
            Enabled = true,
            ExpiresAt = days is { } d ? DateTime.UtcNow.AddDays(d) : null,
            Scopes = NormalizeScopes(scopes)
        };
        db.ApiTokens.Add(row);
        await db.SaveChangesAsync(ct);
        return new Row(row.Id, row.Name, row.Token, row.Enabled, row.CreatedAt, null, 0, row.ExpiresAt, row.Scopes);
    }

    /// <summary>轮换：换一个新值，旧的立刻失效（名字、到期、调用次数保留）。</summary>
    public async Task<string> RotateAsync(long id, CancellationToken ct)
    {
        await using var db = await dbf.CreateDbContextAsync(ct);
        var row = await db.ApiTokens.FirstOrDefaultAsync(t => t.Id == id, ct)
            ?? throw new InvalidOperationException("令牌不存在");
        row.Token = NewToken();
        row.LastUsedAt = null;
        await db.SaveChangesAsync(ct);
        return row.Token;
    }

    private static string NewToken() => "ELK" + Convert.ToHexString(RandomNumberGenerator.GetBytes(24)).ToLowerInvariant();

    public async Task SetEnabledAsync(long id, bool enabled, CancellationToken ct)
    {
        await using var db = await dbf.CreateDbContextAsync(ct);
        await db.ApiTokens.Where(t => t.Id == id)
            .ExecuteUpdateAsync(s => s.SetProperty(t => t.Enabled, enabled), ct);
    }

    public async Task DeleteAsync(long id, CancellationToken ct)
    {
        await using var db = await dbf.CreateDbContextAsync(ct);
        await db.ApiTokens.Where(t => t.Id == id).ExecuteDeleteAsync(ct);
    }

    /// <summary>校验 Bearer token，同时累加调用次数；无效返回 null。</summary>
    public async Task<ApiToken?> AuthenticateAsync(string? header, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(header)) return null;
        var raw = header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ? header[7..].Trim() : header.Trim();
        if (raw.Length < 10) return null;
        await using var db = await dbf.CreateDbContextAsync(ct);
        var token = await db.ApiTokens.FirstOrDefaultAsync(t => t.Token == raw && t.Enabled, ct);
        if (token is null) return null;
        if (token.ExpiresAt is { } exp && exp <= DateTime.UtcNow) return null;
        token.Calls++;
        token.LastUsedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
        return token;
    }
}
