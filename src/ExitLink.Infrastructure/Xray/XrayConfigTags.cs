using ExitLink.Domain.Enums;

namespace ExitLink.Infrastructure.Xray;

internal static class XrayConfigTags
{
    /// <summary>blackhole 出站 tag，由 BootstrapConfigWriter 保证存在，模板里的自定义规则可以直接用。</summary>
    public const string BlockOutbound = "block";

    /// <summary>gRPC API 的 inbound / outbound tag，与 bootstrap 模板一致。</summary>
    public const string Api = "api";

    public static string Outbound(long entryId, ProtocolCode code) => $"out_{entryId}_{code.ToString().ToLowerInvariant()}";

    public static string Rule(long entryId, ProtocolCode code) => $"rule_{entryId}_{code.ToString().ToLowerInvariant()}";
}
