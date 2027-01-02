using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using ExitLink.Application.Abstractions;
using ExitLink.Application.Common;
using ExitLink.Application.Data;
using ExitLink.Application.IpPool;
using ExitLink.Application.LinkBuilders;
using ExitLink.Domain.Entities;
using ExitLink.Domain.Enums;
using Xunit;

namespace ExitLink.Infrastructure.Tests;

/// <summary>
/// 出口节点高级筛选：最多 1000 个词，多个词时结果按粘贴顺序排。
/// jsonCollectionParameter=true 对应线上 Program.cs 的配置（单个 JSON 参数），false 是 EF Core 10 默认的逐个参数。
/// </summary>
public sealed class IpEntrySearchTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ThousandIps_ReturnAllMatches_InPasteOrder(bool jsonCollectionParameter)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var database = await TestDatabase.CreateAsync(jsonCollectionParameter, ct);
        var entries = await database.AddNumberedEntriesAsync(1100, ct);
        var service = database.CreateService();
        var pasted = Shuffled(entries.Skip(100).ToList()).Select(e => e.Address).ToArray();

        var first = await service.ListAsync(Query(pasted, page: 1, pageSize: 20), ct);
        var second = await service.ListAsync(Query(pasted, page: 2, pageSize: 20), ct);

        Assert.Equal(1000, first.Total);
        Assert.Equal(pasted.Take(20), first.Items.Select(x => x.Address));
        Assert.Equal(pasted.Skip(20).Take(20), second.Items.Select(x => x.Address));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ThousandKeywords_ReturnAllMatches_InPasteOrder(bool jsonCollectionParameter)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var database = await TestDatabase.CreateAsync(jsonCollectionParameter, ct);
        var entries = await database.AddNumberedEntriesAsync(1100, ct);
        var service = database.CreateService();
        var pastedEntries = Shuffled(entries.Skip(100).ToList());
        var pasted = pastedEntries.Select(e => e.SocksUser).ToArray();

        var result = await service.ListAsync(Query(pasted, page: 1, pageSize: 1000), ct);

        Assert.Equal(1000, result.Total);
        Assert.Equal(pastedEntries.Select(e => e.Id), result.Items.Select(x => x.Id));
    }

    [Fact]
    public async Task MoreThanMaxTerms_OnlyFirstThousandAreUsed()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var database = await TestDatabase.CreateAsync(jsonCollectionParameter: true, ct);
        var entries = await database.AddNumberedEntriesAsync(1001, ct);
        var service = database.CreateService();
        var search = string.Join('\n', entries.Select(e => e.Address));

        var result = await service.ListAsync(
            new IpEntryQuery(Search: search, PageSize: 1000).ToFilter(),
            ct);

        Assert.Equal(1001, IpEntrySearchTerms.Split(search).Length);
        Assert.Equal(1000, result.Total);
        Assert.DoesNotContain(result.Items, x => x.Address == entries[entries.Count - 1].Address);
    }

    [Fact]
    public async Task MixedTerms_OrderByFirstMatchedTerm_AndIpTermsMatchExactly()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var database = await TestDatabase.CreateAsync(jsonCollectionParameter: true, ct);
        var alpha = Entry("203.0.113.1", "alpha");
        var beta = Entry("203.0.113.2", "beta");
        var alphaBeta = Entry("203.0.113.3", "alpha beta");
        var gamma = Entry("203.0.113.4", "gamma");
        // IP 词只按出口 IP 精确匹配：备注里带这个 IP、或 IP 以它开头的节点都不算命中。
        var lookalike = Entry("203.0.113.10", "copy of 203.0.113.1");
        var domain = Entry("edge.example.org", "zeta");
        database.Db.IpEntries.AddRange(alpha, beta, alphaBeta, gamma, lookalike, domain);
        await database.Db.SaveChangesAsync(ct);
        var service = database.CreateService();
        const string search = "beta, 203.0.113.1; alpha 203.0.113.4\nexample.org";

        var all = await service.ListAsync(new IpEntryQuery(Search: search, PageSize: 20).ToFilter(), ct);
        var secondPage = await service.ListAsync(new IpEntryQuery(Search: search, Page: 2, PageSize: 2).ToFilter(), ct);
        var single = await service.ListAsync(new IpEntryQuery(Search: "alpha", PageSize: 20).ToFilter(), ct);

        // beta 排第一：beta、alpha beta 都命中，同一个词按 ID 倒序；alpha 节点先命中 203.0.113.1；按域名命中的排最后。
        var expected = new[] { beta, alphaBeta }.OrderByDescending(x => x.Id)
            .Concat([alpha, gamma, domain])
            .Select(x => x.Id)
            .ToArray();
        Assert.Equal(5, all.Total);
        Assert.Equal(expected, all.Items.Select(x => x.Id));
        Assert.Equal(5, secondPage.Total);
        Assert.Equal(expected.Skip(2).Take(2), secondPage.Items.Select(x => x.Id));

        // 只有一个词时保持原来的 ID 倒序。
        Assert.Equal(new[] { alpha, alphaBeta }.OrderByDescending(x => x.Id).Select(x => x.Id), single.Items.Select(x => x.Id));
    }

    [Theory]
    [InlineData("1.0.0.0", "AU")]
    [InlineData("1.0.0.255", "AU")]
    [InlineData("1.0.1.0", "CN")]
    [InlineData("8.8.8.8", "US")]
    [InlineData("::ffff:8.8.8.8", "US")]
    [InlineData("[2001:4860:4860::8888]", "US")]
    [InlineData("10.0.0.1", null)]
    [InlineData("192.0.2.2", null)]
    [InlineData("2001:db8::1", null)]
    [InlineData("::1", null)]
    [InlineData("edge.example.org", null)]
    public void CountryLookup_MatchesPublicRangesOnly(string address, string? expected)
        => Assert.Equal(expected, IpCountryLookup.Find(address));

    [Fact]
    public async Task OnlineCountry_OverridesOfflineForListFilterDetailsAndAliases()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var database = await TestDatabase.CreateAsync(true, ct);
        var upstream = Entry("8.8.8.8", "online");
        var local = Entry("", "direct");
        local.OutboundMode = OutboundMode.LocalDirect;
        var offline = Entry("1.0.0.1", "fallback");
        database.Db.IpEntries.AddRange(upstream, local, offline);
        await database.Db.SaveChangesAsync(ct);
        var lookup = new TestOnlineLookup();
        var service = database.CreateService(lookup);

        var first = await service.ListAsync(new IpEntryQuery(PageSize: 1).ToFilter(), ct);
        Assert.Equal("AU", Assert.Single(first.Items).CountryCode);
        Assert.Equal(new[] { "1.0.0.1" }, Assert.Single(lookup.Calls));
        var page = await service.ListAsync(new IpEntryQuery(CountryCode: "JP", PageSize: 1, Page: 2).ToFilter(), ct);
        Assert.Equal(2, page.Total);
        Assert.Equal("JP", Assert.Single(page.Items).CountryCode);
        Assert.Equal(2, lookup.Calls.Count);
        Assert.Equal("JP", (await service.GetAsync(upstream.Id, ct))!.CountryCode);
        var shares = await service.BuildLinkShareInfosAsync([upstream.Id, local.Id, offline.Id], ct);
        Assert.Equal(new[] { "JP-8.8.8.8", "JP-本机直出", "AU-1.0.0.1" }, shares.Select(s => s.Alias));
    }

    private sealed class TestOnlineLookup : IOnlineCountryLookup
    {
        public List<string[]> Calls { get; } = [];

        public Task<IReadOnlyDictionary<string, string>> LookupAsync(IEnumerable<string> hosts, CancellationToken ct)
        {
            var addresses = hosts.ToArray();
            Calls.Add(addresses);
            return Task.FromResult<IReadOnlyDictionary<string, string>>(addresses
                .Where(ip => ip is "8.8.8.8" or "1.1.1.1").ToDictionary(ip => ip, _ => "JP"));
        }
    }

    [Fact]
    public async Task CountryFilter_UsesCurrentAddressBeforePagingAndPreservesSearchOrder()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var database = await TestDatabase.CreateAsync(true, ct);
        var db = database.Db;
        var first = Entry("8.8.8.8", "first");
        var second = Entry("2001:4860:4860::8888", "second");
        var direct = Entry("", "local");
        direct.OutboundMode = OutboundMode.LocalDirect;
        db.IpEntries.AddRange(first, second, direct, Entry("edge.example.org", "other"));
        db.Protocols.Add(new Protocol { Code = ProtocolCode.Vmess });
        await db.SaveChangesAsync(ct);
        var service = database.CreateService();
        var page = await service.ListAsync(new IpEntryQuery(CountryCode: "us", PageSize: 1, Page: 2).ToFilter(), ct);
        Assert.Equal(2, page.Total);
        Assert.Equal(first.Id, Assert.Single(page.Items).Id);
        var ordered = await service.ListAsync(new IpEntryQuery(Search: "first second other", CountryCode: "US").ToFilter(), ct);
        Assert.Equal(new[] { first.Id, second.Id }, ordered.Items.Select(e => e.Id));
        Assert.All(ordered.Items, e => Assert.Equal("US", e.CountryCode));

        var imported = await service.QuickImportAsync(new("1.0.0.1 1080 demo sample"), ct);
        Assert.Equal(1, imported.Created);
        await service.UpdateAsync(new(first.Id, "1.1.1.1", 1080, "demo2", "sample", null), ct);
        Assert.Equal("AU", (await service.GetAsync(first.Id, ct))!.CountryCode);
        var au = await service.ListAsync(new IpEntryQuery(CountryCode: "AU").ToFilter(), ct);
        Assert.Equal(3, au.Total);
        Assert.Contains(au.Items, e => e.Id == direct.Id && e.CountryCode == "AU");
        Assert.Contains(au.Items, e => e.Id == imported.Rows.Single().Id && e.CountryCode == "AU");
    }

    [Fact]
    public async Task LinkAliases_UseCountryDashHostForDisplayAndAllProtocolsInSingleAndBatchCopy()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var database = await TestDatabase.CreateAsync(true, ct);
        var db = database.Db;
        var gateway = await db.GatewayConfigs.SingleAsync(ct);
        gateway.PublicHost = "entry.example.org";
        db.Protocols.AddRange(
            new Protocol { Code = ProtocolCode.Vless, DisplayName = "VLESS", InboundPort = 443,
                LinkTemplate = "vless://${uuid}@${host}:${port}#${remark}" },
            new Protocol { Code = ProtocolCode.Vmess, DisplayName = "VMess", InboundPort = 1234 },
            new Protocol { Code = ProtocolCode.Socks, DisplayName = "SOCKS5", InboundPort = 5001 });
        await db.SaveChangesAsync(ct);
        var service = database.CreateService();
        var upstream = await service.CreateAsync(new("8.8.8.8", 1080, "demo", "sample", "内部备注"), ct);
        var domain = await service.CreateAsync(new("edge.example.org", 1080, "demo2", "sample", null), ct);
        var local = await service.CreateAsync(new("", 0, "", "", null, OutboundMode.LocalDirect), ct);

        static void Check(IpEntryLinkShareInfo share, string name)
        {
            Assert.Equal(name, share.Alias);
            Assert.Equal("entry.example.org", share.ClientEntryHost);
            foreach (var protocol in new[] { "VLESS", "SOCKS5" })
                Assert.Equal(name, Uri.UnescapeDataString(share.Links[protocol].Split('#').Last()));
            using var json = System.Text.Json.JsonDocument.Parse(Convert.FromBase64String(share.Links["VMess"]["vmess://".Length..]));
            Assert.Equal(name, json.RootElement.GetProperty("ps").GetString());
        }

        Check(await service.BuildLinkShareInfoAsync(upstream, ct), "US-8.8.8.8");
        var batch = await service.BuildLinkShareInfosAsync([domain, local, upstream], ct);
        Check(batch[0], "edge.example.org");
        Check(batch[1], "AU-本机直出");
        Check(batch[2], "US-8.8.8.8");
    }

    private sealed class TestPublicAddressResolver : IPublicAddressResolver
    {
        public Task<IReadOnlyList<string>> GetIpAddressesAsync(CancellationToken ct)
            => Task.FromResult<IReadOnlyList<string>>(["1.1.1.1"]);
    }

    private static IpEntryFilter Query(IEnumerable<string> terms, int page, int pageSize)
        => new IpEntryQuery(Search: string.Join('\n', terms), Page: page, PageSize: pageSize).ToFilter();

    /// <summary>固定的乱序（步长 7 与 1000 互质），既不是 ID 正序也不是倒序。</summary>
    private static List<IpEntry> Shuffled(IReadOnlyList<IpEntry> entries)
        => Enumerable.Range(0, entries.Count).Select(i => entries[i * 7 % entries.Count]).ToList();

    private static IpEntry Entry(string ip, string remark, string? socksUser = null)
        => new()
        {
            Address = ip,
            Port = 1080,
            SocksUser = socksUser ?? $"user-{ip}",
            SocksPass = "password",
            Uuid = Guid.NewGuid().ToString("N"),
            InboundPassword = "password",
            Remark = remark
        };

    private sealed class TestDatabase(SqliteConnection connection, AppDbContext db) : IAsyncDisposable
    {
        public AppDbContext Db { get; } = db;

        public static async Task<TestDatabase> CreateAsync(bool jsonCollectionParameter, CancellationToken ct)
        {
            var connection = new SqliteConnection("Data Source=:memory:;Foreign Keys=True");
            await connection.OpenAsync(ct);
            var options = new DbContextOptionsBuilder<AppDbContext>()
                .UseSqlite(connection, sqlite =>
                {
                    if (jsonCollectionParameter)
                        sqlite.UseParameterizedCollectionMode(ParameterTranslationMode.Parameter);
                })
                .Options;
            var db = new AppDbContext(options);
            await db.Database.EnsureCreatedAsync(ct);

            db.GatewayConfigs.Add(new GatewayConfig { Id = 1 });
            await db.SaveChangesAsync(ct);
            return new TestDatabase(connection, db);
        }

        /// <summary>编号节点：IP 10.0.x.y、账号 acct-0000 起，编号定长，互相不是子串。</summary>
        public async Task<IReadOnlyList<IpEntry>> AddNumberedEntriesAsync(int count, CancellationToken ct)
        {
            var entries = Enumerable.Range(0, count)
                .Select(i => Entry($"10.0.{i / 256}.{i % 256}", $"remark-{i:D4}", $"acct-{i:D4}"))
                .ToList();
            Db.IpEntries.AddRange(entries);
            await Db.SaveChangesAsync(ct);
            return entries;
        }

        public IpEntryService CreateService(IOnlineCountryLookup? onlineCountries = null)
            => new(
                Db,
                new EntryChangeChannel(),
                new LinkBuilderRegistry([new VlessLinkBuilder(), new VmessLinkBuilder(), new SocksLinkBuilder()]),
                new TestPublicAddressResolver(),
                Options.Create(new IpEntryServiceOptions()), onlineCountries: onlineCountries);

        public async ValueTask DisposeAsync()
        {
            await Db.DisposeAsync();
            await connection.DisposeAsync();
        }
    }
}
