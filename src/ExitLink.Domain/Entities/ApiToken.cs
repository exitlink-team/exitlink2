namespace ExitLink.Domain.Entities;

/// <summary>给外部系统（计费、客服机器人）读数据的 API 令牌。只读，不能改节点。</summary>
public class ApiToken
{
    public long Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public string Token { get; set; } = string.Empty;
    public bool Enabled { get; set; } = true;
    /// <summary>到期时间（UTC），空表示永久。过期后接口直接 401，适合发给第三方脚本。</summary>
    public DateTime? ExpiresAt { get; set; }

    /// <summary>只读接口权限，逗号分隔：summary,nodes,customers,usage。空表示只给 summary。</summary>
    public string Scopes { get; set; } = "summary,nodes,customers,usage";

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime? LastUsedAt { get; set; }
    public long Calls { get; set; }
}
