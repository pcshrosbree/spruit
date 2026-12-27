using System.Runtime.InteropServices;

namespace Spruit.EventHubs.Capture;

/// <summary>One entry of a property map, with memory of its own.</summary>
[StructLayout(LayoutKind.Auto)]
internal readonly struct StoredProperty
{
    private readonly long _bits;
    private readonly object? _value;

    /// <summary>Copies what is borrowed.</summary>
    public StoredProperty(string key, in BorrowedValue value)
    {
        Key = key;
        Kind = value.Kind;
        _bits = value.Bits;
        _value = value.Kind switch
        {
            PropertyKind.String => System.Text.Encoding.UTF8.GetString(value.Bytes),
            PropertyKind.Bytes => value.Bytes.ToArray(),
            _ => null,
        };
    }

    private StoredProperty(string key, PropertyKind kind, string? text, bool isUnusable)
    {
        Key = key;
        Kind = kind;
        _value = text;
        IsUnusable = isUnusable;
    }

    /// <summary>An entry with this text, which is not copied.</summary>
    public static StoredProperty OfText(string key, string text) =>
        new(key, PropertyKind.String, text, isUnusable: false);

    /// <summary>
    /// An entry whose value is there and cannot be used. It counts when the reader looks for repeated keys, and is dropped after that. Its
    /// kind says nothing, but is not null: a null would be kept, or left out without a word.
    /// </summary>
    public static StoredProperty Unusable(string key) => new(key, PropertyKind.Bytes, null, isUnusable: true);

    /// <summary>The value alone, as a program gets it.</summary>
    public PropertyValue Value => new(Kind, _bits, _value);

    /// <summary>The key, as stored.</summary>
    public string Key { get; }

    /// <summary>The value's type, which says which of the properties below to read.</summary>
    public PropertyKind Kind { get; }

    /// <summary>Whether the value has no type that an event can have, or wrong contents. No program gets it.</summary>
    public bool IsUnusable { get; }

    /// <summary>The value, if it is a <see cref="PropertyKind.Long"/>.</summary>
    public long Long => _bits;

    /// <summary>The value, if it is a <see cref="PropertyKind.Double"/>.</summary>
    public double Double => BitConverter.Int64BitsToDouble(_bits);

    /// <summary>The value, if it is a <see cref="PropertyKind.String"/>.</summary>
    /// <exception cref="InvalidCastException">The value is a <see cref="PropertyKind.Bytes"/>.</exception>
    public string Text => (string?)_value ?? "";

    /// <summary>The value, if it is a <see cref="PropertyKind.Bytes"/>.</summary>
    /// <exception cref="InvalidCastException">The value is a <see cref="PropertyKind.String"/>.</exception>
    public ReadOnlyMemory<byte> Bytes => (byte[]?)_value ?? [];
}

/// <summary>A property's value in memory that the reader does not own, valid for one call.</summary>
[StructLayout(LayoutKind.Auto)]
internal readonly ref struct BorrowedValue
{
    private BorrowedValue(PropertyKind kind, long bits, ReadOnlySpan<byte> bytes)
    {
        Kind = kind;
        Bits = bits;
        Bytes = bytes;
    }

    /// <summary>The value's type.</summary>
    public PropertyKind Kind { get; }

    /// <summary>An integer, or the bits of a double.</summary>
    public long Bits { get; }

    /// <summary>Bytes, or text as UTF-8.</summary>
    public ReadOnlySpan<byte> Bytes { get; }

    /// <summary>A null.</summary>
    public static BorrowedValue Null => new(PropertyKind.Null, 0, default);

    /// <summary>An integer.</summary>
    public static BorrowedValue OfLong(long value) => new(PropertyKind.Long, value, default);

    /// <summary>A double.</summary>
    public static BorrowedValue OfDouble(double value) =>
        new(PropertyKind.Double, BitConverter.DoubleToInt64Bits(value), default);

    /// <summary>Text, whose bytes have been checked to be UTF-8.</summary>
    public static BorrowedValue OfText(ReadOnlySpan<byte> utf8) => new(PropertyKind.String, 0, utf8);

    /// <summary>Bytes.</summary>
    public static BorrowedValue OfBytes(ReadOnlySpan<byte> bytes) => new(PropertyKind.Bytes, 0, bytes);
}

/// <summary>
/// An event as a Capture file stores it (CAP-28), or a message of the hub in the same form. Whoever made the object fills it again for
/// another event.
/// </summary>
internal sealed class StoredEvent
{
    /// <summary><c>SequenceNumber</c>.</summary>
    public long SequenceNumber { get; set; }

    /// <summary><c>Offset</c>, as stored.</summary>
    public string Offset { get; set; } = "";

    /// <summary>
    /// <c>EnqueuedTimeUtc</c>, as stored, in UTF-8. No text is made of it, since a program gets the exact time that is in the
    /// system properties. Valid until the batch is cleared.
    /// </summary>
    public ReadOnlyMemory<byte> EnqueuedTimeUtc { get; set; }

    /// <summary>
    /// <c>SystemProperties</c>, in the order stored, with every repeated key. Valid until the batch is cleared.
    /// </summary>
    public ReadOnlyMemory<StoredProperty> SystemProperties { get; set; }

    /// <summary>
    /// The fields that the properties section of a message sets, each once. A record does not have them apart: they are among the
    /// <see cref="SystemProperties"/>. Valid as long as those.
    /// </summary>
    public ReadOnlyMemory<StoredProperty> Fields { get; set; }

    /// <summary>Whether an annotation had a key that cannot be used. It is not among the <see cref="SystemProperties"/>.</summary>
    public bool HasUnusableAnnotationKey { get; set; }

    /// <summary><c>Properties</c>, in the order stored, with every repeated key.</summary>
    public StoredProperty[] Properties { get; set; } = [];

    /// <summary>Whether an application property had a key that cannot be used. It is not among the <see cref="Properties"/>.</summary>
    public bool HasUnusablePropertyKey { get; set; }

    /// <summary><c>Body</c>. Null is a null body, which is not the same as an empty one.</summary>
    public ReadOnlyMemory<byte>? Body { get; set; }

    /// <summary>Lets go of all values, so that an object that waits for its next use keeps none of them in memory.</summary>
    public void Forget()
    {
        Offset = "";
        EnqueuedTimeUtc = default;
        SystemProperties = default;
        Fields = default;
        HasUnusableAnnotationKey = false;
        Properties = [];
        HasUnusablePropertyKey = false;
        Body = null;
    }
}
