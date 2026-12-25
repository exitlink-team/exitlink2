namespace ExitLink.Application.Users;

public sealed class AdminPasswordPolicy(int minimumLength)
{
    public const int DefaultMinimumLength = 6;
    public int MinimumLength { get; } = Math.Max(DefaultMinimumLength, minimumLength);

    public string? Validate(string? password, string? confirmation)
    {
        if (string.IsNullOrWhiteSpace(password) || password.Length < MinimumLength)
            return $"密码至少需要 {MinimumLength} 个字符，不能全为空格。";
        if (password.Length > 256) return "密码不能超过 256 个字符。";
        return password == confirmation ? null : "两次输入的密码不一致。";
    }
}
