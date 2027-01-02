namespace ExitLink.Domain.Enums;

/// <summary>按供应商核验结果标记上游账号归属，不代表密码正确或节点可用。未核验时保留未知。</summary>
public enum AccountOwnership
{
    Unknown = 0,
    Owned = 1,
    External = 2
}
