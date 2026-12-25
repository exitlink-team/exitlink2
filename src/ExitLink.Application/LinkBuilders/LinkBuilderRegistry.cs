using ExitLink.Domain.Enums;

namespace ExitLink.Application.LinkBuilders;

public sealed class LinkBuilderRegistry
{
    private readonly Dictionary<ProtocolCode, ILinkBuilder> _map;

    public LinkBuilderRegistry(IEnumerable<ILinkBuilder> builders)
    {
        _map = builders.ToDictionary(b => b.Code);
    }

    public ILinkBuilder Resolve(ProtocolCode code)
    {
        if (!_map.TryGetValue(code, out var b))
            throw new InvalidOperationException($"No ILinkBuilder registered for {code}");
        return b;
    }

    public bool TryResolve(ProtocolCode code, out ILinkBuilder builder) => _map.TryGetValue(code, out builder!);
}
