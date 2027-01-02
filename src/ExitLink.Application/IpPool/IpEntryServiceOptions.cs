namespace ExitLink.Application.IpPool;

public class IpEntryServiceOptions
{
    public const string SectionName = "IpEntryService";

    public string ServerHost { get; set; } = "127.0.0.1";

    // 仅发行版在快捷导入时使用；不需要客户配置供应商密钥。
    public bool AccountVerificationEnabled { get; set; } = true;

    // 可选的本机凭据覆盖路径。显式配置错误时不回退旧凭据。
    public string? AccountVerifyCredentialFile { get; set; }
}
