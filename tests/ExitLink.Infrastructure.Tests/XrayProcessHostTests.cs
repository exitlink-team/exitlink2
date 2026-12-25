using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using ExitLink.Application.Data;
using ExitLink.Application.Settings;
using ExitLink.Application.Setup;
using ExitLink.Infrastructure.Xray;
using ExitLink.Web.Services;
using Xunit;

namespace ExitLink.Infrastructure.Tests;

public sealed class XrayProcessHostTests
{
    [Fact]
    public async Task ManagedProcess_StartsAfterSetup_RestartsRecoversAndStops()
    {
        var binary = Environment.GetEnvironmentVariable("XRAY_TEST_BINARY");
        Assert.SkipWhen(string.IsNullOrWhiteSpace(binary), "Set XRAY_TEST_BINARY to exercise the managed process.");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(65));
        var ct = timeout.Token;
        var dir = Directory.CreateTempSubdirectory();
        var runtime = Path.Combine(dir.FullName, "runtime.json");
        var factory = new Factory(new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite($"Data Source={dir.FullName}/test.db;Pooling=False").Options);
        var setup = new SetupState();
        var api = Port();
        var opts = Options.Create(new XrayOptions { BinaryPath = binary, RuntimeConfigPath = runtime, GrpcEndpoint = $"http://127.0.0.1:{api}" });
        var env = new EnvironmentStub();
        using var channels = new XrayChannelFactory(opts, NullLogger<XrayChannelFactory>.Instance);
        var writer = new BootstrapConfigWriter(factory, opts, env, OutboundMark.Disabled,
            NullLogger<BootstrapConfigWriter>.Instance);
        var optionalPort = Port();
        await using var redirect = new PanelHttpListener(new IPEndPoint(IPAddress.Loopback, optionalPort),
            IPAddress.Loopback, NullLogger<PanelHttpListener>.Instance);
        await redirect.StartAsync(ct);
        using var host = new XrayProcessHost(setup, writer, channels, opts, env, NullLogger<XrayProcessHost>.Instance, redirect);
        await host.StartAsync(ct);
        try
        {
            await using var db = factory.CreateDbContext();
            await db.Database.EnsureCreatedAsync(ct);
            await SetupTests.InstallAllProtocolsAsync(db, ct);
            Assert.Null(host.ProcessId);
            Assert.False(File.Exists(runtime));
            var gateway = await db.GatewayConfigs.SingleAsync(ct);
            var template = JsonNode.Parse(gateway.BootstrapTemplate)!;
            var listeners = template["inbounds"]!.AsArray();
            foreach (var inbound in listeners)
            {
                inbound!["listen"] = "127.0.0.1";
                inbound["port"] = inbound["tag"]!.ToString() switch
                {
                    "api" => api, "inbound-socks" => optionalPort, _ => Port()
                };
            }
            gateway.BootstrapTemplate = template.ToJsonString();
            await db.SaveChangesAsync(ct);
            setup.Prepare(dir.FullName, true, NullLogger.Instance);
            await WaitUntilAsync(() => host.IsReady, ct);
            var first = host.ProcessId;
            var service = new GatewayConfigService(db, host, null!);
            var dto = await service.GetAsync(ct);
            await service.UpdateAsync(dto with { PublicHost = "changed.example.org" }, ct);
            Assert.Equal(first, host.ProcessId);
            dto = await service.GetAsync(ct);
            await service.UpdateAsync(dto with { SocksEnabled = false }, ct);
            Assert.NotEqual(first, host.ProcessId);
            Assert.DoesNotContain("inbound-socks", await File.ReadAllTextAsync(runtime, ct));
            // Disabling the SOCKS inbound should give the optional port back to HTTP.
            using var http = new HttpClient(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false });
            using var response = await http.GetAsync($"http://127.0.0.1:{optionalPort}/", ct);
            Assert.Equal(HttpStatusCode.TemporaryRedirect, response.StatusCode);
            var running = host.ProcessId;
            dto = await service.GetAsync(ct);
            var broken = JsonNode.Parse(dto.BootstrapTemplate)!;
            broken["inbounds"]![1]!["streamSettings"]!["network"] = "not-a-transport";
            await Assert.ThrowsAsync<InvalidOperationException>(() => service.UpdateAsync(dto with { BootstrapTemplate = broken.ToJsonString() }, ct));
            Assert.Equal(running, host.ProcessId);
            Assert.Equal(dto, await service.GetAsync(ct));

            using var occupied = new TcpListener(IPAddress.Loopback, 0);
            occupied.Start();
            listeners[1]!["port"] = ((IPEndPoint)occupied.LocalEndpoint).Port;
            await Assert.ThrowsAsync<InvalidOperationException>(() => service.UpdateAsync(dto with { BootstrapTemplate = template.ToJsonString() }, ct));
            Assert.Equal(dto, await service.GetAsync(ct));
            Assert.True(host.IsReady);
            var pid = host.ProcessId!.Value;
            using var child = Process.GetProcessById(pid);
            child.Kill();
            await WaitUntilAsync(() => host.IsReady && host.ProcessId != pid, ct);
            Assert.NotNull(host.ProcessId);
        }
        finally
        {
            await host.StopAsync(CancellationToken.None);
            foreach (var name in new[] { "test.db", "test.db-wal", "test.db-shm", "runtime.json" }) File.Delete(Path.Combine(dir.FullName, name));
            dir.Delete();
        }
        Assert.Null(host.ProcessId);
    }

    private static async Task WaitUntilAsync(Func<bool> condition, CancellationToken ct)
    {
        while (!condition()) await Task.Delay(100, ct);
    }

    private static int Port()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private sealed class Factory(DbContextOptions<AppDbContext> options) : IDbContextFactory<AppDbContext>
    {
        public AppDbContext CreateDbContext() => new(options);
    }

    private sealed class EnvironmentStub : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = Environments.Production;
        public string ApplicationName { get; set; } = "ExitLink.Tests";
        public string ContentRootPath { get; set; } = Path.GetTempPath();
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
