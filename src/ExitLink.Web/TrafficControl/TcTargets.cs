using ExitLink.Application.Data;
using ExitLink.Domain.Enums;
using ExitLink.Domain.ValueObjects;
using ExitLink.Infrastructure.Xray;
using Microsoft.EntityFrameworkCore;

namespace ExitLink.Web.TrafficControl;

/// <summary>The panel publishes addresses only. The network worker has no database access.</summary>
internal sealed class TcTargets(IDbContextFactory<AppDbContext> databases, OutboundMark mark,
    ILogger<TcTargets> log) : BackgroundService
{
    internal const string PathName = "/run/exitlink/tc-targets";
    internal const int MaxAddresses = 128; // Additional addresses retain the nftables meters.

    internal static async Task<string[]> ReadAsync(AppDbContext db, CancellationToken ct)
    {
        var addresses = await db.IpEntries.AsNoTracking().Where(e => e.Status == EntryStatus.Enabled &&
                e.OutboundMode == OutboundMode.Socks5Landing && e.AccountOwnership == AccountOwnership.External)
            .Select(e => e.Address).Distinct().OrderBy(a => a).Take(MaxAddresses).ToListAsync(ct);
        return addresses.Where(a => !a.Contains('%') && IpAddressLiteral.TryParse(a, out _)).ToArray();
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!OperatingSystem.IsLinux() || !mark.Available || Environment.GetEnvironmentVariable("EXITLINK_TC") != "1")
            return;

        string[]? previous = null;
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(3));
        do
        {
            try
            {
                await using var db = await databases.CreateDbContextAsync(stoppingToken);
                var next = await ReadAsync(db, stoppingToken);
                if (previous is not null && next.SequenceEqual(previous) && File.Exists(PathName)) continue;
                // The new file is private until the rename. Never pass credentials or commands.
                var temp = PathName + ".tmp";
                await File.WriteAllLinesAsync(temp, next, stoppingToken);
                File.SetUnixFileMode(temp, UnixFileMode.UserWrite | UnixFileMode.UserRead | UnixFileMode.GroupRead);
                File.Move(temp, PathName, overwrite: true);
                previous = next;
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                log.LogWarning("TC 目标列表同步失败，将重试 ({Kind})", ex.GetType().Name);
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
