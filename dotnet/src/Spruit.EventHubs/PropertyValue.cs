using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Runtime.InteropServices;

namespace Spruit.EventHubs;

/// <summary>
/// The value of a property or an annotation. <see cref="Kind"/> says which type it has, and the method for that type gives it.
/// </summary>
/// <remarks>
/// Two values are equal if they have the same type and the same contents. Two doubles are equal if their 64 bits are, so a NaN
/// equals itself, and 0 is not equal to -0.
/// </remarks>
[StructLayout(LayoutKind.Auto)]
public readonly struct PropertyValue : IEquatable<PropertyValue>
{
    private readonly long _bits;
    private readonly object? _value;

    internal PropertyValue(PropertyKind kind, long bits, object? value)
    {
        Kind = kind;
        _bits = bits;
        _value = value;
    }

    /// <summary>The value's type.</summary>
    public PropertyKind Kind { get; }

    /// <summary>Gives the value if it is a <see cref="PropertyKind.Long"/>.</summary>
    /// <param name="value">The value, or 0.</param>
    /// <returns>Whether it is one.</returns>
    public bool TryGetLong(out long value)
    {
        value = Kind is PropertyKind.Long ? _bits : 0;
        return Kind is PropertyKind.Long;
    }

    /// <summary>Gives the value if it is a <see cref="PropertyKind.Double"/>.</summary>
    /// <param name="value">The value, or 0.</param>
    /// <returns>Whether it is one.</returns>
    public bool TryGetDouble(out double value)
    {
        value = Kind is PropertyKind.Double ? BitConverter.Int64BitsToDouble(_bits) : 0;
        return Kind is PropertyKind.Double;
    }

    /// <summary>Gives the value if it is a <see cref="PropertyKind.String"/>.</summary>
    /// <param name="value">The value, or null. It is never null if the method returns true.</param>
    /// <returns>Whether it is one.</returns>
    public bool TryGetString([NotNullWhen(true)] out string? value)
    {
        value = _value as string;
        return value is not null;
    }

    /// <summary>Gives the value if it is <see cref="PropertyKind.Bytes"/>.</summary>
    /// <param name="value">The value, or no bytes.</param>
    /// <returns>Whether it is one.</returns>
    public bool TryGetBytes(out ReadOnlyMemory<byte> value)
    {
        value = _value as byte[];
        return Kind is PropertyKind.Bytes;
    }

    /// <inheritdoc/>
    public bool Equals(PropertyValue other) =>
        Kind == other.Kind
        && _bits == other._bits
        && (
            _value is byte[] bytes
                ? other._value is byte[] others && bytes.AsSpan().SequenceEqual(others)
                : string.Equals(_value as string, other._value as string, StringComparison.Ordinal)
        );

    /// <inheritdoc/>
    public override bool Equals(object? obj) => obj is PropertyValue other && Equals(other);

    /// <inheritdoc/>
    public override int GetHashCode()
    {
        HashCode hash = default;
        hash.Add(Kind);
        hash.Add(_bits);
        if (_value is byte[] bytes)
        {
            hash.AddBytes(bytes);
        }
        else
        {
            hash.Add(_value as string, StringComparer.Ordinal);
        }
        return hash.ToHashCode();
    }

    /// <summary>Whether two values are equal.</summary>
    /// <param name="left">One value.</param>
    /// <param name="right">The other value.</param>
    /// <returns>Whether they are.</returns>
    public static bool operator ==(PropertyValue left, PropertyValue right) => left.Equals(right);

    /// <summary>Whether two values are not equal.</summary>
    /// <param name="left">One value.</param>
    /// <param name="right">The other value.</param>
    /// <returns>Whether they are not.</returns>
    public static bool operator !=(PropertyValue left, PropertyValue right) => !left.Equals(right);

    /// <summary>The value for a person to read, in the same form everywhere. Of bytes, it tells only how many there are.</summary>
    /// <returns>The text.</returns>
    public override string ToString() =>
        Kind switch
        {
            PropertyKind.Long => _bits.ToString(CultureInfo.InvariantCulture),
            PropertyKind.Double => BitConverter.Int64BitsToDouble(_bits).ToString(CultureInfo.InvariantCulture),
            PropertyKind.String => (string?)_value ?? "",
            PropertyKind.Bytes => string.Create(
                CultureInfo.InvariantCulture,
                $"{((byte[]?)_value)?.Length ?? 0} bytes"
            ),
            _ => "null",
        };
}
