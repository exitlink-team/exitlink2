using System.Net;
using System.Net.Sockets;
using System.Text.RegularExpressions;
using ExitLink.Web.Components.Layout;

namespace ExitLink.Web.Services;

public sealed record ReleaseCheck(string? Latest = null, DateTimeOffset? CheckedAt = null,
    bool Checking = false, string? Error = null, bool Available = false);

/// <summary>全站共用一次检查。定时任务只读 GitHub，不接触安装接口。</summary>
public sealed class PanelUpdates : BackgroundService
{
    private const string SocketPath = "/run/exitlink-update.sock";
    private const string StatusPath = "/run/exitlink-update.status";
    private readonly IHttpClientFactory _clients;
    private readonly ILogger<PanelUpdates> _log;
    private volatile ReleaseCheck _check = new();
    private int _checking;

    public string Current { get; }
    public string? Repository { get; }
    public ReleaseCheck Check => _check;
    public event Action? Changed;

    public PanelUpdates(IHttpClientFactory clients, ILogger<PanelUpdates> log)
        : this(clients, log, AppContext.BaseDirectory) { }

    internal PanelUpdates(IHttpClientFactory clients, ILogger<PanelUpdates> log, string directory)
    {
        _clients = clients;
        _log = log;
        Current = MainLayout.ReadPanelVersion(directory);
        // 安装器在切换前写入只读发布目录。本地包和源码运行不猜测仓库，也不联网。
        try
        {
            var path = Path.Combine(directory, "update-repo");
            if (File.Exists(path) && File.ReadLines(path).FirstOrDefault() is { } repo &&
                Regex.IsMatch(repo, @"\A[A-Za-z0-9_-]+/(?!\.{1,2}\z)[A-Za-z0-9_.-]+\z"))
                Repository = repo;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            log.LogWarning(ex, "无法读取面板更新来源");
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (Repository is null) return;
        using var timer = new PeriodicTimer(TimeSpan.FromHours(6));
        do { await CheckAsync(stoppingToken); }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    // 与受限安装服务使用相同的版本规则。仅正式版可作目标，不把未知构建当成 0.0.0。
    private static Version? Parse(string tag, bool installed = false)
    {
        var separator = tag.IndexOf('-');
        if (installed && separator >= 0)
        {
            if (!Regex.IsMatch(tag[separator..], @"\A-[0-9A-Za-z][0-9A-Za-z.-]*\z")) return null;
            tag = tag[..separator];
        }
        return Regex.IsMatch(tag, @"\Av(0|[1-9][0-9]{0,8})(\.(0|[1-9][0-9]{0,8})){2}\z")
            ? Version.Parse(tag[1..]) : null;
    }

    internal static bool IsNewer(string current, string target) =>
        Parse(current, true) is { } from && Parse(target) is { } to &&
        (to > from || (to == from && current.Contains('-')));

    public async Task CheckAsync(CancellationToken ct = default)
    {
        if (Repository is null || Interlocked.Exchange(ref _checking, 1) != 0) return;
        try
        {
            _check = _check with { Checking = true };
            Changed?.Invoke();
            using var client = _clients.CreateClient("panel-releases");
            var releases = $"https://github.com/{Repository}/releases/";
            using var request = new HttpRequestMessage(HttpMethod.Head, releases + "latest");
            request.Headers.UserAgent.ParseAdd("ExitLink");
            using var response = await client.SendAsync(request, ct);
            var prefix = releases + "tag/";
            var location = response.Headers.Location?.OriginalString;
            if (response.StatusCode is not (HttpStatusCode.Found or HttpStatusCode.MovedPermanently or HttpStatusCode.SeeOther)
                || location is null || !location.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
                || Parse(location[prefix.Length..]) is null)
            {
                _check = new(CheckedAt: DateTimeOffset.UtcNow, Error: "未找到可用的正式版，请检查 GitHub Release 和版本标签。");
                return;
            }

            var tag = location[prefix.Length..];
            _check = new(tag, DateTimeOffset.UtcNow, Available: IsNewer(Current, tag),
                Error: Parse(Current, true) is null ? "当前版本号无法比较，请手动升级。" : null);
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException)
        {
            _check = new(CheckedAt: DateTimeOffset.UtcNow, Error: "无法连接 GitHub，请稍后重试。正在运行的版本不受影响。");
        }
        finally
        {
            Interlocked.Exchange(ref _checking, 0);
            Changed?.Invoke();
        }
    }

    // /run 下的状态由独立的 systemd 服务原子写入，不随面板重启消失。
    public (string? State, string? Tag) Installation => Repository is null ? default : ReadStatus(StatusPath);

    internal static (string? State, string? Tag) ReadStatus(string path)
    {
        try
        {
            if (File.Exists(path) && File.ReadLines(path).FirstOrDefault()?.Split(' ') is [var state, var tag]
                && Parse(tag) is not null && state is "running" or "success" or "failed")
            {
                if (state == "running" && File.GetLastWriteTimeUtc(path) < DateTime.UtcNow.AddMinutes(-35))
                    state = "failed";
                return (state, tag);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return default;
    }

    internal async Task<bool> RequestInstallAsync(string? target, CancellationToken ct)
    {
        // 只接受检查结果中的确切版本；仓库、URL、命令和安装参数均不能由请求提供。
        if (Check is not { Checking: false, Available: true, Latest: { } latest } || target != latest ||
            !OperatingSystem.IsLinux() || Installation.State == "running") return false;

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        try
        {
            using var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            await socket.ConnectAsync(new UnixDomainSocketEndPoint(SocketPath), timeout.Token);
            await using var stream = new NetworkStream(socket);
            await stream.WriteAsync(System.Text.Encoding.ASCII.GetBytes(latest + "\n"), timeout.Token);
            using var reader = new StreamReader(stream);
            return await reader.ReadLineAsync(timeout.Token) == "accepted";
        }
        catch (Exception ex) when (ex is SocketException or IOException or OperationCanceledException)
        {
            _log.LogWarning(ex, "无法提交面板升级请求");
            return false;
        }
    }
}
