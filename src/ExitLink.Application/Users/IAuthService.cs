using ExitLink.Domain.Entities;

namespace ExitLink.Application.Users;

public interface IAuthService
{
    Task<SystemUser?> AuthenticateAsync(string username, string password, CancellationToken ct);
}
