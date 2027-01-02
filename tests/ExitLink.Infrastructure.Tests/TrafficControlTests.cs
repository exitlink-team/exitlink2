using ExitLink.Application.Data;
using ExitLink.Domain.Entities;
using ExitLink.Domain.Enums;
using ExitLink.Web.TrafficControl;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace ExitLink.Infrastructure.Tests;

public sealed class TrafficControlTests
{
    [Fact]
    public async Task OnlyEnabledExternalSocksAddressesAreSelectedAndPortsShareOneQueue()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite("Data Source=:memory:").Options);
        await db.Database.OpenConnectionAsync(ct);
        await db.Database.EnsureCreatedAsync(ct);
        IpEntry Add(string address, int port = 5000, AccountOwnership owner = AccountOwnership.External)
        {
            var entry = new IpEntry { Address = address, Port = port, Uuid = Guid.NewGuid().ToString(), AccountOwnership = owner };
            db.IpEntries.Add(entry);
            return entry;
        }
        var one = Add("192.0.2.2");
        var two = Add("192.0.2.2", 5001);
        Add("192.0.2.3", owner: AccountOwnership.Owned);
        Add("192.0.2.4", owner: AccountOwnership.Unknown);
        Add("192.0.2.5").Status = EntryStatus.Disabled;
        Add("192.0.2.6").OutboundMode = OutboundMode.LocalDirect;
        Add("example.org");
        Add("2001:db8::1");
        await db.SaveChangesAsync(ct);
        Assert.Equal(["192.0.2.2", "2001:db8::1"], await TcTargets.ReadAsync(db, ct));
        db.Remove(one);
        await db.SaveChangesAsync(ct);
        Assert.Equal(2, (await TcTargets.ReadAsync(db, ct)).Length);
        two.AccountOwnership = AccountOwnership.Unknown;
        await db.SaveChangesAsync(ct);
        Assert.Equal(["2001:db8::1"], await TcTargets.ReadAsync(db, ct));
    }

    [Fact]
    public void WorkerRevalidatesAndBoundsUntrustedInput()
    {
        var file = Path.GetTempFileName();
        try
        {
            File.WriteAllLines(file, ["127.0.0.1", "::1", "fe80::1%1", "anything;echo", "bad.host", "::", "192.0.2.2",
                "192.0.2.2", "2001:db8::1", "2001:0db8::1"]);
            Assert.Equal(2, TcWorker.ReadTargets(file).Count);
            File.WriteAllLines(file, Enumerable.Range(1, 200).Select(i => $"192.0.2.{i}"));
            Assert.Equal(TcTargets.MaxAddresses, TcWorker.ReadTargets(file).Count);
            File.WriteAllText(file, new string('a', 17000));
            Assert.Throws<InvalidDataException>(() => TcWorker.ReadTargets(file));
        }
        finally { File.Delete(file); }
    }
}
