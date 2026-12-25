using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using ExitLink.Application.Settings;
using ExitLink.Domain.Entities;
using ExitLink.Domain.Enums;

namespace ExitLink.Application.Data;

public sealed class SeedRunner(AppDbContext db, ILogger<SeedRunner> log)
{
    // 只有首次向导才能创建管理员、网关和协议。部分缺失的数据不能当作新安装。
    public async Task<bool> RunAsync(CancellationToken ct = default)
    {
        var users = await db.Users.CountAsync(ct);
        var gateways = await db.GatewayConfigs.CountAsync(ct);
        var protocols = await db.Protocols.CountAsync(ct);
        if (users == 0 && gateways == 0 && protocols == 0 && !await db.IpEntries.AnyAsync(ct))
            return false;
        if (users != 1 || gateways != 1 || protocols != 3)
            throw new InvalidOperationException("初始化数据不完整，请检查数据库或从备份恢复。");

        await AlignProtocolPortsWithTemplateAsync(ct);
        return true;
    }

    private async Task AlignProtocolPortsWithTemplateAsync(CancellationToken ct)
    {
        var template = await db.GatewayConfigs.AsNoTracking()
            .OrderBy(g => g.Id)
            .Select(g => g.BootstrapTemplate)
            .FirstOrDefaultAsync(ct);
        var changes = TemplateProtocolPorts.Align(await db.Protocols.ToListAsync(ct), template);
        if (changes.Count == 0) return;

        await db.SaveChangesAsync(ct);
        foreach (var change in changes)
            log.LogWarning("Protocol {Code} link port {From} is not a port the bootstrap template listens on; aligned to {To}.",
                change.Code, change.From, change.To);
    }

    public static Protocol[] CreateProtocols() =>
        [
            new Protocol
            {
                Code = ProtocolCode.Vless,
                DisplayName = "VLESS Reality",
                InboundTag = "inbound-vless",
                InboundPort = 443,
                // Reality 参数（pbk/sid/sni/spx/flow）从 GatewayConfig 注入，模板里全部用占位符
                LinkTemplate = "vless://${uuid}@${host}:${port}?encryption=none&security=reality&sni=${sni}&fp=chrome&pbk=${pbk}&sid=${sid}&spx=${spx}&type=tcp&headerType=none&flow=${flow}#${remark}",
                SettingsJson = "{}"
            },
            new Protocol
            {
                Code = ProtocolCode.Vmess,
                DisplayName = "VMess",
                InboundTag = "inbound-vmess",
                InboundPort = 10086,
                LinkTemplate = "vmess://${b64}",
                SettingsJson = """{"alterId":0,"security":"auto","network":"tcp"}"""
            },
            new Protocol
            {
                Code = ProtocolCode.Socks,
                DisplayName = "SOCKS5",
                InboundTag = "inbound-socks",
                InboundPort = 5001,
                LinkTemplate = "socks://${b64user}@${host}:${port}#${remark}",
                SettingsJson = """{"auth":"password","udp":true}""",
                // SOCKS inbound 不支持 AlterInbound(UserManager)，运行时账号通过 gRPC RemoveInbound + AddInbound 重建。
                Enabled = true
            }
        ];
}
