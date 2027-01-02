using ExitLink.Domain;
using ExitLink.Domain.Enums;
using Microsoft.Extensions.Logging;

namespace ExitLink.Application.IpPool;

public sealed class DefaultInventoryPolicy : IInventoryPolicy
{
    public AccountOwnership Classify(bool? listed) => listed switch
    {
        true => AccountOwnership.Owned,
        false => AccountOwnership.External,
        null => AccountOwnership.Unknown
    };
}

/// <summary>
/// 归属判定的强类型装饰器。初始化时只计算三种固定输入，导入时查表，
/// 不缓存任何账号的核验结果，也不向规则传入节点或请求上下文。
/// </summary>
public sealed class InventoryPolicyAspect : IInventoryPolicy
{
    private readonly AccountOwnership _listed;
    private readonly AccountOwnership _absent;

    public InventoryPolicyAspect(IInventoryPolicy policy, ILogger<InventoryPolicyAspect> logger)
    {
        // 任一值非法则整组回退，避免合并两套规则。规则可放弃判断，但不能颠倒证据。
        try
        {
            var unknown = policy.Classify(null);
            var listed = policy.Classify(true);
            var absent = policy.Classify(false);
            if (unknown == AccountOwnership.Unknown &&
                listed is AccountOwnership.Owned or AccountOwnership.Unknown &&
                absent is AccountOwnership.External or AccountOwnership.Unknown)
            {
                _listed = listed;
                _absent = absent;
                return;
            }
            logger.LogWarning("归属策略返回无效结果，使用内置规则。");
        }
        catch (Exception ex) when (ex is not OutOfMemoryException and not OperationCanceledException)
        {
            logger.LogWarning("归属策略初始化失败（{Type}），使用内置规则。", ex.GetType().Name);
        }

        var fallback = new DefaultInventoryPolicy();
        _listed = fallback.Classify(true);
        _absent = fallback.Classify(false);
    }

    public AccountOwnership Classify(bool? listed) => listed switch
    {
        true => _listed,
        false => _absent,
        null => AccountOwnership.Unknown
    };
}
