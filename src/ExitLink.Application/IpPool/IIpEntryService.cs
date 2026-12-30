using ExitLink.Domain.Enums;

namespace ExitLink.Application.IpPool;

public record IpEntryFilter(
    string? Address,
    EntryStatus? Status,
    DateTime? FromCreated,
    DateTime? ToCreated,
    int Page = 1,
    int PageSize = 20,
    IReadOnlyCollection<long>? EntryIds = null,
    string? CountryCode = null,
    string? GroupName = null);

public record IpEntryListItem(
    long Id,
    string Address,
    int Port,
    string SocksUser,
    string SocksPass,
    string Uuid,
    EntryStatus Status,
    ApplyState AppliedState,
    DateTime? AppliedAt,
    int FailureCount,
    string? LastError,
    string? Remark,
    DateTime CreatedAt,
    DateTime UpdatedAt,
    IReadOnlyList<ProtocolCode> Protocols,
    OutboundMode OutboundMode,
    string OutboundEndpoint = "",
    string? CountryCode = null,
    DateTime? LastProbeAt = null,
    bool? LastProbeOk = null,
    int? LastProbeLatencyMs = null,
    string? LastProbeError = null,
    string? GroupName = null);

public record IpEntryCreateInput(
    string Address,
    int Port,
    string SocksUser,
    string SocksPass,
    string? Remark,
    OutboundMode OutboundMode = OutboundMode.Socks5Landing);

public record IpEntryUpdateInput(
    long Id,
    string Address,
    int Port,
    string SocksUser,
    string SocksPass,
    string? Remark,
    OutboundMode OutboundMode = OutboundMode.Socks5Landing);

public record IpEntryPagedResult(IReadOnlyList<IpEntryListItem> Items, int Total, int Page, int PageSize);

public record IpEntryStats(int Total, int Enabled, int Applied, int Pending, int Failed);

public record IpEntryQuery(
    string? Search = null,
    EntryStatus? Status = null,
    DateTime? CreatedFrom = null,
    DateTime? CreatedTo = null,
    int Page = 1,
    int PageSize = 20,
    IReadOnlyCollection<long>? EntryIds = null,
    string? CountryCode = null,
    string? GroupName = null)
{
    public IpEntryFilter ToFilter() => new(Search, Status, CreatedFrom, CreatedTo, Page, PageSize, EntryIds, CountryCode, GroupName);
}

public record IpEntryInput(
    string Address,
    int Port,
    string SocksUser,
    string SocksPass,
    string? Remark,
    OutboundMode OutboundMode = OutboundMode.Socks5Landing);

public record IpEntryQuickImportInput(string Text);

public record IpEntryQuickImportRowResult(
    int LineNumber,
    string? Address,
    bool Success,
    long? Id,
    string? Remark,
    string? Error);

public record IpEntryQuickImportResult(
    int Created,
    IReadOnlyList<IpEntryQuickImportRowResult> Rows);

public record IpEntryLinkShareInfo(
    string ClientEntryHost,
    string OutboundEndpoint,
    string Alias,
    IReadOnlyDictionary<string, string> Links,
    string Uuid)
{
    /// <summary>
    /// 与 Links 同键的小火煎（Shadowrocket）导入链接，只包含 HTTP / HTTPS 两个协议。
    /// Links 里是明文链接（浏览器、curl、系统代理用），这里是 base64 写法（小火煎扫码 / 导入用）。
    /// </summary>
    public IReadOnlyDictionary<string, string> RocketLinks { get; init; } =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
}

public interface IIpEntryService
{
    Task<IpEntryPagedResult> ListAsync(IpEntryFilter filter, CancellationToken ct);
    Task<IpEntryListItem?> GetAsync(long id, CancellationToken ct);
    Task<long> CreateAsync(IpEntryCreateInput input, CancellationToken ct);
    Task UpdateAsync(IpEntryUpdateInput input, CancellationToken ct);
    Task DeleteAsync(long id, CancellationToken ct);
    Task<int> DeleteManyAsync(IReadOnlyCollection<long> ids, CancellationToken ct);
    Task ChangeStatusAsync(long id, EntryStatus status, CancellationToken ct);

    /// <summary>
    /// 批量改：一次把选中节点的分组、状态改掉。两个参数都传 null 时什么都不做。
    /// 分组传空字符串表示「清空分组」。
    /// </summary>
    Task<int> BulkUpdateAsync(IReadOnlyCollection<long> ids, string? groupName, EntryStatus? status, CancellationToken ct);

    /// <summary>现有分组名（去重），用于批量改和筛选时的下拉选项。</summary>
    Task<IReadOnlyList<string>> ListGroupsAsync(CancellationToken ct);
    Task<IReadOnlyList<string>> BuildLinksAsync(long id, CancellationToken ct);
    Task<IReadOnlyDictionary<string, string>> BuildLabeledLinksAsync(long id, CancellationToken ct);
    Task<IpEntryLinkShareInfo> BuildLinkShareInfoAsync(long id, CancellationToken ct);
    Task<IReadOnlyList<IpEntryLinkShareInfo>> BuildLinkShareInfosAsync(IReadOnlyCollection<long> ids, CancellationToken ct);
    Task<IpEntryQuickImportResult> QuickImportAsync(IpEntryQuickImportInput input, CancellationToken ct);

    Task<IpEntryPagedResult> ListAsync(IpEntryQuery query, CancellationToken ct) => ListAsync(query.ToFilter(), ct);
    Task EnableAsync(long id, CancellationToken ct) => ChangeStatusAsync(id, EntryStatus.Enabled, ct);
    Task DisableAsync(long id, CancellationToken ct) => ChangeStatusAsync(id, EntryStatus.Disabled, ct);

    Task<IpEntryStats> GetStatsAsync(CancellationToken ct);

    Task<long> CreateAsync(IpEntryInput input, CancellationToken ct)
        => CreateAsync(new IpEntryCreateInput(input.Address, input.Port, input.SocksUser, input.SocksPass, input.Remark, input.OutboundMode), ct);

    Task UpdateAsync(long id, IpEntryInput input, CancellationToken ct)
        => UpdateAsync(new IpEntryUpdateInput(id, input.Address, input.Port, input.SocksUser, input.SocksPass, input.Remark, input.OutboundMode), ct);
}
