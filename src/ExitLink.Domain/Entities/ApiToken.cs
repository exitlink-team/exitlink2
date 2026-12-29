namespace ExitLink.Domain.Entities;

/// <summary>给外部系统（计费、客服机器人）读数据的 API 令牌。只读，不能改节点。</summary>
public class ApiToken
{
    public long Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public string Token { get; set; } = string.Empty;
    public bool Enabled { get; set; } = true;
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime? LastUsedAt { get; set; }
    public long Calls { get; set; }
}
