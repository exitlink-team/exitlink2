using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using ExitLink.Application.Abstractions;
using ExitLink.Application.Crypto;
using ExitLink.Application.Data;
using ExitLink.Application.IpPool;
using ExitLink.Application.Settings;
using ExitLink.Application.Users;
using ExitLink.Domain.Entities;
using ExitLink.Domain.Enums;

namespace ExitLink.Application.Setup;

public delegate Task<string> WriteInitialSnapshot(AppDbContext db, CancellationToken ct);

public sealed class SetupService(
    AppDbContext db,
    SetupState state,
    AdminPasswordPolicy passwords,
    IPasswordHasherService hasher,
    IRealityKeypairGenerator keys,
    DefaultBootstrapTemplateFile template,
    WriteInitialSnapshot writeSnapshot,
    ILogger<SetupService> log)
{
    public Task<SystemUser> FinishAsync(SetupRequest input, int panelPort, CancellationToken ct)
        => FinishAsync(input, panelPort, trustedAccess: false, ct);

    public async Task<SystemUser> FinishAsync(SetupRequest input, int panelPort, bool trustedAccess, CancellationToken ct)
    {
        if (!state.CanInitialize(input.Token, trustedAccess)) throw InvalidToken();
        var name = input.Username?.Trim();
        if (string.IsNullOrEmpty(name) || name.Length > 64 || name.Any(char.IsControl))
            throw new SetupValidationException(2, "请填写 1–64 个字符的管理员用户名。");
        if (passwords.Validate(input.Password, input.ConfirmPassword) is { } error)
            throw new SetupValidationException(2, error);

        var gateway = new GatewayConfig();
        try
        {
            gateway.PublicHost = GatewayConfigService.NormalizePublicHost(input.PublicHost)
                ?? throw new SetupValidationException(3, "请填写代理域名或 IP。");
        }
        catch (InvalidOperationException ex) { throw new SetupValidationException(3, ex.Message); }

        var protocols = SeedRunner.CreateProtocols();
        gateway.BootstrapTemplate = ConfigurePorts(input, protocols, panelPort);
        if (input.VlessEnabled) await ConfigureRealityAsync(input, gateway, ct);

        // SQLite 写事务串行化并发提交。进入向导不代表拥有完成权限，抢到写锁后再检查一次。
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        if (!state.CanInitialize(input.Token, trustedAccess) || await db.Users.AnyAsync(ct) || await db.GatewayConfigs.AnyAsync(ct) ||
            await db.Protocols.AnyAsync(ct) || await db.IpEntries.AnyAsync(ct))
            throw InvalidToken();

        var admin = new SystemUser { Username = name, LastLoginAt = DateTime.UtcNow };
        admin.PasswordHash = hasher.Hash(admin, input.Password!);
        db.Users.Add(admin);
        db.GatewayConfigs.Add(gateway);
        db.Protocols.AddRange(protocols);
        await db.SaveChangesAsync(ct);
        if (input.CreateDirect)
        {
            var direct = new IpEntryCreateInput("", 0, "", "", "本机直出", OutboundMode.LocalDirect);
            db.IpEntries.Add(IpEntryService.NewEntry(direct, protocols.Select(p => p.Id).ToArray()));
            await db.SaveChangesAsync(ct);
        }

        // 写出快照失败则事务回滚，口令保留供重试。快照发布后不再因客户端断开取消提交。
        await writeSnapshot(db, ct);
        await transaction.CommitAsync(CancellationToken.None);
        state.Complete(log);
        return admin;
    }

    private static SetupValidationException InvalidToken() => new(1, "当前访问未获授权或链接已失效，请从服务器获取新的专属设置链接。");

    private string ConfigurePorts(SetupRequest input, Protocol[] protocols, int panelPort)
    {
        var root = JsonNode.Parse(template.Read())!.AsObject();
        var inbounds = root["inbounds"]!.AsArray().OfType<JsonObject>().ToList();
        var occupied = new HashSet<int> { panelPort };
        foreach (var other in inbounds.Where(i => !protocols.Any(p => p.InboundTag == i["tag"]?.GetValue<string>())))
            if (int.TryParse(other["port"]?.ToString(), out var port)) occupied.Add(port);

        foreach (var protocol in protocols)
        {
            var (enabled, port) = protocol.Code switch
            {
                ProtocolCode.Vless => (input.VlessEnabled, input.VlessPort),
                ProtocolCode.Vmess => (input.VmessEnabled, input.VmessPort),
                ProtocolCode.Socks => (input.SocksEnabled, input.SocksPort),
                _ => throw new InvalidOperationException("未知入站协议。")
            };
            protocol.Enabled = enabled;
            if (!enabled) continue;
            if (port is < 1 or > 65535) throw new SetupValidationException(4, "监听端口须在 1–65535 之间。");
            if (!occupied.Add(port)) throw new SetupValidationException(4, $"端口 {port} 与面板、其他入站或管理接口冲突。");
            var inbound = inbounds.Single(i => i["tag"]?.GetValue<string>() == protocol.InboundTag);
            inbound["port"] = port;
            protocol.InboundPort = port;
        }
        if (!protocols.Any(p => p.Enabled)) throw new SetupValidationException(4, "请至少开启一种入站协议。");
        var json = root.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
        TemplateProtocolPorts.ValidateEnabled(protocols.Where(p => p.Enabled).ToList(), json);
        TemplateProtocolPorts.Align(protocols, json);
        return json;
    }

    private async Task ConfigureRealityAsync(SetupRequest input, GatewayConfig gateway, CancellationToken ct)
    {
        var target = input.Target?.Trim() ?? "";
        var names = string.Join(",", (input.ServerNames ?? "").Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries));
        if (!target.EndsWith(":443", StringComparison.Ordinal) || Uri.CheckHostName(target[..^4]) != UriHostNameType.Dns)
            throw new SetupValidationException(5, "请将 REALITY 目标填写为 域名:443。");
        var errors = RealitySettingsRules.Validate(gateway.RealityFlow, target, names);
        if (errors.Count > 0) throw new SetupValidationException(5, errors[0]);
        RealityKeypair pair;
        try
        {
            pair = input.ManualKey ? RealityKeypairGenerator.FromPrivateKey(input.PrivateKey) : await keys.GenerateAsync(ct);
        }
        catch (FormatException ex) { throw new SetupValidationException(5, ex.Message); }
        gateway.RealityPrivateKey = pair.PrivateKey;
        gateway.RealityPublicKey = pair.PublicKey;
        gateway.RealityShortIds = RealityKeypairGenerator.NewShortId();
        gateway.RealityDest = target;
        gateway.RealityServerNames = names;
    }
}
