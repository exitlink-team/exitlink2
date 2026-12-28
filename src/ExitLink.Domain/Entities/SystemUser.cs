namespace ExitLink.Domain.Entities;

public class SystemUser
{
    public long Id { get; set; }
    public string Username { get; set; } = string.Empty;
    public string PasswordHash { get; set; } = string.Empty;
    public DateTime? LastLoginAt { get; set; }

    /// <summary>两步验证（TOTP）密钥，Base32。启用后登录需要填 6 位动态码。</summary>
    public string? TotpSecret { get; set; }

    public bool TotpEnabled { get; set; }

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
}
