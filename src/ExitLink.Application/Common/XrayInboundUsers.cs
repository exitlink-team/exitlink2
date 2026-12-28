using ExitLink.Domain.ValueObjects;
using ExitLink.Domain.Entities;
using ExitLink.Domain.Enums;

namespace ExitLink.Application.Common;

/// <summary>
/// 各协议在 Xray 里"用哪个用户名路由、停用时删哪些入站用户"的统一规则。
/// 集中在这里：任何一处不一致都会留下"用户还在、路由规则已删"的状态，流量会走默认出站从本机直接出去。
/// </summary>
public static class XrayInboundUsers
{
    /// <summary>通过 AlterInbound(AddUser/RemoveUser) 管理入站用户的协议；SOCKS / HTTP / HTTPS 入站账号靠整入站重建。</summary>
    public static bool UsesInboundUserManager(ProtocolCode code)
        => code is ProtocolCode.Vless or ProtocolCode.Vmess;

    /// <summary>账号密码入站（SOCKS5 / HTTP / HTTPS）统一使用同一套账号规则。</summary>
    public static bool UsesAccountRebuild(ProtocolCode code)
        => InboundProtocolNames.IsAccountProtocol(code);

    // SOCKS 上游账号同时用于客户端认证和路由。只有本机直出没有上游，才用节点凭据。
    public static (string User, string Pass) SocksAccount(IpEntry entry)
    {
        (string User, string Pass) account = entry.OutboundMode == OutboundMode.LocalDirect
            ? (StandardUuid.Parse(entry.Uuid).ToStandard(), entry.InboundPassword)
            : (entry.SocksUser, entry.SocksPass);
        if (string.IsNullOrWhiteSpace(account.User) || string.IsNullOrWhiteSpace(account.Pass))
            throw new InvalidOperationException($"节点 {entry.Id} 的入站账号或密码为空");
        return account;
    }

    /// <summary>SOCKS5 / HTTP / HTTPS 入站共用同一套账号密码，客户端认证的用户名同时是路由键。</summary>
    public static (string User, string Pass) Account(IpEntry entry) => SocksAccount(entry);

    public static string RoutingUser(ProtocolCode code, IpEntry entry, string standardUuid)
        => InboundProtocolNames.IsAccountProtocol(code) ? Account(entry).User : standardUuid;

    public const string DuplicateUserError = "SOCKS5 / HTTP / HTTPS 入站按用户名分流，已启用节点不能共用同一个用户名";

    public static IEnumerable<(string User, string Pass)> SocksAccounts(IEnumerable<IpEntry> entries)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in entries)
        {
            var account = Account(entry);
            if (!seen.Add(account.User)) throw new InvalidOperationException(DuplicateUserError);
            yield return account;
        }
    }

    public static IEnumerable<(string User, string Pass)> Accounts(IEnumerable<IpEntry> entries) => SocksAccounts(entries);

    /// <summary>
    /// 停用条目时要从入站删掉的用户：VLESS/VMess 按调用方给的 UUID 系 email；SOCKS 入站账号靠整入站重建，不在这里删。
    /// 需要 <see cref="IpEntry.Protocols"/> 及其 <see cref="IpEntryProtocol.Protocol"/> 已加载。
    /// </summary>
    public static IReadOnlyCollection<InboundUserRemoval> BuildRemovals(IpEntry entry, IReadOnlyCollection<string> uuidEmails)
    {
        var result = new List<InboundUserRemoval>();
        foreach (var ep in entry.Protocols)
        {
            if (ep.Protocol is not { Enabled: true }) continue;
            var inboundTag = ep.Protocol.InboundTag;
            if (string.IsNullOrWhiteSpace(inboundTag)) continue;

            switch (ep.Protocol.Code)
            {
                case ProtocolCode.Vless or ProtocolCode.Vmess when uuidEmails.Count > 0:
                    result.Add(new InboundUserRemoval(inboundTag, uuidEmails));
                    break;
            }
        }

        return result;
    }
}
