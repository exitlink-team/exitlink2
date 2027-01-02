using System.IO.Compression;
using System.Text;
using ExitLink.Domain.ValueObjects;

namespace ExitLink.Application.IpPool;

/// <summary>按原始地址返回查到的国家码，不解析域名。</summary>
public interface IOnlineCountryLookup
{
    Task<IReadOnlyDictionary<string, string>> LookupAsync(IEnumerable<string> hosts, CancellationToken ct);
}

/// <summary>未配置在线查询或查询无结果时使用的离线国家库。</summary>
public static class IpCountryLookup
{
    // 小内存主机通常只用 IPv4，不为首次 IPv4 查询常驻约 9 MiB 的 IPv6 表。
    private static readonly Lazy<byte[]> Ipv4 = new(() => Load(false));
    private static readonly Lazy<byte[]> Ipv6 = new(() => Load(true));

    private static byte[] Load(bool ipv6)
    {
        using var resource = typeof(IpCountryLookup).Assembly.GetManifestResourceStream("ExitLink.ServerCountry.gz")!;
        using var gzip = new GZipStream(resource, CompressionMode.Decompress);
        using var reader = new BinaryReader(gzip);
        var length = reader.ReadInt32();
        if (ipv6)
        {
            // 压缩包按 IPv4、IPv6 顺序存储。流式跳过前一张表，不分配第二份。
            Span<byte> skip = stackalloc byte[4096];
            for (var left = length; left > 0; left -= skip.Length)
                gzip.ReadExactly(skip[..Math.Min(left, skip.Length)]);
            length = reader.ReadInt32();
        }
        var bytes = new byte[length];
        gzip.ReadExactly(bytes);
        return bytes;
    }

    public static string? Find(string? host)
    {
        if (!IpAddressLiteral.TryParse(host?.Trim('[', ']'), out var ip)) return null;
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        Span<byte> address = stackalloc byte[16];
        ip.TryWriteBytes(address, out var width);
        address = address[..width];

        // 每条记录为网络字节序的起始 IP、结束 IP（含）和两个 ASCII 国家码字节。
        ReadOnlySpan<byte> table = width == 4 ? Ipv4.Value : Ipv6.Value;
        var stride = width * 2 + 2;
        int left = 0, right = table.Length / stride - 1;
        while (left <= right)
        {
            int mid = (left + right) / 2;
            var row = table.Slice(mid * stride, stride);
            if (address.SequenceCompareTo(row[..width]) < 0) right = mid - 1;
            else if (address.SequenceCompareTo(row.Slice(width, width)) > 0) left = mid + 1;
            else return Encoding.ASCII.GetString(row[^2..]);
        }
        return null;
    }
}
