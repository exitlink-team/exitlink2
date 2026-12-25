using ExitLink.Application.Crypto;
using Xunit;

namespace ExitLink.Infrastructure.Tests;

public sealed class X25519Tests
{
    // RFC 7748 §6.1 Diffie-Hellman 测试向量（公钥已用 xray x25519 -i 交叉核对）。
    private const string AlicePrivate = "77076d0a7318a57d3c16c17251b26645df4c2f87ebc0992ab177fba51db92c2a";
    private const string AlicePublic = "8520f0098930a754748b7ddcb43ef75a0dbf3a0d26381af4eba4a98eaa9b4e6a";
    private const string BobPrivate = "5dab087e624a8a4b79e17f8b83800ee66f3bb1292618b6fd1c2f8b27ff88e0eb";
    private const string BobPublic = "de9edb7d7b7dc1b4d35b61c2ece435373f8343c85b78674dadfc7e146f882b4f";
    private const string SharedSecret = "4a5d9d5ba4ce2de1728e3bf480350f25e07e21c947d19e3376f09b3c1e161742";

    [Fact]
    public void PublicKeyFromPrivateKey_MatchesRfc7748Vectors()
    {
        Assert.Equal(AlicePublic, Convert.ToHexStringLower(X25519.PublicKeyFromPrivateKey(Convert.FromHexString(AlicePrivate))));
        Assert.Equal(BobPublic, Convert.ToHexStringLower(X25519.PublicKeyFromPrivateKey(Convert.FromHexString(BobPrivate))));
    }

    [Fact]
    public void ScalarMult_ProducesTheSameSharedSecretOnBothSides()
    {
        var aliceSide = X25519.ScalarMult(Convert.FromHexString(AlicePrivate), Convert.FromHexString(BobPublic));
        var bobSide = X25519.ScalarMult(Convert.FromHexString(BobPrivate), Convert.FromHexString(AlicePublic));

        Assert.Equal(SharedSecret, Convert.ToHexStringLower(aliceSide));
        Assert.Equal(SharedSecret, Convert.ToHexStringLower(bobSide));
    }
}
