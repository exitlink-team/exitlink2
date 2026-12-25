using System.Diagnostics;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using ExitLink.Application.Abstractions;

namespace ExitLink.Infrastructure.Xray;

/// <summary>
/// 运行 `xray version` 读取版本号，结果缓存 5 分钟（换程序后最多 5 分钟内仍是旧结果，可重启 Portal 立即刷新）。
/// </summary>
public sealed partial class XrayVersionProbe(
    IOptions<XrayOptions> opts,
    IHostEnvironment env,
    ILogger<XrayVersionProbe> log) : IXrayVersionProbe
{
    private static readonly TimeSpan CacheDuration = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan CommandTimeout = TimeSpan.FromSeconds(10);

    private readonly SemaphoreSlim _lock = new(1, 1);
    private XrayVersionInfo? _cached;
    private DateTime _cachedAt;

    public async Task<XrayVersionInfo> GetVersionAsync(CancellationToken ct)
    {
        await _lock.WaitAsync(ct);
        try
        {
            if (_cached is not null && DateTime.UtcNow - _cachedAt < CacheDuration)
                return _cached;

            _cached = await ProbeAsync(ct);
            _cachedAt = DateTime.UtcNow;
            return _cached;
        }
        finally
        {
            _lock.Release();
        }
    }

    private async Task<XrayVersionInfo> ProbeAsync(CancellationToken ct)
    {
        var binary = XrayPathResolver.ResolveBinary(opts.Value, env);
        if (!File.Exists(binary))
            return new XrayVersionInfo(null, null, $"找不到 Xray 程序：{binary}");

        var psi = new ProcessStartInfo
        {
            FileName = binary,
            CreateNoWindow = true,
            WorkingDirectory = Path.GetDirectoryName(binary)
        };
        psi.ArgumentList.Add("version");

        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(CommandTimeout);
            var result = await ProcessCaptureRunner.RunAsync(psi, timeout.Token);
            var firstLine = result.StandardOutput
                .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .FirstOrDefault();
            if (result.ExitCode != 0)
                return new XrayVersionInfo(null, firstLine, $"xray version 退出码 {result.ExitCode}：{result.StandardError.Trim()}");

            var version = Parse(firstLine);
            return version is null
                ? new XrayVersionInfo(null, firstLine, "无法从 xray version 的输出里解析版本号")
                : new XrayVersionInfo(version, firstLine, null);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new XrayVersionInfo(null, null, "xray version 超时");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.LogWarning(ex, "Failed to run {Binary} version", binary);
            return new XrayVersionInfo(null, null, $"运行 xray version 失败：{ex.Message}");
        }
    }

    /// <summary>解析 "Xray 26.11.9 (Xray, Penetrates Everything.) ..." 这样的第一行。</summary>
    internal static Version? Parse(string? line)
    {
        if (string.IsNullOrWhiteSpace(line)) return null;
        var match = VersionPattern().Match(line);
        return match.Success && Version.TryParse(match.Groups[1].Value, out var version) ? version : null;
    }

    [GeneratedRegex(@"^Xray\s+v?(\d+\.\d+\.\d+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex VersionPattern();
}
