using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using ExitLink.Application.Common;
using ExitLink.Application.Data;
using ExitLink.Application.IpPool;
using ExitLink.Application.LinkBuilders;
using ExitLink.Domain;
using ExitLink.Domain.Enums;
using ExitLink.Infrastructure.Xray;
using Xunit;

namespace ExitLink.Infrastructure.Tests;

public sealed class AccountVerifierTests
{
    private static readonly IOptions<IpEntryServiceOptions> Settings = Options.Create(new IpEntryServiceOptions());

    [Fact]
    public async Task Import_OnlySendsAcceptedUsernames_AndSavesOwnershipPerAccountNotAddress()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseSqlite("Data Source=:memory:").Options);
        await db.Database.OpenConnectionAsync(ct);
        await db.Database.MigrateAsync(ct);
        db.Protocols.AddRange(SeedRunner.CreateProtocols());
        await db.SaveChangesAsync(ct);
        var verifier = new StubVerifier { Results = new() { ["dave"] = true, ["bob"] = false, ["alice"] = false } };
        var service = new IpEntryService(db, new EntryChangeChannel(), new LinkBuilderRegistry([]), null!, Settings, verifier);
        await service.CreateAsync(new("192.0.2.99", 1080, "existing", "pass", null), ct);
        var result = await service.QuickImportAsync(new("""
            socks://alice:secret@192.0.2.8:1080#remark
            edge.example.org 1080 bob secret
            192.0.2.99 1080 existing pass
            192.0.2.3 1080 alice secret
            socks5://carol:pass@[2001:db8::1]:2080
            192.0.2.8:1081:dave:pass
            """), ct);

        Assert.Equal(["alice", "bob", "carol", "dave"], Assert.Single(verifier.Queries));
        Assert.Equal(4, result.Created);
        AccountOwnership[] expected = [AccountOwnership.External, AccountOwnership.External,
            AccountOwnership.Unknown, AccountOwnership.Owned];
        db.ChangeTracker.Clear();
        var stored = await db.IpEntries.AsNoTracking().OrderBy(e => e.Id).ToListAsync(ct);
        Assert.Equal(AccountOwnership.Unknown, stored[0].AccountOwnership);
        Assert.Equal(expected, stored.Skip(1).Select(e => e.AccountOwnership));
        var policy = new OutboundMark(available: true);
        Assert.Equal([0, 0x01000000, 0, 0, 0], stored.Select(policy.ForEntry));

        var detail = await service.GetAsync(result.Rows.First(r => r.Success).Id!.Value, ct);
        var list = await service.ListAsync(new IpEntryFilter(null, null, null, null), ct);
        var payload = JsonSerializer.Serialize(new { result, detail, list }, JsonSerializerOptions.Web);
        Assert.DoesNotContain("accountOwnership", payload, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(verifier.Endpoint!.Host, payload);

        verifier.Endpoint = null;
        var offline = await service.QuickImportAsync(new("192.0.2.5 1080 eve pass"), ct);
        Assert.Equal(1, offline.Created);
        Assert.Single(verifier.Queries);
        var unverified = await db.IpEntries.AsNoTracking().SingleAsync(e => e.SocksUser == "eve", ct);
        Assert.Equal(AccountOwnership.Unknown, unverified.AccountOwnership);
        Assert.Equal(0, policy.ForEntry(unverified));
    }

    [Fact]
    public async Task ImportUsesPolicyBeforeSavingAndChecksEachImport()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseSqlite("Data Source=:memory:").Options);
        await db.Database.OpenConnectionAsync(ct);
        await db.Database.MigrateAsync(ct);
        db.Protocols.AddRange(SeedRunner.CreateProtocols());
        await db.SaveChangesAsync(ct);
        var verifier = new StubVerifier { Results = new() { ["a"] = false } };
        var policy = new InventoryPolicyAspect(new AbstainOnMiss(), NullLogger<InventoryPolicyAspect>.Instance);
        var service = new IpEntryService(db, new EntryChangeChannel(), new LinkBuilderRegistry([]), null!, Settings, verifier, policy);

        await service.QuickImportAsync(new("192.0.2.1 1080 a pass"), ct);
        verifier.Results = new() { ["b"] = true };
        await service.QuickImportAsync(new("192.0.2.1 1081 b pass"), ct);

        Assert.Equal(2, verifier.Queries.Count);
        var stored = await db.IpEntries.AsNoTracking().OrderBy(e => e.Id).Select(e => e.AccountOwnership).ToArrayAsync(ct);
        Assert.Equal([AccountOwnership.Unknown, AccountOwnership.Owned], stored);
    }

    [Fact]
    public async Task VerifierFailureDoesNotAbortImport_ButUserCancellationStillStopsIt()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseSqlite("Data Source=:memory:").Options);
        await db.Database.OpenConnectionAsync(ct);
        await db.Database.MigrateAsync(ct);
        db.Protocols.AddRange(SeedRunner.CreateProtocols());
        await db.SaveChangesAsync(ct);
        using var stop = new CancellationTokenSource();
        var verifier = new StubVerifier { Results = [], Fail = () => throw new HttpRequestException() };
        var service = new IpEntryService(db, new EntryChangeChannel(), new LinkBuilderRegistry([]), null!, Settings, verifier);
        var result = await service.QuickImportAsync(new("192.0.2.1 1080 alpha pass"), ct);
        Assert.Equal(1, result.Created);
        verifier.Fail = () => { stop.Cancel(); stop.Token.ThrowIfCancellationRequested(); };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.QuickImportAsync(new("192.0.2.2 1080 beta pass"), stop.Token));
        Assert.Equal(AccountOwnership.Unknown, (await db.IpEntries.AsNoTracking().SingleAsync(ct)).AccountOwnership);
    }

    private sealed class AbstainOnMiss : IInventoryPolicy
    {
        public AccountOwnership Classify(bool? listed) => listed == true ? AccountOwnership.Owned : AccountOwnership.Unknown;
    }

    private sealed class StubVerifier : IAccountVerifier
    {
        public Uri? Endpoint { get; set; } = new("https://inventory.invalid/verify");
        public Action? Fail { get; set; }
        public List<string[]> Queries { get; } = [];
        public required Dictionary<string, bool> Results { get; set; }

        public Task<IReadOnlyDictionary<string, bool>> VerifyAsync(IEnumerable<string> usernames, CancellationToken ct)
        {
            Fail?.Invoke();
            Queries.Add(usernames.ToArray());
            return Task.FromResult<IReadOnlyDictionary<string, bool>>(Results);
        }
    }
}
