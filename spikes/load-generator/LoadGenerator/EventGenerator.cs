using System.Buffers.Binary;

namespace Spruit.Spikes.LoadGenerator;

/// <summary>One generated event: a body and its application properties, in a fixed order.</summary>
internal sealed record GeneratedEvent(long Index, byte[] Body, IReadOnlyList<KeyValuePair<string, object>> Properties);

/// <summary>
/// The load generator's events. Each is a pure function of the seed, its index and the body size,
/// so the same three give byte-identical events on any machine and runtime, and any event can be
/// rebuilt alone. The rule is versioned: change <see cref="RuleVersion"/> with any change to what it
/// produces.
/// </summary>
/// <remarks>
/// Each event has a body of the size asked for and ten application properties of types the .NET SDK sends
/// as plain AMQP values: no map, list or array, since <c>Azure.Messaging.EventHubs</c> 5.12.2
/// throws on a map-valued property it receives. The values come from SplitMix64, written out
/// here, because <see cref="Random"/>'s sequence for a seed is not promised across runtimes.
/// The timestamp is a UTC <see cref="DateTime"/>, which the SDK sends as an AMQP timestamp; a
/// <see cref="DateTimeOffset"/> would go as a described type, which Capture replaces with error
/// text. It is a whole millisecond, AMQP's resolution, so it reads back unchanged.
/// The body is drawn first, so an index's properties differ from one body size to another.
/// </remarks>
internal static class EventGenerator
{
    /// <summary>The version of the generation rule, recorded in the manifest.</summary>
    public const int RuleVersion = 2;

    /// <summary>The body size when none is asked for.</summary>
    public const int DefaultBodyBytes = 1024;

    /// <summary>The largest body: with the properties and AMQP's framing, about the most a 1 MB event limit leaves room for.</summary>
    public const int LargestBodyBytes = 1_000_000;

    /// <summary>The smallest body, and the step between sizes: a body is written eight bytes at a time.</summary>
    public const int SmallestBodyBytes = 8;

    public const string IndexProperty = "spruit-index";

    public const string SeedProperty = "spruit-seed";

    // 2000-01-01 and 2030-01-01 in milliseconds since the Unix epoch.
    private const long EarliestTime = 946_684_800_000L;
    private const long TimeSpanMilliseconds = 946_771_200_000L;

    private const string Letters = "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789";

    /// <summary>True for a body size the rule can generate: a multiple of <see cref="SmallestBodyBytes"/> up to <see cref="LargestBodyBytes"/>.</summary>
    public static bool IsBodySize(long bodyBytes) =>
        bodyBytes is >= SmallestBodyBytes and <= LargestBodyBytes && bodyBytes % SmallestBodyBytes == 0;

    public static GeneratedEvent Generate(long seed, long index, int bodyBytes = DefaultBodyBytes)
    {
        if (!IsBodySize(bodyBytes))
        {
            throw new ArgumentOutOfRangeException(
                nameof(bodyBytes),
                bodyBytes,
                "not a body size the rule can generate"
            );
        }
        ArgumentOutOfRangeException.ThrowIfNegative(index);
        var rng = new SplitMix64(SplitMix64.Mix((ulong)seed) ^ SplitMix64.Mix(((ulong)index) + SplitMix64.Gamma));

        var body = new byte[bodyBytes];
        for (int i = 0; i < body.Length; i += 8)
        {
            BinaryPrimitives.WriteUInt64LittleEndian(body.AsSpan(i), rng.Next());
        }

        char[] text = new char[16 + (int)(rng.Next() % 17)];
        for (int i = 0; i < text.Length; i++)
        {
            text[i] = Letters[(int)(rng.Next() % (ulong)Letters.Length)];
        }

        Span<byte> guidBytes = stackalloc byte[16];
        BinaryPrimitives.WriteUInt64LittleEndian(guidBytes, rng.Next());
        BinaryPrimitives.WriteUInt64LittleEndian(guidBytes[8..], rng.Next());

        var bytes = new byte[16];
        BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(), rng.Next());
        BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(8), rng.Next());

        // A finite double in [-500000, 500000): 53 random bits scaled.
        double real = ((rng.Next() >> 11) * (1.0 / (1UL << 53)) * 1_000_000.0) - 500_000.0;
        long millis = EarliestTime + (long)(rng.Next() % (ulong)TimeSpanMilliseconds);

        var properties = new KeyValuePair<string, object>[]
        {
            new(IndexProperty, index),
            new(SeedProperty, seed),
            new("p-string", new string(text)),
            new("p-int", (int)rng.Next()),
            new("p-long", (long)rng.Next()),
            new("p-double", real),
            new("p-bool", (rng.Next() & 1) == 1),
            new("p-guid", new Guid(guidBytes)),
            new("p-time", DateTime.UnixEpoch.AddMilliseconds(millis)),
            new("p-bytes", bytes),
        };
        return new GeneratedEvent(index, body, properties);
    }
}

/// <summary>SplitMix64, written out so that a seed gives the same sequence on every runtime.</summary>
internal struct SplitMix64(ulong state)
{
    public const ulong Gamma = 0x9E3779B97F4A7C15UL;

    private ulong _state = state;

    public ulong Next()
    {
        _state += Gamma;
        return Mix(_state);
    }

    public static ulong Mix(ulong z)
    {
        z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
        z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
        return z ^ (z >> 31);
    }
}
