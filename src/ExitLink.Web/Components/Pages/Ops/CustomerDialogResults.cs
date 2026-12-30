namespace ExitLink.Web.Components.Pages.Ops;

/// <summary>新增/编辑客户弹窗的返回值（到期为 UTC，null 表示长期）。</summary>
public sealed record CustomerCreateResult(
    string Name,
    string? Note,
    double? QuotaGb,
    bool SelfServiceEnabled,
    List<long> NodeIds,
    DateTime? ExpiresAtUtc = null,
    string? GroupName = null,
    int? RateLimitMbps = null,
    int? ConnLimit = null,
    string? PlanName = null);

/// <summary>批量设置弹窗的返回值：ChangeXxx 为 false 表示这一项不动。</summary>
public sealed record CustomerBatchQuotaResult(bool ChangeQuota, double? QuotaGb, bool ChangeExpiry, DateTime? ExpiresAt);
