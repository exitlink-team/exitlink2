using System.Text.RegularExpressions;

namespace ExitLink.Domain.ValueObjects;

/// <summary>
/// Xray VLESS/VMess 期待 8-4-4-4-12 标准小写 UUID。DB 里存 32 位无横线值，对外统一用标准格式。
/// </summary>
public readonly partial struct StandardUuid : IEquatable<StandardUuid>
{
    private readonly Guid _value;

    private StandardUuid(Guid value) => _value = value;

    public static StandardUuid NewUuid() => new(Guid.NewGuid());

    public static StandardUuid Parse(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            throw new ArgumentException("UUID 为空", nameof(raw));

        var hex = raw.Replace("-", string.Empty).Trim().ToLowerInvariant();
        if (hex.Length != 32 || !HexRegex().IsMatch(hex))
            throw new FormatException($"非法 UUID 字符串: {raw}");

        return new StandardUuid(Guid.ParseExact(hex, "N"));
    }

    public static bool TryParse(string? raw, out StandardUuid value)
    {
        try
        {
            if (raw is null) { value = default; return false; }
            value = Parse(raw);
            return true;
        }
        catch
        {
            value = default;
            return false;
        }
    }

    public string ToHex() => _value.ToString("N");

    public string ToStandard() => _value.ToString("D");

    public override string ToString() => ToStandard();

    public bool Equals(StandardUuid other) => _value.Equals(other._value);

    public override bool Equals(object? obj) => obj is StandardUuid o && Equals(o);

    public override int GetHashCode() => _value.GetHashCode();

    public static bool operator ==(StandardUuid a, StandardUuid b) => a.Equals(b);

    public static bool operator !=(StandardUuid a, StandardUuid b) => !a.Equals(b);

    [GeneratedRegex(@"^[0-9a-f]{32}$")]
    private static partial Regex HexRegex();
}
