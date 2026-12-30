using System.Security.Cryptography;
using System.Text;

namespace ExitLink.Application.Users;

/// <summary>
/// 面板两步验证（TOTP，RFC 6238）：Google Authenticator / 1Password / 微软验证器都认。
/// 只依赖 BCL，不引第三方包。
/// </summary>
public static class Totp
{
    private const string Alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";
    public const int Digits = 6;
    public const int StepSeconds = 30;

    /// <summary>生成 160 位随机密钥，返回 Base32（验证器扫码/手输用）。</summary>
    public static string CreateSecret() => Base32Encode(RandomNumberGenerator.GetBytes(20));

    public static string BuildOtpAuthUri(string issuer, string account, string secret)
        => $"otpauth://totp/{Uri.EscapeDataString(issuer)}:{Uri.EscapeDataString(account)}" +
           $"?secret={secret}&issuer={Uri.EscapeDataString(issuer)}&algorithm=SHA1&digits={Digits}&period={StepSeconds}";

    /// <summary>校验动态码，默认容忍前后各 1 个时间窗（±30 秒）。</summary>
    public static bool Verify(string secret, string? code, DateTimeOffset now, int window = 1)
    {
        if (string.IsNullOrWhiteSpace(secret) || string.IsNullOrWhiteSpace(code)) return false;
        var normalized = new string(code.Where(char.IsDigit).ToArray());
        if (normalized.Length != Digits) return false;
        var key = Base32Decode(secret);
        if (key.Length == 0) return false;

        var counter = now.ToUnixTimeSeconds() / StepSeconds;
        for (var offset = -window; offset <= window; offset++)
        {
            var candidate = Compute(key, (ulong)(counter + offset));
            if (CryptographicOperations.FixedTimeEquals(
                    Encoding.ASCII.GetBytes(candidate), Encoding.ASCII.GetBytes(normalized)))
                return true;
        }
        return false;
    }

    /// <summary>测试用：按指定时间算出动态码。生产代码只走 Verify。</summary>
    public static string ComputeForTest(string secret, DateTimeOffset time)
        => Compute(Base32Decode(secret), (ulong)(time.ToUnixTimeSeconds() / StepSeconds));

    private static string Compute(byte[] key, ulong counter)
    {
        Span<byte> data = stackalloc byte[8];
        for (var i = 7; i >= 0; i--)
        {
            data[i] = (byte)(counter & 0xFF);
            counter >>= 8;
        }
        var hash = HMACSHA1.HashData(key, data);
        var offset = hash[^1] & 0x0F;
        var binary = ((hash[offset] & 0x7F) << 24) | (hash[offset + 1] << 16) | (hash[offset + 2] << 8) | hash[offset + 3];
        return (binary % 1_000_000).ToString("D6");
    }

    public static string Base32Encode(byte[] data)
    {
        var sb = new StringBuilder();
        int buffer = 0, bits = 0;
        foreach (var b in data)
        {
            buffer = (buffer << 8) | b;
            bits += 8;
            while (bits >= 5)
            {
                sb.Append(Alphabet[(buffer >> (bits - 5)) & 0x1F]);
                bits -= 5;
            }
        }
        if (bits > 0) sb.Append(Alphabet[(buffer << (5 - bits)) & 0x1F]);
        return sb.ToString();
    }

    public static byte[] Base32Decode(string input)
    {
        var clean = new string(input.Where(c => !char.IsWhiteSpace(c) && c != '-').ToArray()).ToUpperInvariant().TrimEnd('=');
        var bytes = new List<byte>(clean.Length * 5 / 8);
        int buffer = 0, bits = 0;
        foreach (var c in clean)
        {
            var idx = Alphabet.IndexOf(c);
            if (idx < 0) return [];
            buffer = (buffer << 5) | idx;
            bits += 5;
            if (bits >= 8)
            {
                bytes.Add((byte)((buffer >> (bits - 8)) & 0xFF));
                bits -= 8;
            }
        }
        return bytes.ToArray();
    }
}
