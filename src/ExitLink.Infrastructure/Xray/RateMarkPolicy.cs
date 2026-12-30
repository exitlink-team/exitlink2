using ExitLink.Domain.Entities;
using ExitLink.Domain.Enums;

namespace ExitLink.Infrastructure.Xray;

/// <summary>
/// 限速打标策略：Xray 出站 socket 打什么 mark、宿主机 tc 按什么 mark 分桶，两边都用这一份计算，
/// 免得改了策略以后面板里显示「已限速」但网卡上分不到桶。
///
/// 规则（按优先级）：
///   1. 节点自己填了限速 → 按节点整形（mark 0x02000000|节点ID）。客户也限速时取两者较小值。
///   2. 只有客户限速 → 按客户整形（mark 0x03000000|客户ID），这个客户名下所有节点合起来一个桶。
///   3. 都没填 → 不打标（走原来的国家分流 mark）。
/// </summary>
public static class RateMarkPolicy
{
    /// <summary>每节点限速的 mark 段（低 24 位放节点 ID）。</summary>
    public const int PerNodeLimitBase = 0x02000000;

    /// <summary>每客户限速的 mark 段（低 24 位放客户 ID）。</summary>
    public const int PerCustomerLimitBase = 0x03000000;

    public static int NodeMark(long entryId) => PerNodeLimitBase | (int)(entryId & 0x00FFFFFF);

    public static int CustomerMark(long customerId) => PerCustomerLimitBase | (int)(customerId & 0x00FFFFFF);

    /// <summary>算出这个节点该打的 mark 和实际生效的 Mbps；返回 0 表示不限速（不打标）。</summary>
    public static (int Mark, int RateMbps) Resolve(long entryId, long? customerId, int? nodeRateMbps, int? customerRateMbps)
    {
        var node = nodeRateMbps is > 0 ? nodeRateMbps : null;
        var cust = customerRateMbps is > 0 ? customerRateMbps : null;
        if (node is null && cust is null) return (0, 0);
        if (node is not null)
        {
            var rate = cust is { } c && c < node ? c : node.Value;
            return (NodeMark(entryId), rate);
        }
        return (CustomerMark(customerId!.Value), cust!.Value);
    }

    /// <summary>节点入站里给客户看的说明：这一条到底限没限速、限在哪一层。</summary>
    public static string Describe(IpEntry entry, int? customerRateMbps)
    {
        var (_, rate) = Resolve(entry.Id, entry.CustomerId, entry.RateLimitMbps, customerRateMbps);
        if (rate <= 0) return "不限速";
        if (entry.RateLimitMbps is > 0) return $"节点限速 {rate} Mbps";
        return $"客户限速 {rate} Mbps（同名下节点共用）";
    }

    /// <summary>只统计启用中的节点：停用的节点 Xray 里没有出站，不需要分桶。</summary>
    public static bool Shaped(IpEntry entry, int? customerRateMbps)
        => entry.Status == EntryStatus.Enabled
           && Resolve(entry.Id, entry.CustomerId, entry.RateLimitMbps, customerRateMbps).Mark != 0;
}
