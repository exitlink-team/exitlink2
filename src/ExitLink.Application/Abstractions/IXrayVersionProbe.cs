namespace ExitLink.Application.Abstractions;

/// <param name="Version">解析出的版本号；拿不到时为 null，原因见 <see cref="Error"/>。</param>
/// <param name="Raw">`xray version` 输出的第一行。</param>
public sealed record XrayVersionInfo(Version? Version, string? Raw, string? Error)
{
    public bool IsAtLeast(Version minimum) => Version is not null && Version >= minimum;
}

/// <summary>
/// 读取 Portal 配置的 Xray 二进制版本（运行 `xray version`）。
/// </summary>
public interface IXrayVersionProbe
{
    Task<XrayVersionInfo> GetVersionAsync(CancellationToken ct);
}
