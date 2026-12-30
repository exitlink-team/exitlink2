namespace ExitLink.Web.Components.Pages.Ops;

/// <summary>分配节点对话框里的一行：节点显示名 + 现在归属的客户。</summary>
public sealed record CustomerNodeOption(long Id, string Label, long? CustomerId, string? OwnerName = null,
    bool? ProbeOk = null, int? LatencyMs = null, string? GroupName = null);
