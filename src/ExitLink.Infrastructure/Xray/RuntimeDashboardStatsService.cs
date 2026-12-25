using System.Globalization;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;
using ExitLink.Application.Abstractions;

namespace ExitLink.Infrastructure.Xray;

public sealed record RuntimeDashboardStats(
    bool KernelReachable,
    long OsUptimeSeconds,
    double? LoadAverage1Minute,
    double? LoadAverage5Minutes,
    double? LoadAverage15Minutes,
    long TotalUplinkBytes,
    long TotalDownlinkBytes,
    bool TrafficStatsAvailable,
    DateTimeOffset? TrafficSampledAt,
    long BusinessUplinkBytes,
    long BusinessDownlinkBytes,
    bool BusinessTrafficStatsAvailable,
    DateTimeOffset? BusinessTrafficSampledAt,
    double? UplinkBytesPerSecond,
    double? DownlinkBytesPerSecond,
    int TcpConnectionCount,
    int UdpConnectionCount,
    IReadOnlyList<string> IpAddresses,
    int CpuCores,
    double? CpuUsagePercent,
    long MemoryTotalBytes,
    long MemoryUsedBytes,
    long SwapTotalBytes,
    long SwapUsedBytes,
    long StorageTotalBytes,
    long StorageUsedBytes);

public sealed class RuntimeDashboardStatsService(
    IXrayTrafficSnapshotProvider trafficSnapshots,
    IPublicAddressResolver addresses,
    ILogger<RuntimeDashboardStatsService> logger)
{
    private readonly object _sampleLock = new();
    private CpuTimes? _lastCpuTimes;
    private NetworkTrafficSample? _lastNetworkTrafficSample;
    private RuntimeDashboardStats? _last;
    private long _sampledAt;

    public async Task<RuntimeDashboardStats> GetAsync(CancellationToken ct)
    {
        var ips = await addresses.GetIpAddressesAsync(ct);
        lock (_sampleLock)
        {
            // 多个仪表盘共用一次采样，避免相邻请求之间的时间过短导致速率失真。
            var now = Environment.TickCount64;
            if (_last is not null && now - _sampledAt < 1000) return _last;
            _last = Sample(ips);
            _sampledAt = now;
            return _last;
        }
    }

    private RuntimeDashboardStats Sample(IReadOnlyList<string> ips)
    {
        var traffic = trafficSnapshots.Current;
        var load = TryReadLoadAverage();
        var network = GetLocalNetworkStats();
        var resources = SampleHostResources();

        return new RuntimeDashboardStats(
            KernelReachable: traffic.SystemStatsAvailable || traffic.Available,
            OsUptimeSeconds: Math.Max(0, Environment.TickCount64 / 1000),
            LoadAverage1Minute: load?.OneMinute,
            LoadAverage5Minutes: load?.FiveMinutes,
            LoadAverage15Minutes: load?.FifteenMinutes,
            TotalUplinkBytes: network.SentBytes,
            TotalDownlinkBytes: network.ReceivedBytes,
            TrafficStatsAvailable: network.TrafficStatsAvailable,
            TrafficSampledAt: network.SampledAt,
            BusinessUplinkBytes: traffic.TotalUplinkBytes,
            BusinessDownlinkBytes: traffic.TotalDownlinkBytes,
            BusinessTrafficStatsAvailable: traffic.Available,
            BusinessTrafficSampledAt: traffic.SampledAt,
            UplinkBytesPerSecond: network.UplinkBytesPerSecond,
            DownlinkBytesPerSecond: network.DownlinkBytesPerSecond,
            TcpConnectionCount: network.TcpConnectionCount,
            UdpConnectionCount: network.UdpConnectionCount,
            IpAddresses: ips,
            CpuCores: Environment.ProcessorCount,
            CpuUsagePercent: resources.CpuUsagePercent,
            MemoryTotalBytes: resources.MemoryTotalBytes,
            MemoryUsedBytes: resources.MemoryUsedBytes,
            SwapTotalBytes: resources.SwapTotalBytes,
            SwapUsedBytes: resources.SwapUsedBytes,
            StorageTotalBytes: resources.StorageTotalBytes,
            StorageUsedBytes: resources.StorageUsedBytes);
    }

    private HostResources SampleHostResources()
    {
        double? cpuPercent = null;
        var current = TryReadCpuTimes();
        if (current is not null)
        {
            if (_lastCpuTimes is { } prev)
            {
                var totalDelta = current.Value.Total - prev.Total;
                var idleDelta = current.Value.Idle - prev.Idle;
                if (totalDelta > 0)
                    cpuPercent = Math.Clamp((1.0 - (double)idleDelta / totalDelta) * 100.0, 0, 100);
            }
            _lastCpuTimes = current;
        }

        var memInfo = ReadMemInfo();
        var memTotal = memInfo.GetValueOrDefault("MemTotal");
        var memAvail = memInfo.GetValueOrDefault("MemAvailable");
        var memUsed = memTotal > 0 ? Math.Max(0, memTotal - memAvail) : 0;

        var swapTotal = memInfo.GetValueOrDefault("SwapTotal");
        var swapFree = memInfo.GetValueOrDefault("SwapFree");
        var swapUsed = swapTotal > 0 ? Math.Max(0, swapTotal - swapFree) : 0;

        if (OperatingSystem.IsWindows())
        {
            var memory = new MemoryStatus { Length = (uint)Marshal.SizeOf<MemoryStatus>() };
            if (GlobalMemoryStatusEx(ref memory))
            {
                memTotal = memory.TotalPhysical;
                memUsed = memTotal - memory.AvailablePhysical;
            }
        }

        var storage = TryReadRootStorage();

        return new HostResources(
            cpuPercent,
            memTotal, memUsed,
            swapTotal, swapUsed,
            storage.Total, storage.Used);
    }

    [DllImport("kernel32.dll")]
    private static extern bool GetSystemTimes(out long idle, out long kernel, out long user);

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatus
    {
        public uint Length, Load;
        public long TotalPhysical, AvailablePhysical, TotalPageFile, AvailablePageFile,
            TotalVirtual, AvailableVirtual, AvailableExtendedVirtual;
    }

    [DllImport("kernel32.dll")]
    private static extern bool GlobalMemoryStatusEx(ref MemoryStatus memory);

    private static CpuTimes? TryReadCpuTimes()
    {
        if (OperatingSystem.IsWindows())
            return GetSystemTimes(out var idleTime, out var kernel, out var user)
                ? new CpuTimes(kernel + user, idleTime) : null;

        const string statPath = "/proc/stat";
        if (!File.Exists(statPath)) return null;

        try
        {
            using var reader = new StreamReader(statPath);
            var line = reader.ReadLine();
            if (line is null || !line.StartsWith("cpu ", StringComparison.Ordinal)) return null;

            var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            // parts[0] = "cpu", then: user nice system idle iowait irq softirq steal guest guest_nice
            if (parts.Length < 5) return null;

            long total = 0;
            for (var i = 1; i < Math.Min(parts.Length, 9); i++)
            {
                if (long.TryParse(parts[i], NumberStyles.Integer, CultureInfo.InvariantCulture, out var v))
                    total += v;
            }

            var idle = long.Parse(parts[4], CultureInfo.InvariantCulture);
            if (parts.Length > 5 && long.TryParse(parts[5], NumberStyles.Integer, CultureInfo.InvariantCulture, out var iowait))
                idle += iowait;

            return new CpuTimes(total, idle);
        }
        catch
        {
            return null;
        }
    }

    private static Dictionary<string, long> ReadMemInfo()
    {
        var result = new Dictionary<string, long>(StringComparer.Ordinal);
        const string path = "/proc/meminfo";
        if (!File.Exists(path)) return result;

        try
        {
            foreach (var raw in File.ReadLines(path))
            {
                var colon = raw.IndexOf(':');
                if (colon <= 0) continue;
                var key = raw[..colon];
                var rest = raw[(colon + 1)..].Trim();
                // value is "<number> kB"
                var space = rest.IndexOf(' ');
                var numberText = space > 0 ? rest[..space] : rest;
                if (long.TryParse(numberText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var kb))
                    result[key] = kb * 1024;
            }
        }
        catch
        {
            // ignore
        }

        return result;
    }

    private static (long Total, long Used) TryReadRootStorage()
    {
        try
        {
            var path = OperatingSystem.IsWindows()
                ? Path.GetPathRoot(Environment.CurrentDirectory) ?? "C:\\"
                : "/";
            var drive = new DriveInfo(path);
            if (!drive.IsReady) return (0, 0);

            var total = drive.TotalSize;
            var free = drive.TotalFreeSpace;
            return (total, Math.Max(0, total - free));
        }
        catch
        {
            return (0, 0);
        }
    }

    private static LoadAverage? TryReadLoadAverage()
    {
        const string loadAvgPath = "/proc/loadavg";
        if (!File.Exists(loadAvgPath)) return null;

        try
        {
            var parts = File.ReadAllText(loadAvgPath).Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 3) return null;

            return new LoadAverage(
                double.Parse(parts[0], CultureInfo.InvariantCulture),
                double.Parse(parts[1], CultureInfo.InvariantCulture),
                double.Parse(parts[2], CultureInfo.InvariantCulture));
        }
        catch
        {
            return null;
        }
    }

    private NetworkStats GetLocalNetworkStats()
    {
        var tcpConnections = 0;
        var udpConnections = 0;
        var sentBytes = 0L;
        var receivedBytes = 0L;
        var countersAvailable = false;

        if (OperatingSystem.IsLinux())
        {
            if (LinuxSocketSummaryReader.TryRead(out var socketSummary))
            {
                tcpConnections = socketSummary.TcpCurrentEstablished;
                udpConnections = socketSummary.UdpSocketsInUse;
            }
        }
        else
        {
            try
            {
                var properties = IPGlobalProperties.GetIPGlobalProperties();
                tcpConnections = properties.GetActiveTcpConnections().Length;
                udpConnections = properties.GetActiveUdpListeners().Length;
            }
            catch
            {
                tcpConnections = 0;
                udpConnections = 0;
            }
        }

        try
        {
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (!PublicAddressResolver.ShouldCountNetworkInterface(ni)) continue;

                try
                {
                    var stats = ni.GetIPStatistics();
                    sentBytes += Math.Max(0, stats.BytesSent);
                    receivedBytes += Math.Max(0, stats.BytesReceived);
                    countersAvailable = true;
                }
                catch
                {
                }
            }
        }
        catch
        {
            countersAvailable = false;
        }

        var sampledAt = DateTimeOffset.UtcNow;
        double? uplinkBytesPerSecond = null;
        double? downlinkBytesPerSecond = null;

        if (countersAvailable)
        {
            if (_lastNetworkTrafficSample is { } previous)
            {
                var seconds = (sampledAt - previous.SampledAt).TotalSeconds;
                var countersMonotonic = sentBytes >= previous.SentBytes
                                        && receivedBytes >= previous.ReceivedBytes;

                if (seconds > 0 && countersMonotonic)
                {
                    uplinkBytesPerSecond = (sentBytes - previous.SentBytes) / seconds;
                    downlinkBytesPerSecond = (receivedBytes - previous.ReceivedBytes) / seconds;
                }
                else if (!countersMonotonic)
                {
                    logger.LogInformation(
                        "Network traffic counters reset detected: sent {PrevSent}->{CurSent}, received {PrevReceived}->{CurReceived}",
                        previous.SentBytes,
                        sentBytes,
                        previous.ReceivedBytes,
                        receivedBytes);
                }
            }

            _lastNetworkTrafficSample = new NetworkTrafficSample(sentBytes, receivedBytes, sampledAt);
        }

        return new NetworkStats(
            tcpConnections,
            udpConnections,
            sentBytes,
            receivedBytes,
            countersAvailable,
            countersAvailable ? sampledAt : null,
            uplinkBytesPerSecond,
            downlinkBytesPerSecond);
    }

    private sealed record LoadAverage(double OneMinute, double FiveMinutes, double FifteenMinutes);

    private sealed record NetworkStats(
        int TcpConnectionCount,
        int UdpConnectionCount,
        long SentBytes,
        long ReceivedBytes,
        bool TrafficStatsAvailable,
        DateTimeOffset? SampledAt,
        double? UplinkBytesPerSecond,
        double? DownlinkBytesPerSecond);

    private readonly record struct CpuTimes(long Total, long Idle);

    private readonly record struct NetworkTrafficSample(long SentBytes, long ReceivedBytes, DateTimeOffset SampledAt);

    private sealed record HostResources(
        double? CpuUsagePercent,
        long MemoryTotalBytes,
        long MemoryUsedBytes,
        long SwapTotalBytes,
        long SwapUsedBytes,
        long StorageTotalBytes,
        long StorageUsedBytes);
}
