using System.Buffers.Binary;
using System.Text;
using CsCheck;
using Spruit.Envelopes.Checking;

namespace Spruit.Envelopes.Tests.Checking;

/// <summary>What is in an event, in a form that a test can keep, change and compare part by part.</summary>
internal sealed record EventParts
{
    /// <summary>Names and texts that begin each other, or that UTF-16 puts in another order.</summary>
    private static readonly string[] s_texts = ["", "a", "ab", "b", "bc", "c", "\uFF5E", "\U0001F600"];

    private static readonly Gen<ContentValue> s_value = Gen.OneOf(
        Gen.Const(default(ContentValue)),
        OneOf(s_texts).Select(ContentValue.FromText),
        OneOf(s_texts).Select(text => ContentValue.FromBytes(Encoding.UTF8.GetBytes(text))),
        OneOf(0L, 1L, -1L).Select(ContentValue.FromLong),
        OneOf(0L, 1L, -1L).Select(bits => ContentValue.FromDouble(BitConverter.Int64BitsToDouble(bits))),
        OneOf(-1L, 0L, 1L).Select(ms => ContentValue.FromTime(DateTimeOffset.FromUnixTimeMilliseconds(ms)))
    );

    private static readonly Gen<NamedValue[]> s_group = Gen.Select(OneOf(s_texts), s_value)
        .Array[0, 3]
        .Select(pairs =>
            pairs
                .DistinctBy(pair => pair.Item1, StringComparer.Ordinal)
                .Select(pair => new NamedValue(pair.Item1, pair.Item2))
        )
        .Select(values => values.ToArray());

    /// <summary>Events with little in them, so that two of them are often almost the same.</summary>
    internal static Gen<EventParts> Any { get; } =
        Gen.Select(
            OneOf<string?>([null, .. s_texts]),
            s_group,
            s_group,
            s_group,
            OneOf<string?>([null, .. s_texts]),
            (key, fields, properties, annotations, body) =>
                new EventParts
                {
                    PartitionKey = key,
                    Fields = fields,
                    Properties = properties,
                    Annotations = annotations,
                    Body = body is null ? null : Encoding.UTF8.GetBytes(body),
                }
        );

    internal string? PartitionKey { get; init; }

    internal NamedValue[] Fields { get; init; } = [];

    internal NamedValue[] Properties { get; init; } = [];

    internal NamedValue[] Annotations { get; init; } = [];

    internal byte[]? Body { get; init; } = [];

    internal DroppedValues Dropped { get; init; } = DroppedValues.None;

    /// <summary>The parts as the check gets them.</summary>
    internal EventContent Content =>
        new()
        {
            PartitionKey = PartitionKey,
            Fields = Fields,
            Properties = Properties,
            Annotations = Annotations,
            HasBody = Body is not null,
            Body = Body,
            Dropped = Dropped,
        };

    internal static EventParts WithBody(int content) => new() { Body = BitConverter.GetBytes(content) };

    private static Gen<T> OneOf<T>(params T[] all) => Gen.Int[0, all.Length - 1].Select(i => all[i]);

    /// <summary>EVENT-16, part by part. The order of names doesn't count.</summary>
    internal bool IsSameAs(EventParts other) =>
        string.Equals(PartitionKey, other.PartitionKey, StringComparison.Ordinal)
        && AreSame(Fields, other.Fields)
        && AreSame(Properties, other.Properties)
        && AreSame(Annotations, other.Annotations)
        && Body is null == other.Body is null
        && Body.AsSpan().SequenceEqual(other.Body);

    /// <summary>The form of CHECK-14, worked out in another way than in the library: with whole arrays, and names sorted as bytes.</summary>
    internal byte[] SlowForm(string run, long number)
    {
        List<byte> form = [.. Convert.FromHexString(run), .. Number(number)];
        form.AddRange(PartitionKey is null ? [0] : [1, .. Text(PartitionKey)]);
        foreach (NamedValue[] group in (NamedValue[][])[Fields, Properties, Annotations])
        {
            form.AddRange(Number(group.Length));
            foreach (
                NamedValue one in group.OrderBy(
                    one => Convert.ToHexString(Encoding.UTF8.GetBytes(one.Name)),
                    StringComparer.Ordinal
                )
            )
            {
                form.AddRange([.. Text(one.Name), (byte)one.Value.Kind, .. Value(one.Value)]);
            }
        }
        form.AddRange(Body is null ? [0] : [1, .. Number(Body.Length), .. Body]);
        return [.. form];
    }

    private static byte[] Value(ContentValue value) =>
        value.Kind switch
        {
            ContentKind.Null => [],
            ContentKind.Text => Text(value.Text ?? ""),
            ContentKind.Bytes => [.. Number(value.Bytes.Length), .. value.Bytes.Span],
            ContentKind.Time => Number(new DateTimeOffset(value.Number, TimeSpan.Zero).ToUnixTimeMilliseconds()),
            _ => Number(value.Number),
        };

    private static byte[] Text(string text)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(text);
        return [.. Number(bytes.Length), .. bytes];
    }

    private static byte[] Number(long number)
    {
        byte[] bytes = new byte[sizeof(long)];
        BinaryPrimitives.WriteInt64BigEndian(bytes, number);
        return bytes;
    }

    private static bool AreSame(NamedValue[] one, NamedValue[] other) =>
        one.Length == other.Length
        && one.All(value =>
            other.Any(another =>
                string.Equals(value.Name, another.Name, StringComparison.Ordinal) && AreSame(value.Value, another.Value)
            )
        );

    private static bool AreSame(ContentValue one, ContentValue other) =>
        one.Kind == other.Kind
        && one.Number == other.Number
        && string.Equals(one.Text, other.Text, StringComparison.Ordinal)
        && one.Bytes.Span.SequenceEqual(other.Bytes.Span);
}
