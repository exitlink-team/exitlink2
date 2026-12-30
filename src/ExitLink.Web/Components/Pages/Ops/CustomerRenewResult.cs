namespace ExitLink.Web.Components.Pages.Ops;

/// <summary>批量续费弹窗的返回值：天数、要不要同时改配额（0 = 不动）、套用的套餐名。</summary>
public sealed record CustomerRenewResult(int Days, int QuotaGb, string? PlanName);
