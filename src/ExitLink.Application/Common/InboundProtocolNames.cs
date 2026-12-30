using ExitLink.Domain.Enums;

namespace ExitLink.Application.Common;

/// <summary>
/// 协议枚举与 Xray 入站 protocol 字段的对应关系。HTTP 与 HTTPS 两种后台协议共用 Xray 的 http 入站实现，
/// HTTPS 只是在该入站上叠加 TLS 传输层，所以两个 Code 都映射到 "http"，靠入站 tag 区分。
/// </summary>
public static class InboundProtocolNames
{
    public static string? For(ProtocolCode code) => code switch
    {
        ProtocolCode.Vless => "vless",
        ProtocolCode.Vmess => "vmess",
        ProtocolCode.Socks => "socks",
        ProtocolCode.Http or ProtocolCode.Https => "http",
        _ => null
    };

    /// <summary>需要账号密码认证、按用户名分流的入站协议；这些入站的账号表在运行时整体重建。</summary>
    public static bool IsAccountProtocol(ProtocolCode code)
        => code is ProtocolCode.Socks or ProtocolCode.Http or ProtocolCode.Https;

    public static IReadOnlyList<ProtocolCode> AccountProtocols { get; } =
        [ProtocolCode.Socks, ProtocolCode.Http, ProtocolCode.Https];
}
