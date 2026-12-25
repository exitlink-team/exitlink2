using System.ComponentModel.DataAnnotations;

namespace ExitLink.Application.LinkBuilders;

/// <summary>
/// appsettings 的 ClientLink 段：只改客户端链接里写的端口，Xray 仍按 Bootstrap 模板端口监听。
/// 用于端口映射、前置转发等客户端连的端口和 Xray 监听端口不一样的部署。
/// </summary>
public sealed class ClientLinkOptions
{
    public const string SectionName = "ClientLink";

    /// <summary>VLESS 链接端口。不填或填 0 时跟随 Bootstrap 模板（协议表端口）。</summary>
    [Range(0, 65535, ErrorMessage = "ClientLink:VlessPort 只能不填、填 0（跟随 Bootstrap 模板）或填 1-65535。")]
    public int? VlessPort { get; set; }
}
