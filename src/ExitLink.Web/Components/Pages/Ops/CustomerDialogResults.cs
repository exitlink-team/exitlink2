namespace ExitLink.Web.Components.Pages.Ops;

/// <summary>新增客户弹窗的返回值。</summary>
public sealed record CustomerCreateResult(
    string Name,
    string? Note,
    double? QuotaGb,
    bool SelfServiceEnabled,
    List<long> NodeIds);

/// <summary>批量设置弹窗的返回值：ChangeXxx 为 false 表示这一项不动。</summary>
public sealed record CustomerBatchQuotaResult(bool ChangeQuota, double? QuotaGb, bool ChangeExpiry, DateTime? ExpiresAt);
