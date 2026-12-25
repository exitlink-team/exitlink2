using System.Net;
using System.Net.NetworkInformation;
using ExitLink.Application.Abstractions;

namespace ExitLink.Infrastructure.Xray;

public sealed class PublicAddressResolver : IPublicAddressResolver
{
    private static readonly HttpClient PublicIpClient = new() { Timeout = TimeSpan.FromSeconds(3) };
    private static readonly Uri[] PublicIpv4Services =
    [
        new("https://api4.ipify.org"),
        new("https://ipv4.icanhazip.com"),
    ];
    private static readonly Uri[] PublicIpv6Services =
    [
        new("https://api6.ipify.org"),
        new("https://ipv6.icanhazip.com"),
    ];

    private readonly SemaphoreSlim _publicIpLock = new(1, 1);
    private IReadOnlyList<string> _publicIpAddresses = [];
    private DateTimeOffset _publicIpNextRefresh = DateTimeOffset.MinValue;

    public async Task<IReadOnlyList<string>> GetIpAddressesAsync(CancellationToken ct)
    {
        var publicAddresses = await GetPublicIpAddressesAsync(ct);
        return publicAddresses.Count > 0 ? publicAddresses : GetLocalIpAddresses();
    }

    private static IReadOnlyList<string> GetLocalIpAddresses()
    {
        var ipAddresses = new List<string>();
        try
        {
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (!ShouldCountNetworkInterface(ni)) continue;

                try
                {
                    foreach (var ua in ni.GetIPProperties().UnicastAddresses)
                    {
                        var address = ua.Address;
                        if (!IsPublicIpAddress(address)) continue;

                        ipAddresses.Add(address.ToString());
                    }
                }
                catch
                {
                }
            }
        }
        catch
        {
            ipAddresses.Clear();
        }

        return ipAddresses.Distinct().ToList();
    }

    internal static bool ShouldCountNetworkInterface(NetworkInterface ni)
    {
        if (ni.OperationalStatus != OperationalStatus.Up) return false;
        if (ni.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) return false;

        var name = ni.Name.ToLowerInvariant();
        if (IsVirtualInterfaceName(name)) return false;

        var description = ni.Description.ToLowerInvariant();
        return !IsVirtualInterfaceName(description);
    }

    private static bool IsVirtualInterfaceName(string name)
    {
        if (name is "lo" or "lo0") return true;

        string[] virtualPrefixes =
        [
            "loopback",
            "docker",
            "br-",
            "veth",
            "virbr",
            "tun",
            "tap",
            "wg",
            "tailscale",
            "zt",
            "vethernet",
            "vmware",
            "virtualbox"
        ];
        return virtualPrefixes.Any(prefix => name.StartsWith(prefix, StringComparison.Ordinal));
    }

    private async Task<IReadOnlyList<string>> GetPublicIpAddressesAsync(CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        if (now < _publicIpNextRefresh) return _publicIpAddresses;

        await _publicIpLock.WaitAsync(ct);
        try
        {
            now = DateTimeOffset.UtcNow;
            if (now < _publicIpNextRefresh) return _publicIpAddresses;

            var results = await Task.WhenAll(TryGetPublicIpAsync(PublicIpv4Services, ct),
                TryGetPublicIpAsync(PublicIpv6Services, ct));
            var addresses = results.OfType<string>().Distinct().ToArray();

            if (addresses.Length > 0)
            {
                _publicIpAddresses = addresses;
                _publicIpNextRefresh = now.AddMinutes(10);
            }
            else
            {
                _publicIpNextRefresh = now.AddMinutes(1);
            }

            return _publicIpAddresses;
        }
        finally
        {
            _publicIpLock.Release();
        }
    }

    private static async Task<string?> TryGetPublicIpAsync(IReadOnlyList<Uri> services, CancellationToken ct)
    {
        foreach (var service in services)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                using var response = await PublicIpClient.GetAsync(service, ct);
                if (response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.UnavailableForLegalReasons) continue;
                if (!response.IsSuccessStatusCode) continue;

                var text = await response.Content.ReadAsStringAsync(ct);
                var ipText = text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
                    .FirstOrDefault()
                    ?.Trim();
                if (ipText is null) continue;
                if (!IPAddress.TryParse(ipText, out var ip)) continue;
                if (!IsPublicIpAddress(ip)) continue;

                return ip.ToString();
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or IOException) { }
        }

        return null;
    }

    private static bool IsPublicIpAddress(IPAddress address)
    {
        if (IPAddress.IsLoopback(address)) return false;
        if (address.Equals(IPAddress.Any) || address.Equals(IPAddress.IPv6Any)) return false;
        if (address.Equals(IPAddress.Broadcast)) return false;
        if (address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6 && address.IsIPv4MappedToIPv6)
            address = address.MapToIPv4();

        if (address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
            return IsPublicIpv4(address.GetAddressBytes());

        if (address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6)
            return IsPublicIpv6(address.GetAddressBytes());

        return false;
    }

    private static bool IsPublicIpv4(byte[] bytes)
    {
        var first = bytes[0];
        var second = bytes[1];

        if (first == 0 || first == 10 || first == 127) return false;
        if (first == 100 && second is >= 64 and <= 127) return false;
        if (first == 169 && second == 254) return false;
        if (first == 172 && second is >= 16 and <= 31) return false;
        if (first == 192 && second == 168) return false;
        if (first == 198 && second is 18 or 19) return false;
        if (first >= 224) return false;

        return true;
    }

    private static bool IsPublicIpv6(byte[] bytes)
    {
        if (bytes.All(b => b == 0)) return false;
        if (bytes.Take(15).All(b => b == 0) && bytes[15] == 1) return false;
        if ((bytes[0] & 0xfe) == 0xfc) return false;
        if (bytes[0] == 0xfe && (bytes[1] & 0xc0) == 0x80) return false;
        if (bytes[0] == 0xff) return false;

        return true;
    }
}
