using Google.Protobuf;
using Xray.Common.Serial;

namespace ExitLink.Infrastructure.Xray;

public static class TypedMessageHelper
{
    public static TypedMessage Pack(IMessage msg) => new()
    {
        Type = msg.Descriptor.FullName,
        Value = msg.ToByteString()
    };
}
