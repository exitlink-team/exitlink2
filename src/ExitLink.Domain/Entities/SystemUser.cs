namespace ExitLink.Domain.Entities;

public class SystemUser
{
    public long Id { get; set; }
    public string Username { get; set; } = string.Empty;

    /// <summary>显示名（昵称）：界面上显示的名字，留空就用登录名。登录仍用 Username。</summary>
    public string DisplayName { get; set; } = string.Empty;
    public string PasswordHash { get; set; } = string.Empty;

    /// <summary>角色名，对应 PanelRole.Name。admin 是内置超级角色，不受权限勾选限制。</summary>
    public string Role { get; set; } = "admin";

    /// <summary>账号是否可用；停用后不能登录，已登录的会话下一次校验即失效。</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>头像：直接存 PNG/JPEG 的 base64（限 256KB），展示时拼 data URI，免额外文件服务。</summary>
    public string? AvatarBase64 { get; set; }

    public DateTime? LastLoginAt { get; set; }

    /// <summary>两步验证（TOTP）密钥，Base32。启用后登录需要填 6 位动态码。</summary>
    public string? TotpSecret { get; set; }

    public bool TotpEnabled { get; set; }

    /// <summary>
    /// 客户范围：逗号分隔的客户 ID。空 = 全部客户（管理员/客服总号）。
    /// 分销、渠道、二级账号填了自己的客户后，客户列表只显示这些。
    /// </summary>
    public string? ScopeCustomers { get; set; }

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
}
