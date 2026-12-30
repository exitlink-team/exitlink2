using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ExitLink.Application.Data;
using Microsoft.EntityFrameworkCore;

namespace ExitLink.Web.Services;

/// <summary>
/// 加密备份包（v1.10）：把面板数据序列化成 JSON，再用口令派生的密钥做 AES-256-GCM 加密。
/// 文件格式：magic "ELBK1" + salt(16) + nonce(12) + tag(16) + 密文。口令不对 / 文件被改都会直接报错。
/// </summary>
public sealed class BackupService(IDbContextFactory<AppDbContext> dbf, ILogger<BackupService> log)
{
    private static readonly byte[] Magic = "ELBK1"u8.ToArray();
    private const int SaltLen = 16, NonceLen = 12, TagLen = 16, Iterations = 200_000;

    public async Task<byte[]> ExportAsync(string password, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(password) || password.Length < 8)
            throw new InvalidOperationException("备份口令至少 8 位，恢复时要用同一个口令");

        await using var db = await dbf.CreateDbContextAsync(ct);
        var dump = new BackupDump
        {
            Version = "1.10",
            ExportedAt = DateTime.UtcNow,
            Gateway = await db.GatewayConfigs.AsNoTracking().FirstOrDefaultAsync(ct),
            Entries = await db.IpEntries.AsNoTracking().Include(e => e.Protocols).ToListAsync(ct),
            Traffic = await db.EntryTrafficDailies.AsNoTracking().ToListAsync(ct),
            Customers = await db.Customers.AsNoTracking().ToListAsync(ct),
            Subscriptions = await db.Subscriptions.AsNoTracking().ToListAsync(ct),
            ApiTokens = await db.ApiTokens.AsNoTracking().ToListAsync(ct)
        };

        var json = JsonSerializer.SerializeToUtf8Bytes(dump, JsonOpts);
        return Encrypt(json, password);
    }

    public async Task<RestoreResult> ImportAsync(byte[] file, string password, bool wipe, CancellationToken ct)
    {
        var json = Decrypt(file, password);
        var dump = JsonSerializer.Deserialize<BackupDump>(json, JsonOpts)
            ?? throw new InvalidOperationException("备份内容解析失败");

        await using var db = await dbf.CreateDbContextAsync(ct);
        if (wipe)
        {
            await db.EntryTrafficDailies.ExecuteDeleteAsync(ct);
            await db.IpEntryProtocols.ExecuteDeleteAsync(ct);
            await db.IpEntries.ExecuteDeleteAsync(ct);
            await db.Subscriptions.ExecuteDeleteAsync(ct);
            await db.ApiTokens.ExecuteDeleteAsync(ct);
            await db.Customers.ExecuteDeleteAsync(ct);
        }

        // 网关配置是单例：有备份就整体覆盖。
        if (dump.Gateway is { } gw)
        {
            gw.UpdatedAt = DateTime.UtcNow;
            var current = await db.GatewayConfigs.OrderBy(g => g.Id).FirstOrDefaultAsync(ct);
            if (current is null)
            {
                db.GatewayConfigs.Add(gw);
            }
            else
            {
                // 单例行：把备份里的值拷到已跟踪的那条上，避免同一主键被跟踪两次。
                gw.Id = current.Id;
                db.Entry(current).CurrentValues.SetValues(gw);
            }
        }

        foreach (var entry in dump.Entries)
        {
            entry.Protocols = entry.Protocols;
            if (await db.IpEntries.AnyAsync(e => e.Id == entry.Id, ct))
                db.Entry(entry).State = EntityState.Modified;
            else db.IpEntries.Add(entry);
        }
        foreach (var row in dump.Traffic)
        {
            if (await db.EntryTrafficDailies.AnyAsync(d => d.IpEntryId == row.IpEntryId && d.Date == row.Date, ct)) continue;
            db.EntryTrafficDailies.Add(row);
        }
        foreach (var c in dump.Customers)
        {
            if (await db.Customers.AnyAsync(x => x.Id == c.Id, ct)) db.Entry(c).State = EntityState.Modified;
            else db.Customers.Add(c);
        }
        foreach (var s in dump.Subscriptions)
        {
            if (await db.Subscriptions.AnyAsync(x => x.Id == s.Id, ct)) db.Entry(s).State = EntityState.Modified;
            else db.Subscriptions.Add(s);
        }
        foreach (var t in dump.ApiTokens)
        {
            if (await db.ApiTokens.AnyAsync(x => x.Id == t.Id, ct)) db.Entry(t).State = EntityState.Modified;
            else db.ApiTokens.Add(t);
        }

        // 恢复进来的节点要重新下发到 Xray 才生效。
        foreach (var entry in dump.Entries)
        {
            var tracked = await db.IpEntries.FirstAsync(e => e.Id == entry.Id, ct);
            tracked.AppliedState = Domain.Enums.ApplyState.NotApplied;
            tracked.AppliedAt = null;
        }

        await db.SaveChangesAsync(ct);
        log.LogInformation("备份已恢复：{Entries} 个节点 / {Customers} 个客户", dump.Entries.Count, dump.Customers.Count);
        return new RestoreResult(dump.Version, dump.ExportedAt, dump.Entries.Count, dump.Customers.Count, dump.Traffic.Count);
    }

    private static byte[] Encrypt(byte[] plain, string password)
    {
        var salt = RandomNumberGenerator.GetBytes(SaltLen);
        var nonce = RandomNumberGenerator.GetBytes(NonceLen);
        var key = Rfc2898DeriveBytes.Pbkdf2(password, salt, Iterations, HashAlgorithmName.SHA256, 32);

        var cipher = new byte[plain.Length];
        var tag = new byte[TagLen];
        using (var aes = new AesGcm(key, TagLen))
        {
            aes.Encrypt(nonce, plain, cipher, tag);
        }

        var outBytes = new byte[Magic.Length + SaltLen + NonceLen + TagLen + cipher.Length];
        var span = outBytes.AsSpan();
        Magic.CopyTo(span);
        salt.CopyTo(span[Magic.Length..]);
        nonce.CopyTo(span[(Magic.Length + SaltLen)..]);
        tag.CopyTo(span[(Magic.Length + SaltLen + NonceLen)..]);
        cipher.CopyTo(span[(Magic.Length + SaltLen + NonceLen + TagLen)..]);
        return outBytes;
    }

    private static byte[] Decrypt(byte[] file, string password)
    {
        if (file.Length < Magic.Length + SaltLen + NonceLen + TagLen)
            throw new InvalidOperationException("这不是 ExitLink 的备份文件（长度不对）");
        var span = file.AsSpan();
        if (!span[..Magic.Length].SequenceEqual(Magic))
            throw new InvalidOperationException("这不是 ExitLink 的备份文件（标识不对）");

        var salt = span.Slice(Magic.Length, SaltLen).ToArray();
        var nonce = span.Slice(Magic.Length + SaltLen, NonceLen).ToArray();
        var tag = span.Slice(Magic.Length + SaltLen + NonceLen, TagLen).ToArray();
        var cipher = span[(Magic.Length + SaltLen + NonceLen + TagLen)..].ToArray();
        var key = Rfc2898DeriveBytes.Pbkdf2(password, salt, Iterations, HashAlgorithmName.SHA256, 32);

        var plain = new byte[cipher.Length];
        try
        {
            using var aes = new AesGcm(key, TagLen);
            aes.Decrypt(nonce, cipher, tag, plain);
        }
        catch (CryptographicException)
        {
            throw new InvalidOperationException("口令不对，或者备份文件被改过，解不开");
        }
        return plain;
    }

    private static readonly JsonSerializerOptions JsonOpts = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = false,
        ReferenceHandler = System.Text.Json.Serialization.ReferenceHandler.IgnoreCycles
    };

    public sealed class BackupDump
    {
        public string Version { get; set; } = "1.10";
        public DateTime ExportedAt { get; set; }
        public Domain.Entities.GatewayConfig? Gateway { get; set; }
        public List<Domain.Entities.IpEntry> Entries { get; set; } = [];
        public List<Domain.Entities.EntryTrafficDaily> Traffic { get; set; } = [];
        public List<Domain.Entities.Customer> Customers { get; set; } = [];
        public List<Domain.Entities.SubscriptionToken> Subscriptions { get; set; } = [];
        public List<Domain.Entities.ApiToken> ApiTokens { get; set; } = [];
    }
}

public sealed record RestoreResult(string Version, DateTime ExportedAt, int Entries, int Customers, int TrafficRows);
