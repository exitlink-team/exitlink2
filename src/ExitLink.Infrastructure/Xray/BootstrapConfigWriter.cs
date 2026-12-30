using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using ExitLink.Application.Common;
using ExitLink.Application.Data;
using ExitLink.Application.Settings;
using ExitLink.Domain.Entities;
using ExitLink.Domain.Enums;
using ExitLink.Domain.ValueObjects;

namespace ExitLink.Infrastructure.Xray;

/// <summary>
/// 从 DB 中的网关模板与业务状态生成 Xray 启动快照配置。
/// </summary>
public sealed class BootstrapConfigWriter(
    IDbContextFactory<AppDbContext> dbFactory,
    IOptions<XrayOptions> opts,
    IHostEnvironment env,
    OutboundMark outboundMark,
    ILogger<BootstrapConfigWriter> log)
{
    private readonly XrayOptions _opts = opts.Value;
    private readonly SemaphoreSlim _writeLock = new(1, 1);

    public async Task<string> RegenerateAsync(CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        return await RegenerateAsync(db, ct);
    }

    // 首次初始化要从同一事务读取尚未提交的管理员配置和节点。
    public async Task<string> RegenerateAsync(AppDbContext db, CancellationToken ct)
    {
        await _writeLock.WaitAsync(ct);
        try
        {
            return await RegenerateCoreAsync(db, RuntimePath, ct);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    internal string RuntimePath => XrayPathResolver.ResolveRelative(_opts.RuntimeConfigPath, env);

    // 在独立路径构建候选快照；下发线程不能在切换期间覆盖它或当前运行快照。
    internal async Task WithCandidateAsync(AppDbContext db, Func<string, Task> apply, CancellationToken ct)
    {
        var candidate = RuntimePath + "." + Guid.NewGuid().ToString("N") + ".json";
        await _writeLock.WaitAsync(ct);
        try
        {
            await RegenerateCoreAsync(db, candidate, ct);
            await apply(candidate);
        }
        finally
        {
            _writeLock.Release();
            File.Delete(candidate);
        }
    }

    private async Task<string> RegenerateCoreAsync(AppDbContext db, string runtimePath, CancellationToken ct)
    {
        var includeRuntimeState = _opts.StartupConfigMode == XrayStartupConfigMode.FullSnapshot;

        List<IpEntry> activeEntries = [];
        var gateway = await db.GatewayConfigs.AsNoTracking().OrderBy(g => g.Id).FirstAsync(ct);
        var enabledProtocols = await db.Protocols.AsNoTracking().Where(p => p.Enabled).ToListAsync(ct);
        if (includeRuntimeState)
        {
            activeEntries = await db.IpEntries.AsNoTracking()
                .Include(e => e.Protocols).ThenInclude(p => p.Protocol)
                .Where(e => e.Status == EntryStatus.Enabled)
                .ToListAsync(ct);
        }

        var root = JsonNode.Parse(string.IsNullOrWhiteSpace(gateway.BootstrapTemplate) ? "{}" : gateway.BootstrapTemplate)
            ?? throw new InvalidOperationException("Failed to parse bootstrap template JSON from GatewayConfig");

        ConfigureStats(root);
        ConfigureLogging(root.AsObject(), gateway, Path.GetDirectoryName(runtimePath)!);

        var inbounds = root["inbounds"] as JsonArray
            ?? throw new InvalidOperationException("template has no inbounds[]");

        // 管理接口只允许本机访问；使用与 Portal 相同的端口，避免读到模板中的过期值。
        if (inbounds.OfType<JsonObject>().FirstOrDefault(i => i["tag"]?.ToString() == "api") is { } api)
        {
            api["listen"] = "127.0.0.1";
            api["port"] = new Uri(_opts.GrpcEndpoint).Port;
        }
        if (root["api"] is JsonObject management) management.Remove("listen");
        FilterClientInbounds(inbounds, enabledProtocols);
        EnsureInboundSniffing(inbounds);
        InjectRealitySettings(inbounds, gateway);
        InjectProxyTlsCertificates(inbounds, enabledProtocols, gateway, Path.GetDirectoryName(runtimePath)!);
        ApplySinglePort(inbounds, enabledProtocols, gateway, Path.GetDirectoryName(runtimePath)!);
        ResetInboundUsers(inbounds);
        if (includeRuntimeState)
            PopulateInboundUsers(inbounds, activeEntries, gateway);
        PopulateAccountInboundAccounts(inbounds, includeRuntimeState ? activeEntries : [], enabledProtocols);

        var outbounds = EnsureOutbounds(root);
        if (includeRuntimeState)
            PopulateOutbounds(outbounds, activeEntries, await LoadCustomerRatesAsync(db, ct));

        var rules = EnsureRoutingRules(root);
        if (includeRuntimeState)
            PopulateRoutingRules(rules, activeEntries);

        Directory.CreateDirectory(Path.GetDirectoryName(runtimePath)!);
        // 快照含私钥和账号，临时文件也不能对其他系统用户可读。
        var tmp = runtimePath + "." + Path.GetRandomFileName();
        try
        {
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
            if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            await using (var stream = new FileStream(tmp, options))
                await JsonSerializer.SerializeAsync(stream, root, new JsonSerializerOptions { WriteIndented = _opts.IndentRuntimeConfigJson }, ct);
            File.Move(tmp, runtimePath, overwrite: true);
        }
        finally
        {
            File.Delete(tmp);
        }

        log.LogInformation("Xray startup config regenerated: {Path} (Mode={Mode}, Entries={Entries})",
            runtimePath, _opts.StartupConfigMode, activeEntries.Count);
        return runtimePath;
    }

    // Xray 启动和重启期间端口可能暂时空闲。按生成快照的同一规则排除未启用的入站。
    public async Task<bool> ReservesInboundPortAsync(int port, CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        return await ReservesInboundPortAsync(db, port, ct);
    }

    internal static async Task<bool> ReservesInboundPortAsync(AppDbContext db, int port, CancellationToken ct)
    {
        var template = await db.GatewayConfigs.OrderBy(g => g.Id).Select(g => g.BootstrapTemplate).FirstOrDefaultAsync(ct);
        if (template is null) return false; // 首次设置前暂无入站
        if (JsonNode.Parse(template)?["inbounds"] is not JsonArray inbounds) return true;
        var enabled = await db.Protocols.AsNoTracking().Where(p => p.Enabled).ToListAsync(ct);
        FilterClientInbounds(inbounds, enabled);
        return TemplateProtocolPorts.ContainsPort(inbounds, port);
    }

    // 只改运行时副本，保留模板中的端口和配置，重新启用协议即可恢复。
    private static void FilterClientInbounds(JsonArray inbounds, IReadOnlyList<Protocol> enabled)
    {
        var clients = inbounds.OfType<JsonObject>()
            .Where(n => IsClientInboundProtocol(n["protocol"]?.GetValue<string>())).ToList();
        foreach (var protocol in enabled)
        {
            // HTTP 与 HTTPS 共用 xray 的 http 入站实现，只能靠 tag 区分。
            var inboundName = InboundProtocolNames.For(protocol.Code)
                ?? throw new InvalidOperationException($"未知入站协议：{protocol.Code}");
            var matches = clients.Where(n => string.Equals(n["protocol"]?.GetValue<string>(),
                inboundName, StringComparison.OrdinalIgnoreCase)).ToList();
            var primary = matches.FirstOrDefault(n => n["tag"]?.GetValue<string>() == protocol.InboundTag)
                ?? matches.FirstOrDefault(n => n["tag"]?.GetValue<string>() == $"inbound-{protocol.Code.ToString().ToLowerInvariant()}")
                ?? throw new InvalidOperationException($"模板缺少入站：{protocol.InboundTag}");
            primary["tag"] = protocol.InboundTag;
            clients.Remove(primary);
        }
        foreach (var unused in clients) inbounds.Remove(unused);
    }

    private static void EnsureInboundSniffing(JsonArray inbounds)
    {
        foreach (var inbound in inbounds.OfType<JsonObject>())
        {
            var protocol = inbound["protocol"]?.GetValue<string?>();
            if (!IsClientInboundProtocol(protocol)) continue;

            var sniffQuic = string.Equals(protocol, "vless", StringComparison.OrdinalIgnoreCase);
            inbound["sniffing"] = new JsonObject
            {
                ["enabled"] = true,
                ["destOverride"] = sniffQuic
                    ? new JsonArray("http", "tls", "quic")
                    : new JsonArray("http", "tls"),
                ["metadataOnly"] = false,
                ["routeOnly"] = false
            };
        }
    }

    private static bool IsClientInboundProtocol(string? protocol)
        => string.Equals(protocol, "vless", StringComparison.OrdinalIgnoreCase) ||
           string.Equals(protocol, "vmess", StringComparison.OrdinalIgnoreCase) ||
           string.Equals(protocol, "socks", StringComparison.OrdinalIgnoreCase) ||
           string.Equals(protocol, "http", StringComparison.OrdinalIgnoreCase);

    private static void PopulateAccountInboundAccounts(
        JsonArray inbounds,
        IReadOnlyCollection<IpEntry> activeEntries,
        IReadOnlyList<Protocol> enabledProtocols)
    {
        foreach (var protocol in enabledProtocols.Where(p => InboundProtocolNames.IsAccountProtocol(p.Code)))
        {
            var inbound = inbounds.OfType<JsonObject>().FirstOrDefault(n =>
                string.Equals(n["tag"]?.GetValue<string?>(), protocol.InboundTag, StringComparison.Ordinal));
            if (inbound is null) continue;

            var settings = inbound["settings"] as JsonObject
                ?? throw new InvalidOperationException($"{protocol.InboundTag} has no settings");

            var accounts = XrayInboundUsers.Accounts(
                activeEntries.Where(e => EnabledProtocols(e).Any(p => p.Protocol!.Code == protocol.Code))).ToList();

            // 空的账号表在 xray 里等于"不校验"，会让入站变成开放代理；没有节点时塞一条无法使用的凭据占位。
            if (accounts.Count == 0)
                accounts.Add(("exitlink-disabled", Guid.NewGuid().ToString("N")));

            if (protocol.Code == ProtocolCode.Socks)
            {
                var users = new JsonArray();
                foreach (var (user, pass) in accounts)
                    users.Add(new JsonObject { ["user"] = user, ["pass"] = pass });
                settings["auth"] = "password";
                settings["udp"] ??= true;
                settings.Remove("accounts");
                settings["users"] = users;
            }
            else
            {
                var list = new JsonArray();
                foreach (var (user, pass) in accounts)
                    list.Add(new JsonObject { ["user"] = user, ["pass"] = pass });
                settings.Remove("users");
                settings["accounts"] = list;
                settings["allowTransparent"] ??= false;
            }
        }
    }

    // HTTPS 入站沿用模板里的 TLS 传输层，只把证书换成实际文件（自签或用户指定）。
    private static void InjectProxyTlsCertificates(
        JsonArray inbounds,
        IReadOnlyList<Protocol> enabledProtocols,
        GatewayConfig gateway,
        string dataDirectory)
    {
        foreach (var protocol in enabledProtocols.Where(p => p.Code == ProtocolCode.Https))
        {
            var inbound = inbounds.OfType<JsonObject>().FirstOrDefault(n =>
                string.Equals(n["tag"]?.GetValue<string?>(), protocol.InboundTag, StringComparison.Ordinal))
                ?? throw new InvalidOperationException($"模板缺少入站：{protocol.InboundTag}");

            var stream = inbound["streamSettings"] as JsonObject
                ?? throw new InvalidOperationException($"{protocol.InboundTag} has no streamSettings");
            var tls = stream["tlsSettings"] as JsonObject ?? new JsonObject();
            stream["security"] = "tls";
            stream["tlsSettings"] = tls;
            tls["alpn"] ??= new JsonArray("http/1.1");

            var (certFile, keyFile) = ProxyTlsCertificate.Resolve(protocol, dataDirectory, gateway.PublicHost, gateway.ProxyCertDomain);
            var certificates = new JsonArray
            {
                new JsonObject
                {
                    ["certificateFile"] = certFile,
                    ["keyFile"] = keyFile,
                    ["usage"] = "encipherment"
                }
            };
            tls["certificates"] = certificates;
        }
    }

    // 单端口多协议（实验）：VLESS 从 REALITY 换成 TLS(443)，非 VLESS 流量 fallback 到本机 HTTP 代理；
    // 代价是原来 REALITY 的 VLESS 链接要换成 TLS 写法（链接生成已同步），默认关闭。
    private static void ApplySinglePort(
        JsonArray inbounds, IReadOnlyList<Protocol> enabledProtocols, GatewayConfig gateway, string dataDirectory)
    {
        if (!gateway.SinglePortEnabled) return;
        var https = enabledProtocols.FirstOrDefault(p => p.Code == ProtocolCode.Https);
        if (https is null)
        {
            // 没有 HTTPS 入站就拿不到证书，单端口没法终止 TLS，保持原样。
            return;
        }

        var http = enabledProtocols.FirstOrDefault(p => p.Code == ProtocolCode.Http);
        var vless = inbounds.OfType<JsonObject>().FirstOrDefault(n =>
            string.Equals(n["protocol"]?.GetValue<string?>(), "vless", StringComparison.OrdinalIgnoreCase));
        if (vless is null) return;

        var stream = vless["streamSettings"] as JsonObject ?? new JsonObject();
        vless["streamSettings"] = stream;
        stream.Remove("realitySettings");
        stream["security"] = "tls";
        var (certFile, keyFile) = ProxyTlsCertificate.Resolve(https, dataDirectory, gateway.PublicHost, gateway.ProxyCertDomain);
        stream["tlsSettings"] = new JsonObject
        {
            ["alpn"] = new JsonArray("http/1.1"),
            ["certificates"] = new JsonArray
            {
                new JsonObject { ["certificateFile"] = certFile, ["keyFile"] = keyFile, ["usage"] = "encipherment" }
            }
        };

        // fallback 目标必须是明文 HTTP 代理（TLS 已经被 VLESS 入站解掉）；没有 HTTP 入站就不挂 fallback。
        if (http is null) return;
        var settings = vless["settings"] as JsonObject ?? new JsonObject();
        vless["settings"] = settings;
        settings["fallbacks"] = new JsonArray { new JsonObject { ["dest"] = $"127.0.0.1:{http.InboundPort}" } };

        // 内部代理只监听回环，外网只能从 443 进来。
        foreach (var protocol in enabledProtocols.Where(p => p.Code is ProtocolCode.Http or ProtocolCode.Https))
        {
            var inbound = inbounds.OfType<JsonObject>().FirstOrDefault(n =>
                string.Equals(n["tag"]?.GetValue<string?>(), protocol.InboundTag, StringComparison.Ordinal));
            if (inbound is not null) inbound["listen"] = "127.0.0.1";
        }
    }

    private static void InjectRealitySettings(JsonArray inbounds, GatewayConfig gateway)
    {
        var vlessInbounds = inbounds
            .OfType<JsonObject>()
            .Where(n => string.Equals(n["protocol"]?.GetValue<string?>(), "vless", StringComparison.OrdinalIgnoreCase))
            .ToList();
        foreach (var vlessInbound in vlessInbounds)
        {
            var tag = vlessInbound["tag"]?.GetValue<string?>() ?? "<unknown>";
            var realitySettings = vlessInbound["streamSettings"]?["realitySettings"] as JsonObject
                ?? throw new InvalidOperationException($"{tag} has no streamSettings.realitySettings");
            realitySettings["privateKey"] = gateway.RealityPrivateKey;
            // 两个字段同时存在时 Xray 用 target；dest 留给不认识 target 的旧版 Xray。
            // 两个都写后台的同一个值，模板里残留的旧值就不会再生效。
            realitySettings["target"] = gateway.RealityDest;
            realitySettings["dest"] = gateway.RealityDest;
            realitySettings["serverNames"] = BuildJsonArray(gateway.RealityServerNames);
            realitySettings["shortIds"] = BuildJsonArray(gateway.RealityShortIds);
        }
    }

    private static void ResetInboundUsers(JsonArray inbounds)
    {
        foreach (var inbound in inbounds.OfType<JsonObject>().Where(n => IsUserInboundProtocol(n["protocol"]?.GetValue<string?>())))
            EnsureClientsArray(inbound).Clear();
    }

    private static void PopulateInboundUsers(JsonArray inbounds, IReadOnlyCollection<IpEntry> activeEntries, GatewayConfig gateway)
    {
        var clientsByTag = inbounds
            .OfType<JsonObject>()
            .Where(n => IsUserInboundProtocol(n["protocol"]?.GetValue<string?>()))
            .ToDictionary(n => n["tag"]?.GetValue<string?>() ?? string.Empty, n => EnsureClientsArray(n), StringComparer.Ordinal);

        foreach (var clients in clientsByTag.Values)
            clients.Clear();

        foreach (var entry in activeEntries)
        {
            var stdUuid = StandardUuid.Parse(entry.Uuid).ToStandard();
            foreach (var ep in EnabledProtocols(entry).Where(p => p.Protocol!.Code is ProtocolCode.Vless or ProtocolCode.Vmess))
            {
                if (!clientsByTag.TryGetValue(ep.Protocol!.InboundTag, out var clients))
                    throw new InvalidOperationException($"template has no inbound '{ep.Protocol!.InboundTag}' for {ep.Protocol!.Code}");

                clients.Add(BuildInboundClient(ep, stdUuid, gateway));
            }
        }
    }

    private static bool IsUserInboundProtocol(string? protocol)
        => string.Equals(protocol, "vless", StringComparison.OrdinalIgnoreCase) ||
           string.Equals(protocol, "vmess", StringComparison.OrdinalIgnoreCase);

    private static JsonArray EnsureClientsArray(JsonObject inbound)
    {
        var settings = inbound["settings"] as JsonObject;
        if (settings is null)
        {
            settings = new JsonObject();
            inbound["settings"] = settings;
        }

        var clients = new JsonArray();
        settings["clients"] = clients;
        return clients;
    }

    private static JsonObject BuildInboundClient(IpEntryProtocol ep, string stdUuid, GatewayConfig gateway)
    {
        var code = ep.Protocol!.Code;
        if (code == ProtocolCode.Vless)
        {
            var client = new JsonObject
            {
                ["id"] = stdUuid,
                ["email"] = stdUuid
            };
            var flow = NormalizeRealityFlow(gateway.RealityFlow);
            if (!string.IsNullOrWhiteSpace(flow)) client["flow"] = flow;
            return client;
        }

        var settingsJson = ep.Protocol.SettingsJson;
        return new JsonObject
        {
            ["id"] = stdUuid,
            ["email"] = stdUuid,
            ["alterId"] = ResolveVmessAlterId(settingsJson),
            ["security"] = ResolveVmessSecurityName(settingsJson)
        };
    }

    private static JsonArray EnsureOutbounds(JsonNode root)
    {
        var outbounds = root["outbounds"] as JsonArray;
        if (outbounds is null)
        {
            outbounds = new JsonArray();
            root["outbounds"] = outbounds;
        }

        RemoveGeneratedOutbounds(outbounds);
        EnsureOutbound(outbounds, "direct", "freedom");
        EnsureOutbound(outbounds, "block", "blackhole");
        return outbounds;
    }

    private static void RemoveGeneratedOutbounds(JsonArray outbounds)
    {
        foreach (var node in outbounds.ToList())
        {
            var tag = node?["tag"]?.GetValue<string?>();
            if (tag?.StartsWith("out_", StringComparison.Ordinal) == true)
                outbounds.Remove(node);
        }
    }

    private static void EnsureOutbound(JsonArray outbounds, string tag, string protocol)
    {
        if (outbounds.Any(n => string.Equals(n?["tag"]?.GetValue<string?>(), tag, StringComparison.Ordinal)))
            return;

        outbounds.Add(new JsonObject
        {
            ["tag"] = tag,
            ["protocol"] = protocol
        });
    }

    /// <summary>客户级限速：按客户 ID 取 Mbps，出站打标时要按这份算。</summary>
    private static async Task<Dictionary<long, int>> LoadCustomerRatesAsync(AppDbContext db, CancellationToken ct)
    {
        var rows = await db.Customers.AsNoTracking()
            .Where(c => c.RateLimitMbps != null && c.RateLimitMbps > 0)
            .Select(c => new { c.Id, c.RateLimitMbps })
            .ToListAsync(ct);
        return rows.ToDictionary(r => r.Id, r => r.RateLimitMbps!.Value);
    }

    private void PopulateOutbounds(JsonArray outbounds, IReadOnlyCollection<IpEntry> activeEntries,
        IReadOnlyDictionary<long, int>? customerRates = null)
    {
        foreach (var entry in activeEntries)
        {
            var custRate = entry.CustomerId is { } cid && customerRates is not null && customerRates.TryGetValue(cid, out var cr)
                ? cr
                : (int?)null;
            var mark = outboundMark.ForEntry(entry, custRate);
            foreach (var ep in EnabledProtocols(entry))
            {
                var protocolCode = ep.Protocol!.Code;
                var outboundTag = XrayConfigTags.Outbound(entry.Id, protocolCode);
                var outbound = BuildOutbound(entry, outboundTag);
                if (mark != 0)
                    outbound["streamSettings"] = new JsonObject { ["sockopt"] = new JsonObject { ["mark"] = mark } };
                outbounds.Add(outbound);
            }
        }
    }

    private static JsonObject BuildOutbound(IpEntry entry, string tag)
    {
        if (entry.OutboundMode == OutboundMode.LocalDirect)
        {
            return new JsonObject
            {
                ["tag"] = tag,
                ["protocol"] = "freedom"
            };
        }

        return BuildSocksOutbound(tag, entry.Address, entry.Port, entry.SocksUser, entry.SocksPass);
    }

    private static JsonObject BuildSocksOutbound(string tag, string host, int port, string user, string pass)
        => new()
        {
            ["tag"] = tag,
            ["protocol"] = "socks",
            ["settings"] = new JsonObject
            {
                ["servers"] = new JsonArray
                {
                    new JsonObject
                    {
                        ["address"] = host,
                        ["port"] = port,
                        ["users"] = new JsonArray
                        {
                            new JsonObject
                            {
                                ["user"] = user,
                                ["pass"] = pass
                            }
                        }
                    }
                }
            }
        };

    private static JsonArray EnsureRoutingRules(JsonNode root)
    {
        var routing = root["routing"] as JsonObject;
        if (routing is null)
        {
            routing = new JsonObject();
            root["routing"] = routing;
        }

        var rules = routing["rules"] as JsonArray;
        if (rules is null)
        {
            rules = new JsonArray();
            routing["rules"] = rules;
        }

        foreach (var node in rules.ToList())
        {
            if (IsGeneratedRule(node)) rules.Remove(node);
        }

        EnsureApiRoutingRuleFirst(rules);
        return rules;
    }

    private static void EnsureApiRoutingRuleFirst(JsonArray rules)
    {
        foreach (var node in rules.ToList())
        {
            if (IsApiRoutingRule(node))
                rules.Remove(node);
        }

        rules.Insert(0, new JsonObject
        {
            ["type"] = "field",
            ["inboundTag"] = new JsonArray("api"),
            ["outboundTag"] = "api"
        });
    }

    private static bool IsApiRoutingRule(JsonNode? node)
        => string.Equals(node?["outboundTag"]?.GetValue<string?>(), "api", StringComparison.Ordinal)
           && ContainsStringValue(node?["inboundTag"], "api");

    private static bool ContainsStringValue(JsonNode? node, string value)
    {
        if (node is JsonArray array)
        {
            return array.Any(item => string.Equals(item?.GetValue<string?>(), value, StringComparison.Ordinal));
        }

        return string.Equals(node?.GetValue<string?>(), value, StringComparison.Ordinal);
    }

    private static bool IsGeneratedRule(JsonNode? node)
    {
        var ruleTag = node?["ruleTag"]?.GetValue<string?>();
        if (ruleTag?.StartsWith("rule_", StringComparison.Ordinal) == true) return true;

        var outboundTag = node?["outboundTag"]?.GetValue<string?>();
        return outboundTag?.StartsWith("out_", StringComparison.Ordinal) == true;
    }

    internal static void PopulateRoutingRules(JsonArray rules, IReadOnlyCollection<IpEntry> activeEntries)
    {
        foreach (var entry in activeEntries)
        {
            var stdUuid = StandardUuid.Parse(entry.Uuid).ToStandard();
            foreach (var ep in EnabledProtocols(entry))
            {
                var code = ep.Protocol!.Code;
                rules.Add(new JsonObject
                {
                    ["type"] = "field",
                    ["ruleTag"] = XrayConfigTags.Rule(entry.Id, code),
                    ["inboundTag"] = new JsonArray(ep.Protocol!.InboundTag),
                    ["user"] = new JsonArray(XrayInboundUsers.RoutingUser(code, entry, stdUuid)),
                    ["outboundTag"] = XrayConfigTags.Outbound(entry.Id, code)
                });
            }
        }
    }


    private static IEnumerable<IpEntryProtocol> EnabledProtocols(IpEntry entry)
        => entry.Protocols
            .Where(p => p.Protocol is { Enabled: true });

    private static bool HasEnabledSocksProtocol(IpEntry entry)
        => EnabledProtocols(entry).Any(p => InboundProtocolNames.IsAccountProtocol(p.Protocol!.Code));

    private static string NormalizeRealityFlow(string? flow)
        => string.IsNullOrWhiteSpace(flow) ? "xtls-rprx-vision" : flow.Trim();

    private static int ResolveVmessAlterId(string? settingsJson)
    {
        var raw = ReadSettingsString(settingsJson, "alterId") ?? ReadSettingsString(settingsJson, "aid");
        return int.TryParse(raw, out var value) && value >= 0 ? value : 0;
    }

    private static string ResolveVmessSecurityName(string? settingsJson)
    {
        var security = ReadSettingsString(settingsJson, "scy") ?? ReadSettingsString(settingsJson, "security");
        return string.IsNullOrWhiteSpace(security) ? "auto" : security.Trim();
    }

    private static string? ReadSettingsString(string? json, string key)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty(key, out var el) && el.ValueKind == JsonValueKind.String)
                return el.GetString();
            if (doc.RootElement.TryGetProperty(key, out el) && el.ValueKind == JsonValueKind.Number)
                return el.GetRawText();
        }
        catch (JsonException) { }
        return null;
    }

    private static JsonArray BuildJsonArray(string csv)
    {
        var result = new JsonArray();
        foreach (var value in csv.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            result.Add(value);
        return result;
    }

    /// <summary>
    /// 把代理日志配置写进 Xray：开启时给 access / error 指定文件路径，loglevel 用 info（或 debug）；
    /// 关闭时回到 warning 且不写 access 文件。改级别需要 Xray 重启才生效。
    /// </summary>
    private static void ConfigureLogging(JsonObject root, GatewayConfig gateway, string dir)
    {
        var log = root["log"] as JsonObject ?? new JsonObject();
        if (gateway.ProxyLogEnabled)
        {
            log["loglevel"] = string.Equals(gateway.ProxyLogLevel, "debug", StringComparison.OrdinalIgnoreCase) ? "debug" : "info";
            log["access"] = Path.Combine(dir, "xray-access.log");
            log["error"] = Path.Combine(dir, "xray-error.log");
            log["dnsLog"] = false;
        }
        else
        {
            log["loglevel"] = "warning";
            log.Remove("access");
            log.Remove("error");
        }
        root["log"] = log;
    }

    private static void ConfigureStats(JsonNode root)
    {
        var policy = root["policy"] as JsonObject;
        if (policy is null)
        {
            policy = new JsonObject();
            root["policy"] = policy;
        }

        var levels = policy["levels"] as JsonObject;
        if (levels is null)
        {
            levels = new JsonObject();
            policy["levels"] = levels;
        }

        var level0 = levels["0"] as JsonObject;
        if (level0 is null)
        {
            level0 = new JsonObject();
            levels["0"] = level0;
        }

        level0["statsUserOnline"] = true;
        level0["statsUserUplink"] = false;
        level0["statsUserDownlink"] = false;

        var system = policy["system"] as JsonObject;
        if (system is null)
        {
            system = new JsonObject();
            policy["system"] = system;
        }

        system["statsInboundUplink"] = false;
        system["statsInboundDownlink"] = false;
        // 节点列表的累计流量来自出站计数，始终打开。
        system["statsOutboundUplink"] = true;
        system["statsOutboundDownlink"] = true;

        if (root["stats"] is null)
            root["stats"] = new JsonObject();
    }
}
