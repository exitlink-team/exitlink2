using System.Security.Cryptography;
using ExitLink.Application.Data;
using ExitLink.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace ExitLink.Web.Services;

/// <summary>只读 API 令牌（v1.10 第三档）：给计费 / 客服脚本读节点和客户数据，不能改任何东西。</summary>
public sealed class ApiTokenService(IDbContextFactory<AppDbContext> dbf)
{
    public sealed record Row(long Id, string Name, string Token, bool Enabled, DateTime CreatedAt, DateTime? LastUsedAt, long Calls);

    public async Task<IReadOnlyList<Row>> ListAsync(CancellationToken ct)
    {
        await using var db = await dbf.CreateDbContextAsync(ct);
        return await db.ApiTokens.AsNoTracking().OrderByDescending(t => t.Id)
            .Select(t => new Row(t.Id, t.Name, t.Token, t.Enabled, t.CreatedAt, t.LastUsedAt, t.Calls))
            .ToListAsync(ct);
    }

    /// <summary>新建令牌：返回明文，只在创建时显示一次。</summary>
    public async Task<Row> CreateAsync(string name, CancellationToken ct)
    {
        var clean = (name ?? "").Trim();
        if (clean.Length is 0 or > 40) throw new InvalidOperationException("名字写 1~40 个字");
        await using var db = await dbf.CreateDbContextAsync(ct);
        var token = "ELK" + Convert.ToHexString(RandomNumberGenerator.GetBytes(24)).ToLowerInvariant();
        var row = new ApiToken { Name = clean, Token = token, Enabled = true };
        db.ApiTokens.Add(row);
        await db.SaveChangesAsync(ct);
        return new Row(row.Id, row.Name, row.Token, row.Enabled, row.CreatedAt, null, 0);
    }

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
        token.Calls++;
        token.LastUsedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
        return token;
    }
}
