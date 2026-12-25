namespace ExitLink.Application.Abstractions;

public interface IPublicAddressResolver
{
    Task<IReadOnlyList<string>> GetIpAddressesAsync(CancellationToken ct);
}
