using ExitLink.Domain.Entities;

namespace ExitLink.Application.Abstractions;

public interface IPasswordHasherService
{
    string Hash(SystemUser u, string password);
    bool Verify(SystemUser u, string hashed, string supplied);
}
