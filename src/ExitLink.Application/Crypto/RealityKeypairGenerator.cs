using System.Buffers.Text;
using System.Security.Cryptography;
using ExitLink.Application.Abstractions;

namespace ExitLink.Application.Crypto;

public sealed class RealityKeypairGenerator : IRealityKeypairGenerator
{
    public static string NewShortId() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(8));

    public Task<RealityKeypair> GenerateAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var key = RandomNumberGenerator.GetBytes(X25519.KeySize);
        X25519.Clamp(key);
        return Task.FromResult(Encode(key));
    }

    public static RealityKeypair FromPrivateKey(string? input)
    {
        var value = input?.Trim();
        Span<byte> key = stackalloc byte[X25519.KeySize];
        if (value?.Length != 43 || !Base64Url.TryDecodeFromChars(value, key, out var count) ||
            count != key.Length || Base64Url.EncodeToString(key) != value)
            throw new FormatException("REALITY 私钥应为 32 字节的 Base64URL 编码（43 个字符，无填充）。");
        return Encode(key);
    }

    private static RealityKeypair Encode(ReadOnlySpan<byte> key)
        => new(Base64Url.EncodeToString(key), Base64Url.EncodeToString(X25519.PublicKeyFromPrivateKey(key)));
}
