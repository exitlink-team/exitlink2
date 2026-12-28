using ExitLink.Application.Abstractions;

namespace ExitLink.Application.Settings;

public record GatewayConfigDto(
    string RealityPrivateKey,
    string RealityPublicKey,
    string RealityShortIds,
    string RealityDest,
    string RealityServerNames,
    string RealityFlow,
    string RealitySpx,
    string? PublicHost,
    string BootstrapTemplate,
    DateTime UpdatedAt,
    bool VlessEnabled,
    bool VmessEnabled,
    bool SocksEnabled,
    bool HttpEnabled = false,
    bool HttpsEnabled = false,
    string HttpsCertFile = "",
    string HttpsKeyFile = "");

public interface IGatewayConfigService
{
    Task<GatewayConfigDto> GetAsync(CancellationToken ct);

    /// <summary>保存设置；只有启动级变更会重启 Xray。</summary>
    Task UpdateAsync(GatewayConfigDto dto, CancellationToken ct);

    /// <summary>在进程内生成新密钥对。不直接写入，由调用方决定是否应用。</summary>
    Task<RealityKeypair> GenerateKeypairAsync(CancellationToken ct);

    /// <summary>把 bootstrap 模板重置为默认模板文件（DefaultBootstrapTemplateFile）的内容，并对齐协议表端口。</summary>
    Task<string> ResetTemplateToDefaultAsync(CancellationToken ct);
}
