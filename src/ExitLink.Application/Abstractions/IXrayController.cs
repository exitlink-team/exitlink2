using ExitLink.Application.Common;
using ExitLink.Application.Settings;

namespace ExitLink.Application.Abstractions;

public record XrayProbeResult(bool Reachable, uint? Uptime);

public interface IXrayController
{
    Task ApplyEnableAsync(long ipEntryId, CancellationToken ct);
    Task ApplyEnableBatchAsync(IReadOnlyCollection<long> ipEntryIds, CancellationToken ct);
    Task ApplyDisableAsync(long ipEntryId, CancellationToken ct);
    Task ApplyDisableBatchAsync(IReadOnlyCollection<long> ipEntryIds, CancellationToken ct);
    Task ApplyDisableBatchAsync(IReadOnlyCollection<EntryChange> changes, CancellationToken ct);
    Task<XrayProbeResult> ProbeAsync(CancellationToken ct);

    /// <summary>
    /// 通过 gRPC 重建 SOCKS inbound 的完整账号表。SOCKS inbound 不支持 AlterInbound(UserManager)。
    /// </summary>
    Task ApplySocksInboundAccountsAsync(CancellationToken ct);

}
