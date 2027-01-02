using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using ExitLink.Domain.ValueObjects;

namespace ExitLink.Web.TrafficControl;

/// <summary>Runs only in the separate network unit, not in the Web/Xray processes.</summary>
internal sealed class TcWorker(LinuxTools tools, string table) : IDisposable
{
    private readonly Dictionary<IPAddress, Pair> _active = new();
    private readonly HashSet<string> _interfaces = new();
    private readonly HashSet<IPAddress> _retryLater = new();
    private readonly string _prefix = "eltc" + Guid.NewGuid().ToString("N")[..7];
    private int _reported = -1;
    private DateTime _nextRouteCheck;

    internal static int Run(string[] args)
    {
        if (!OperatingSystem.IsLinux() || args is not ["--tc-worker", var id, var path] ||
            !Regex.IsMatch(id, "\\A[0-9a-f]{32}\\z")) return 2;
        using var stop = new ManualResetEventSlim();
        using var term = PosixSignalRegistration.Create(PosixSignal.SIGTERM, ctx => { ctx.Cancel = true; stop.Set(); });
        using var interrupt = PosixSignalRegistration.Create(PosixSignal.SIGINT, ctx => { ctx.Cancel = true; stop.Set(); });
        try
        {
            using var worker = new TcWorker(new LinuxTools(), "exitlink_qos_" + id);
            while (!stop.IsSet)
            {
                try
                {
                    var desired = File.Exists(path) ? ReadTargets(path) : [];
                    worker.Sync(desired, stop);
                }
                catch (Exception ex)
                {
                    Console.Error.WriteLine($"TC sync failed ({ex.GetType().Name}); retaining nftables fallback.");
                    worker.Reset();
                    if (stop.Wait(TimeSpan.FromSeconds(20))) break;
                }
                stop.Wait(TimeSpan.FromSeconds(3));
            }
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"TC unavailable ({ex.GetType().Name}); nftables fallback only.");
            return 1;
        }
    }

    internal static HashSet<IPAddress> ReadTargets(string path)
    {
        using var stream = File.OpenRead(path);
        if (!stream.CanSeek || stream.Length > 16384) throw new InvalidDataException();
        using var reader = new StreamReader(stream);
        var desired = new HashSet<IPAddress>();
        while (reader.ReadLine() is { } line && desired.Count < TcTargets.MaxAddresses)
        {
            if (!line.Contains('%') && IpAddressLiteral.TryParse(line, out var ip) && !IPAddress.IsLoopback(ip)
                && !ip.IsIPv6Multicast && !ip.IsIPv6LinkLocal && !ip.Equals(IPAddress.Any) && !ip.Equals(IPAddress.IPv6Any))
                desired.Add(ip);
        }
        return desired;
    }

    private string? Route(IPAddress ip)
    {
        var route = tools.Routes(ip.ToString())[0];
        if (!route.TryGetProperty("dev", out var device)) return null;
        var name = device.GetString();
        return name is not null and not "lo" && Regex.IsMatch(name, @"\A[a-zA-Z0-9][a-zA-Z0-9_.-]{0,14}\z") ? name : null;
    }

    private void Sync(HashSet<IPAddress> desired, ManualResetEventSlim stop)
    {
        var refreshRoutes = DateTime.UtcNow >= _nextRouteCheck;
        if (refreshRoutes)
        {
            _nextRouteCheck = DateTime.UtcNow.AddMinutes(1);
            _retryLater.Clear();
        }
        _retryLater.RemoveWhere(ip => !desired.Contains(ip));
        var stale = _active.Values.Where(p => !desired.Contains(p.Ip) || refreshRoutes && !SameRoute(p)).ToArray();
        if (stale.Length > 0)
        {
            // Re-enable the original meters before detaching either redirect.
            Lease(_active.Values.Except(stale));
            foreach (var pair in stale)
            {
                _active.Remove(pair.Ip);
                pair.Dispose();
            }
            ReleaseUnused();
        }

        // Bound the setup work after large imports. Waiting IPs still use nftables.
        foreach (var ip in desired.Where(ip => !_active.ContainsKey(ip) && !_retryLater.Contains(ip)).Take(16))
        {
            if (stop.IsSet) return;
            try
            {
                var dev = Route(ip);
                if (dev == null)
                {
                    _retryLater.Add(ip);
                    continue;
                }
                if (!_interfaces.Contains(dev))
                {
                    // 'add' is exclusive. Never replace an existing clsact, ingress or root qdisc.
                    tools.Tc("qdisc", "add", "dev", dev, "clsact");
                    _interfaces.Add(dev);
                }
                var slot = Enumerable.Range(0, TcTargets.MaxAddresses).First(n => !_active.Values.Any(p => p.Slot == n));
                var pair = new Pair(tools, ip, dev, slot, _prefix);
                pair.Install();
                _active.Add(ip, pair);
            }
            catch (Exception ex)
            {
                // Do not let one unreachable host or unsupported interface starve the other IPs.
                if (_retryLater.Count == 0)
                    Console.Error.WriteLine($"TC queue unavailable ({ex.GetType().Name}); using per-IP nftables fallback.");
                _retryLater.Add(ip);
            }
        }
        ReleaseUnused();
        if (_active.Count != 0)
        {
            Verify();
            Lease(_active.Values);
        }
        if (_reported != _active.Count)
        {
            _reported = _active.Count;
            Console.WriteLine($"TC: {_reported} IP(s), 5 Mbps up and down independently.");
        }
    }

    private bool SameRoute(Pair pair)
    {
        try { return Route(pair.Ip) == pair.Dev; }
        catch (InvalidOperationException) { return false; }
    }

    private void Verify()
    {
        var cake = tools.Queues().EnumerateArray().Where(q => q.GetProperty("kind").GetString() == "cake")
            .Select(q => q.GetProperty("dev").GetString()).ToHashSet();
        foreach (var group in _active.Values.GroupBy(p => p.Dev))
        {
            var outgoing = tools.Tc("filter", "show", "dev", group.Key, "egress");
            var incoming = tools.Tc("filter", "show", "dev", group.Key, "ingress");
            if (group.Any(p => !cake.Contains(p.Upload) || !cake.Contains(p.Download) ||
                    !outgoing.Contains(p.Upload, StringComparison.Ordinal) || !incoming.Contains(p.Download, StringComparison.Ordinal)))
                throw new InvalidOperationException("Missing TC queue or redirect");
        }
    }

    private void Lease(IEnumerable<Pair> pairs)
    {
        // nft commits both families together. The exemptions expire if the worker goes away.
        var batch = new StringBuilder($"flush set inet {table} tc4\nflush set inet {table} tc6\n");
        foreach (var group in pairs.GroupBy(p => p.V6 ? "tc6" : "tc4"))
        {
            var keys = group.Select(p => $"\"{p.Dev}\" . {p.Ip}");
            batch.AppendLine($"add element inet {table} {group.Key} {{ {string.Join(", ", keys)} }}");
        }
        tools.Nft(batch.ToString());
    }

    private void ReleaseUnused()
    {
        foreach (var dev in _interfaces.Where(d => !_active.Values.Any(q => q.Dev == d)).ToArray())
        {
            _interfaces.Remove(dev);
            Cleanup(() =>
            {
                if (string.IsNullOrWhiteSpace(tools.Tc("filter", "show", "dev", dev, "egress")) &&
                    string.IsNullOrWhiteSpace(tools.Tc("filter", "show", "dev", dev, "ingress")))
                    tools.Tc("qdisc", "del", "dev", dev, "clsact");
            });
        }
    }

    private static void Cleanup(Action undo)
    {
        try { undo(); }
        catch (Exception ex) { Console.Error.WriteLine($"TC cleanup warning ({ex.GetType().Name})"); }
    }

    private void Reset()
    {
        if (_active.Count != 0) Cleanup(() => Lease([]));
        foreach (var pair in _active.Values) pair.Dispose();
        _active.Clear();
        ReleaseUnused();
    }

    public void Dispose() => Reset();

    private sealed class Pair(LinuxTools tools, IPAddress ip, string dev, int slot, string prefix) : IDisposable
    {
        private readonly Stack<Action> _undo = new();
        public IPAddress Ip { get; } = ip;
        public string Dev { get; } = dev;
        public int Slot { get; } = slot;
        public bool V6 => Ip.AddressFamily == AddressFamily.InterNetworkV6;
        public string Upload { get; } = $"{prefix}u{slot:x2}";
        public string Download { get; } = $"{prefix}d{slot:x2}";

        private void Queue(string name)
        {
            tools.Ip("link", "add", "name", name, "type", "ifb");
            _undo.Push(() => tools.Ip("link", "delete", "dev", name));
            tools.Tc("qdisc", "add", "dev", name, "root", "cake", "bandwidth", "5mbit", "besteffort", "flows",
                "split-gso", "memlimit", "512kb");
            tools.Ip("link", "set", "dev", name, "up");
        }

        private void Filter(string direction, string chain, string pref, params string[] options)
        {
            string[] scope = ["dev", Dev, direction, "chain", chain, "protocol", V6 ? "ipv6" : "ip", "pref", pref];
            tools.Tc(["filter", "add", .. scope, .. options]);
            _undo.Push(() => tools.Tc(["filter", "del", .. scope]));
        }

        public void Install()
        {
            try
            {
                Queue(Upload);
                Queue(Download);
                var chain = (4100 + Slot).ToString(System.Globalization.CultureInfo.InvariantCulture);
                var address = Ip + (V6 ? "/128" : "/32");
                Filter("egress", "0", chain, "u32", "match", "mark", "0x01000000", "0xffffffff", "match",
                    V6 ? "ip6" : "ip", "dst", address, "action", "mirred", "egress", "redirect", "dev", Upload);
                // Device ingress precedes normal conntrack. Look up only this source, then require
                // the reply direction and the mark applied to ExitLink's original connection.
                Filter("ingress", chain, "1", "flower", "skip_hw", "ct_state", "+trk+rpl", "ct_mark", "0x454c0100",
                    "action", "mirred", "egress", "redirect", "dev", Download);
                Filter("ingress", "0", chain, "flower", "skip_hw", "src_ip", address, "action", "ct", "zone", "0",
                    "pipe", "action", "goto", "chain", chain);
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        public void Dispose()
        {
            while (_undo.TryPop(out var undo)) Cleanup(undo);
        }
    }
}
