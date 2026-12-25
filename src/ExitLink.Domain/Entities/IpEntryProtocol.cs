using ExitLink.Domain.Enums;

namespace ExitLink.Domain.Entities;

public class IpEntryProtocol
{
    public long IpEntryId { get; set; }
    public long ProtocolId { get; set; }

    public ApplyState AppliedState { get; set; } = ApplyState.NotApplied;
    public DateTime? AppliedAt { get; set; }

    public IpEntry? IpEntry { get; set; }
    public Protocol? Protocol { get; set; }
}
