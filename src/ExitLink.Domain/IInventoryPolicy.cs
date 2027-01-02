using ExitLink.Domain.Enums;

namespace ExitLink.Domain;

/// <summary>本地纯函数：true 账号归属匹配，false 不匹配，null 缺少可靠结论。</summary>
public interface IInventoryPolicy
{
    AccountOwnership Classify(bool? listed);
}
