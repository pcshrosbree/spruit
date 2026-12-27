using System.Buffers.Binary;
using System.Globalization;
using Shouldly;
using Spruit.EventHubs.Events;
using Spruit.EventHubs.Live;
using static Spruit.EventHubs.Tests.Live.AmqpBytes;

namespace Spruit.EventHubs.Tests.Live;

/// <summary>Whole messages for the tests, and what comes of them in a form that a test can write down.</summary>
internal static class LiveMessages
{
    /// <summary>The time of every event here.</summary>
    public const long Time = 1_797_546_074_123;

    public const int MostEntries = 20;

    public static byte[] Number(long number) => [0x81, .. Eight(number)];

    public static byte[] Timestamp(long milliseconds) => [0x83, .. Eight(milliseconds)];

    public static byte[] Eight(long number)
    {
        byte[] bytes = new byte[8];
        BinaryPrimitives.WriteInt64BigEndian(bytes, number);
        return bytes;
    }

    /// <summary>The hub's three annotations, for the event with this number.</summary>
    public static byte[][] HubsOwn(long number = 7) =>
        [
            Symbol("x-opt-sequence-number"),
            Number(number),
            Symbol("x-opt-offset"),
            Text("100"),
            Symbol("x-opt-enqueued-time"),
            Timestamp(Time),
        ];

    /// <summary>The annotations section: the hub's own, and these keys and values after them.</summary>
    public static byte[] Annotations(params byte[][] more) => Section(0x72, LongMap([.. HubsOwn(), .. more]));

    public static byte[] Fields(params byte[][] values) => Section(0x73, LongList(values));

    public static byte[] Properties(params byte[][] keysAndValues) => Section(0x74, LongMap(keysAndValues));

    /// <summary>Reads the message in a read of its own.</summary>
    public static LiveReading Read(params byte[][] sections) =>
        new LiveEventReader(new EventResolver(), MostEntries).Read([.. sections.SelectMany(section => section)]);

    /// <summary>Reads the message, which has to give an event.</summary>
    public static EventHubsEvent ReadEvent(params byte[][] sections)
    {
        LiveReading reading = Read(sections);
        reading.Error.ShouldBeNull();
        reading.Unreadable.ShouldBeNull();
        return reading.Event.ShouldNotBeNull();
    }

    /// <summary>What comes of a message that cannot be read, but says which event it is.</summary>
    public static LiveReading Unreadable(MessageError why, long number = 7) =>
        new(new UnreadableEvent(new EventPosition(number, DateTimeOffset.FromUnixTimeMilliseconds(Time)), "100", why));

    /// <summary>The value with its type: <c>long 1</c>, a double as its bits, bytes in hexadecimal digits.</summary>
    public static string Show(PropertyValue value)
    {
        if (value.TryGetLong(out long number))
        {
            return string.Create(CultureInfo.InvariantCulture, $"long {number}");
        }
        if (value.TryGetDouble(out double real))
        {
            return $"double {BitConverter.DoubleToInt64Bits(real):x16}";
        }
        if (value.TryGetString(out string? text))
        {
            return $"string {text}";
        }
        return value.TryGetBytes(out ReadOnlyMemory<byte> bytes) ? $"bytes {Convert.ToHexString(bytes.Span)}" : "null";
    }

    /// <summary>The entries, sorted by their keys.</summary>
    public static string[] Show(EventProperties entries) =>
        [.. entries.Select(entry => $"{entry.Key}: {Show(entry.Value)}").Order(StringComparer.Ordinal)];

    /// <summary>The dropped keys, sorted. One without a name is <c>-</c>.</summary>
    public static string[] ShowDropped(EventHubsEvent found) =>
        [.. found.Dropped.Select(key => $"{key.Place} {key.Key ?? "-"}").Order(StringComparer.Ordinal)];
}
