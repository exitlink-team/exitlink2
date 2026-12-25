namespace ExitLink.Application.Abstractions;

public record RealityKeypair(string PrivateKey, string PublicKey);

public interface IRealityKeypairGenerator
{
    Task<RealityKeypair> GenerateAsync(CancellationToken ct);
}
