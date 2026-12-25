using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using Grpc.Core;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using ExitLink.Application.Abstractions;
using ExitLink.Application.Data;
using ExitLink.Application.Setup;
using Xray.App.Stats.Command;

namespace ExitLink.Infrastructure.Xray;

// Optional listeners must yield their port before an inbound is started or rolled back.
public interface IXrayPortListener
{
    int Port { get; }
    Task SetReservedAsync(bool reserved, CancellationToken ct);
}

/// <summary>只管理自己创建的子进程。进程切换与增量下发互斥，避免把旧配置写进新进程。</summary>
public sealed class XrayProcessHost(
    SetupState setup,
    BootstrapConfigWriter writer,
    XrayChannelFactory channels,
    IOptions<XrayOptions> options,
    IHostEnvironment environment,
    ILogger<XrayProcessHost> log,
    IXrayPortListener? optionalListener = null) : BackgroundService, IXrayConfigManager
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly string _binary = XrayPathResolver.ResolveBinary(options.Value, environment);
    private readonly int _apiPort = new Uri(options.Value.GrpcEndpoint).Port;
    private Process? _child;
    private volatile bool _ready;
    public bool IsReady => _ready;
    internal int? ProcessId => _child?.Id;

    public async Task WhenReadyAsync(Func<Task> action, CancellationToken ct)
    {
        while (true)
        {
            await _gate.WaitAsync(ct);
            try
            {
                if (_ready && _child is { HasExited: false })
                {
                    await action();
                    return;
                }
            }
            finally { _gate.Release(); }
            await Task.Delay(500, ct);
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await setup.WaitAsync(stoppingToken);
        var delay = 1;
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                var pause = 1;
                await _gate.WaitAsync(stoppingToken);
                try
                {
                    if (_child is { HasExited: true })
                    {
                        log.LogWarning("Xray exited with status {Code}; retrying in {Delay}s", _child.ExitCode, delay);
                        await StopChildAsync();
                        pause = delay;
                        delay = Math.Min(30, delay * 2);
                    }
                    else if (_child is null)
                    {
                        var path = await writer.RegenerateAsync(stoppingToken);
                        await StartChildAsync(path, stoppingToken);
                        _ready = true;
                    }
                    else if (DateTime.Now - _child.StartTime >= TimeSpan.FromSeconds(30)) delay = 1;
                }
                catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
                {
                    await StopChildAsync();
                    log.LogError(ex, "Cannot start Xray; retrying in {Delay}s", delay);
                    pause = delay;
                    delay = Math.Min(30, delay * 2);
                }
                finally { _gate.Release(); }
                await Task.Delay(TimeSpan.FromSeconds(pause), stoppingToken);
            }
        }
        finally
        {
            await _gate.WaitAsync(CancellationToken.None);
            try { await StopChildAsync(); }
            finally { _gate.Release(); }
        }
    }

    public async Task ApplyAsync(AppDbContext db, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var stopped = false;
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            try
            {
                await db.SaveChangesAsync(acceptAllChangesOnSuccess: false, ct);
                await writer.WithCandidateAsync(db, async path =>
                {
                    await ValidateAsync(path, ct);
                    await StopChildAsync();
                    stopped = true;
                    await StartChildAsync(path, ct, db);
                    File.Move(path, writer.RuntimePath, overwrite: true);
                    await tx.CommitAsync(CancellationToken.None);
                }, ct);
                db.ChangeTracker.AcceptAllChanges();
                _ready = true;
            }
            catch
            {
                await tx.RollbackAsync(CancellationToken.None);
                if (stopped)
                {
                    await StopChildAsync();
                    try
                    {
                        var previous = await writer.RegenerateAsync(CancellationToken.None);
                        await StartChildAsync(previous, CancellationToken.None);
                        _ready = true;
                    }
                    catch (Exception ex)
                    {
                        await StopChildAsync();
                        log.LogError(ex, "Xray rollback restart failed; supervisor will retry");
                    }
                }
                throw;
            }
        }
        finally { _gate.Release(); }
    }

    private Process Launch(string path, bool test)
    {
        if (!File.Exists(_binary)) throw new FileNotFoundException("未找到 Xray，请检查 Xray:BinaryPath。", _binary);
        var start = new ProcessStartInfo(_binary)
        {
            WorkingDirectory = Path.GetDirectoryName(_binary)!,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        start.ArgumentList.Add("run");
        if (test) start.ArgumentList.Add("-test");
        start.ArgumentList.Add("-config");
        start.ArgumentList.Add(path);
        return Process.Start(start) ?? throw new InvalidOperationException("无法启动 Xray。");
    }

    private async Task ValidateAsync(string path, CancellationToken ct)
    {
        using var test = Launch(path, test: true);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        try { await test.WaitForExitAsync(timeout.Token); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new InvalidOperationException("Xray 配置校验超时，未应用修改。");
        }
        finally { await TerminateAsync(test); }
        if (test.ExitCode != 0) throw new InvalidOperationException("Xray 配置校验未通过，请检查模板和服务日志。");
    }

    private async Task StartChildAsync(string path, CancellationToken ct, AppDbContext? candidate = null)
    {
        if (optionalListener is { } listener)
        {
            var reserved = candidate is null
                ? await writer.ReservesInboundPortAsync(listener.Port, ct)
                : await BootstrapConfigWriter.ReservesInboundPortAsync(candidate, listener.Port, ct);
            await listener.SetReservedAsync(reserved, ct);
        }
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        var token = timeout.Token;
        // 不接管其他服务正在使用的管理端口，也不对它执行节点更新。
        for (var attempt = 0; ; attempt++)
        {
            using var probe = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            // Linux 上旧 gRPC 连接可能仍在 TIME_WAIT；Windows 在进程退出后可能稍迟才释放端口。
            if (!OperatingSystem.IsWindows()) probe.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            try
            {
                probe.Bind(new IPEndPoint(IPAddress.Loopback, _apiPort));
                probe.Listen(1);
                break;
            }
            catch (SocketException ex)
            {
                if (attempt == 15) throw new InvalidOperationException("Xray 管理端口已被占用。", ex);
                await Task.Delay(100, token);
            }
        }
        _child = Launch(path, test: false);
        var client = new StatsService.StatsServiceClient(channels.Channel);
        try
        {
            while (!_child.HasExited)
            {
                await Task.Delay(180, token);
                try
                {
                    await client.GetSysStatsAsync(new SysStatsRequest(), cancellationToken: token);
                    if (_child.HasExited) break;
                    log.LogInformation("Xray ready (PID {Pid})", _child.Id);
                    return;
                }
                catch (RpcException) when (!token.IsCancellationRequested) { }
            }
            throw new InvalidOperationException("Xray 启动失败，请检查端口冲突和服务日志。");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new InvalidOperationException("Xray 管理接口未就绪，请检查模板和服务日志。");
        }
    }

    private async Task StopChildAsync()
    {
        _ready = false;
        if (_child is null) return;
        await TerminateAsync(_child);
        _child.Dispose();
        _child = null;
    }

    private static async Task TerminateAsync(Process child)
    {
        if (child.HasExited) return;
        try { child.Kill(entireProcessTree: true); }
        catch (InvalidOperationException) when (child.HasExited) { }
        await child.WaitForExitAsync(CancellationToken.None);
    }
}
