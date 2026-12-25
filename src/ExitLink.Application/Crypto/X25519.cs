using System.Numerics;

namespace ExitLink.Application.Crypto;

/// <summary>
/// RFC 7748 X25519（Curve25519 上的 Montgomery ladder），用 BigInteger 实现。
/// </summary>
/// <remarks>
/// 只用来给我们自己生成的私钥算公钥（REALITY 密钥对），不处理对端可控的输入，
/// 所以没有做常数时间。单次约 1~2 毫秒，调用方按需缓存结果。
/// </remarks>
public static class X25519
{
    public const int KeySize = 32;

    private static readonly BigInteger P = BigInteger.Pow(2, 255) - 19;
    private static readonly BigInteger A24 = 121665;
    private static readonly BigInteger PMinus2 = P - 2;

    /// <summary>X25519(k, 9)：由私钥算公钥。</summary>
    public static byte[] PublicKeyFromPrivateKey(ReadOnlySpan<byte> privateKey)
    {
        Span<byte> basePoint = stackalloc byte[KeySize];
        basePoint[0] = 9;
        return ScalarMult(privateKey, basePoint);
    }

    /// <summary>X25519(k, u)，k 按 RFC 7748 做 clamp，u 忽略最高位。</summary>
    public static byte[] ScalarMult(ReadOnlySpan<byte> scalar, ReadOnlySpan<byte> uCoordinate)
    {
        if (scalar.Length != KeySize) throw new ArgumentException("X25519 scalar must be 32 bytes", nameof(scalar));
        if (uCoordinate.Length != KeySize) throw new ArgumentException("X25519 u-coordinate must be 32 bytes", nameof(uCoordinate));

        var k = DecodeScalar(scalar);
        var x1 = DecodeUCoordinate(uCoordinate);
        BigInteger x2 = BigInteger.One, z2 = BigInteger.Zero, x3 = x1, z3 = BigInteger.One;
        var swap = 0;

        for (var t = 254; t >= 0; t--)
        {
            var kt = (int)((k >> t) & BigInteger.One);
            swap ^= kt;
            if (swap == 1)
            {
                (x2, x3) = (x3, x2);
                (z2, z3) = (z3, z2);
            }
            swap = kt;

            var a = Mod(x2 + z2);
            var aa = Mod(a * a);
            var b = Mod(x2 - z2);
            var bb = Mod(b * b);
            var e = Mod(aa - bb);
            var c = Mod(x3 + z3);
            var d = Mod(x3 - z3);
            var da = Mod(d * a);
            var cb = Mod(c * b);
            var sum = da + cb;
            var diff = da - cb;
            x3 = Mod(sum * sum);
            z3 = Mod(x1 * Mod(diff * diff));
            x2 = Mod(aa * bb);
            z2 = Mod(e * (aa + A24 * e));
        }

        // 最后一次条件交换：之后只用 (x2, z2)，所以只需要在 swap=1 时取 (x3, z3)。
        if (swap == 1)
        {
            x2 = x3;
            z2 = z3;
        }

        var result = Mod(x2 * BigInteger.ModPow(z2, PMinus2, P));
        return EncodeUCoordinate(result);
    }

    /// <summary>按 RFC 7748 对 32 字节私钥做 clamp（与 wg genkey 的输出形式一致）。</summary>
    public static void Clamp(Span<byte> privateKey)
    {
        if (privateKey.Length != KeySize) throw new ArgumentException("X25519 private key must be 32 bytes", nameof(privateKey));
        privateKey[0] &= 248;
        privateKey[31] &= 127;
        privateKey[31] |= 64;
    }

    private static BigInteger Mod(BigInteger value)
    {
        var r = BigInteger.Remainder(value, P);
        return r.Sign < 0 ? r + P : r;
    }

    private static BigInteger DecodeScalar(ReadOnlySpan<byte> scalar)
    {
        Span<byte> k = stackalloc byte[KeySize];
        scalar.CopyTo(k);
        Clamp(k);
        return new BigInteger(k, isUnsigned: true, isBigEndian: false);
    }

    private static BigInteger DecodeUCoordinate(ReadOnlySpan<byte> u)
    {
        Span<byte> bytes = stackalloc byte[KeySize];
        u.CopyTo(bytes);
        bytes[31] &= 127;
        // RFC 7748：非规范值（≥ p）按模 p 之后的值处理。
        return Mod(new BigInteger(bytes, isUnsigned: true, isBigEndian: false));
    }

    private static byte[] EncodeUCoordinate(BigInteger value)
    {
        var output = new byte[KeySize];
        var raw = value.ToByteArray(isUnsigned: true, isBigEndian: false);
        raw.AsSpan(0, Math.Min(raw.Length, KeySize)).CopyTo(output);
        return output;
    }
}
