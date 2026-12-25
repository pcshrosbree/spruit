using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using CsCheck;
using Spruit.EventHubs.Capture;
using static Spruit.EventHubs.Tests.Capture.AvroBytes;

namespace Spruit.EventHubs.Tests.Capture;

/// <summary>How a property map is cut into blocks.</summary>
internal enum MapForm
{
    /// <summary>One block, without its size.</summary>
    Plain,

    /// <summary>One block, with its size.</summary>
    WithSize,

    /// <summary>A block for each entry, every other one with its size.</summary>
    Split,
}

/// <summary>Makes stored events, writes them as records, and writes them down in the form of the shared cases.</summary>
internal static class StoredEvents
{
    /// <summary>Characters of one to four bytes in UTF-8.</summary>
    private static readonly string[] s_pieces = ["a", "b", "\0", "\u00E9", "\u20AC", "\U0001F600"];

    /// <summary>The six smallest fields: a zero, two empty texts, two maps that end at once, and a null body.</summary>
    public static byte[] Smallest => new byte[6];

    public static StoredProperty Long(string key, long value) => new(key, BorrowedValue.OfLong(value));

    public static StoredProperty Null(string key) => new(key, BorrowedValue.Null);

    /// <summary>An event with something in every field. Its properties have every type that the documented schema allows.</summary>
    public static StoredEvent Sample(
        long sequenceNumber,
        StoredProperty[]? systemProperties = null,
        StoredProperty[]? properties = null
    ) =>
        new()
        {
            SequenceNumber = sequenceNumber,
            Offset = "100",
            EnqueuedTimeUtc = "12/17/2026 10:21:14 PM"u8.ToArray(),
            SystemProperties = systemProperties ?? [Long("x-opt-enqueued-time", 1_797_546_074_123)],
            Properties = properties
                ??
                [
                    new StoredProperty("text", BorrowedValue.OfText("\u00E9"u8)),
                    new StoredProperty("bytes", BorrowedValue.OfBytes([0, 0xFF])),
                    new StoredProperty("double", BorrowedValue.OfDouble(-0.0)),
                ],
            Body = new ReadOnlyMemory<byte>("hello"u8.ToArray()),
        };

    public static byte[] Record(StoredEvent stored, MapForm form = MapForm.Plain) =>
        [
            .. AvroBytes.Long(stored.SequenceNumber),
            .. Text(stored.Offset),
            .. Sized(stored.EnqueuedTimeUtc.ToArray()),
            .. Map(stored.SystemProperties.ToArray(), form),
            .. Map(stored.Properties, form),
            .. stored.Body is ReadOnlyMemory<byte> body
                ? [.. AvroBytes.Long(1), .. Sized(body.ToArray())]
                : new byte[1],
        ];

    /// <summary>The events in the form of the shared cases, which two lists of events are compared by.</summary>
    public static string Written(IEnumerable<StoredEvent> events) =>
        new JsonArray([.. events.Select(Written)]).ToJsonString();

    /// <summary>
    /// Any event of the observed schema. Keys are short, so that some come twice. A double is any 64 bits, every NaN
    /// included.
    /// </summary>
    public static Gen<StoredEvent> Any { get; } =
        Gen.Select(
            Gen.Long,
            AnyText(6),
            AnyText(6),
            AnyProperty(4).Array[0, 3],
            AnyProperty(5).Array[0, 3],
            Gen.Select(Gen.Bool, Gen.Byte.Array[0, 64]),
            (sequenceNumber, offset, time, system, properties, body) =>
                new StoredEvent
                {
                    SequenceNumber = sequenceNumber,
                    Offset = offset,
                    EnqueuedTimeUtc = Encoding.UTF8.GetBytes(time),
                    SystemProperties = system,
                    Properties = properties,
                    Body = body.Item1 ? new ReadOnlyMemory<byte>(body.Item2) : null,
                }
        );

    /// <summary>The types in the order of the schema's union (CAP-10), which is not that of the enum.</summary>
    private static readonly PropertyKind[] s_union =
    [
        PropertyKind.Long,
        PropertyKind.Double,
        PropertyKind.String,
        PropertyKind.Bytes,
        PropertyKind.Null,
    ];

    private static Gen<string> AnyText(int longest) =>
        Gen.Int[0, s_pieces.Length - 1].Select(index => s_pieces[index]).Array[0, longest].Select(string.Concat);

    private static Gen<StoredProperty> AnyProperty(int kinds) =>
        Gen.Select(
            AnyText(2),
            Gen.Int[0, kinds - 1],
            Gen.Long,
            AnyText(8),
            Gen.Byte.Array[0, 8],
            (key, kind, bits, text, bytes) =>
                new StoredProperty(
                    key,
                    s_union[kind] switch
                    {
                        PropertyKind.Long => BorrowedValue.OfLong(bits),
                        PropertyKind.Double => BorrowedValue.OfDouble(BitConverter.Int64BitsToDouble(bits)),
                        PropertyKind.String => BorrowedValue.OfText(Encoding.UTF8.GetBytes(text)),
                        PropertyKind.Bytes => BorrowedValue.OfBytes(bytes),
                        _ => BorrowedValue.Null,
                    }
                )
        );

    private static byte[] Text(string text) => Sized(Encoding.UTF8.GetBytes(text));

    private static byte[] Map(StoredProperty[] properties, MapForm form)
    {
        byte[][] entries = [.. properties.Select(Property)];
        byte[] all = [.. entries.SelectMany(entry => entry)];
        byte[] blocks = form switch
        {
            _ when entries.Length == 0 => [],
            MapForm.Plain => [.. AvroBytes.Long(entries.Length), .. all],
            MapForm.WithSize => BlockOfSize(entries.Length, all.Length, all),
            _ =>
            [
                .. entries.SelectMany(
                    (entry, index) =>
                        index % 2 == 0 ? BlockOfSize(1, entry.Length, entry) : [.. AvroBytes.Long(1), .. entry]
                ),
            ],
        };
        return [.. blocks, End];
    }

    private static byte[] Property(StoredProperty property)
    {
        byte[] value = property.Kind switch
        {
            PropertyKind.Long => AvroBytes.Long(property.Long),
            PropertyKind.Double => BitConverter.GetBytes(property.Double),
            PropertyKind.String => Text(property.Text),
            PropertyKind.Bytes => Sized(property.Bytes.ToArray()),
            _ => [],
        };
        return [.. Text(property.Key), .. AvroBytes.Long(Array.IndexOf(s_union, property.Kind)), .. value];
    }

    /// <summary>One event in the form of the shared cases. It stays as it is when the batch is used again.</summary>
    public static JsonNode Written(StoredEvent stored) =>
        new JsonObject
        {
            ["seq"] = stored.SequenceNumber,
            ["offset"] = stored.Offset,
            ["enqueued_time_utc"] = Encoding.UTF8.GetString(stored.EnqueuedTimeUtc.Span),
            ["system_properties"] = new JsonArray([.. stored.SystemProperties.ToArray().Select(Written)]),
            ["properties"] = new JsonArray([.. stored.Properties.Select(Written)]),
            ["body"] = stored.Body is ReadOnlyMemory<byte> body ? Convert.ToHexStringLower(body.Span) : null,
        };

    private static JsonNode Written(StoredProperty property)
    {
        (string kind, JsonNode? value) = property.Kind switch
        {
            PropertyKind.Long => ("long", (JsonNode?)property.Long),
            PropertyKind.Double => (
                "double",
                BitConverter.DoubleToUInt64Bits(property.Double).ToString("x16", CultureInfo.InvariantCulture)
            ),
            PropertyKind.String => ("string", property.Text),
            PropertyKind.Bytes => ("bytes", Convert.ToHexStringLower(property.Bytes.Span)),
            _ => ("null", null),
        };
        return new JsonArray(property.Key, new JsonObject { [kind] = value });
    }
}
