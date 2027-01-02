using ExitLink.Application.Common;
using ExitLink.Domain.Entities;
using ExitLink.Domain.Enums;

namespace ExitLink.Application.IpPool;

public static class IpEntryStateMachine
{
    internal static bool UpstreamChanged(IpEntry prev, IpEntry next) =>
        prev.OutboundMode != next.OutboundMode ||
        prev.Address != next.Address || prev.Port != next.Port ||
        prev.SocksUser != next.SocksUser || prev.SocksPass != next.SocksPass;

    public static IReadOnlyList<EntryChange> ComputeTransitions(IpEntry? prev, IpEntry? next)
    {
        var list = new List<EntryChange>();

        if (prev is null && next is not null)
        {
            if (next.Status == EntryStatus.Enabled)
                list.Add(new EntryChange(next.Id, EntryChangeKind.Apply));
            return list;
        }

        if (prev is not null && next is null)
        {
            if (prev.Status == EntryStatus.Enabled)
                list.Add(new EntryChange(prev.Id, EntryChangeKind.Disable));
            return list;
        }

        if (prev is null || next is null) return list;

        var wasEnabled = prev.Status == EntryStatus.Enabled;
        var isEnabled = next.Status == EntryStatus.Enabled;

        if (wasEnabled && !isEnabled)
        {
            list.Add(new EntryChange(prev.Id, EntryChangeKind.Disable));
            return list;
        }

        if (!wasEnabled && isEnabled)
        {
            list.Add(new EntryChange(next.Id, EntryChangeKind.Apply));
            return list;
        }

        if (wasEnabled && isEnabled && (UpstreamChanged(prev, next) || prev.Uuid != next.Uuid))
        {
            list.Add(new EntryChange(prev.Id, EntryChangeKind.Disable));
            list.Add(new EntryChange(next.Id, EntryChangeKind.Apply));
        }

        return list;
    }
}
