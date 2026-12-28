using System.Runtime.InteropServices;
using System.Text;
using Spruit.EventHubs.Events;

namespace Spruit.EventHubs.Live;

/// <summary>
/// The three annotations that say which event a message is. The reader needs all of them for its checks (EVENT-4, EVENT-5). One that is
/// missing, of another type, or there more than once is null.
/// </summary>
[StructLayout(LayoutKind.Auto)]
internal struct HubFields
{
    /// <summary>The annotation with the time.</summary>
    public const string EnqueuedTimeKey = "x-opt-enqueued-time";

    private const string SequenceNumberKey = "x-opt-sequence-number";
    private const string OffsetKey = "x-opt-offset";

    private bool _hasNumber;
    private bool _hasTime;
    private bool _hasOffset;

    /// <summary><c>x-opt-sequence-number</c>, a <c>long</c>.</summary>
    public long? SequenceNumber { get; private set; }

    /// <summary><c>x-opt-enqueued-time</c>, a time in the years 1 to 9999.</summary>
    public DateTimeOffset? EnqueuedTime { get; private set; }

    /// <summary><c>x-opt-offset</c>, a string that is not empty.</summary>
    public string? Offset { get; private set; }

    /// <summary>What is wrong, if one of them cannot be used: the first in the order number, time, offset.</summary>
    public readonly LiveFault? Fault =>
        SequenceNumber is null ? LiveFault.SequenceNumberUnusable
        : EnqueuedTime is null ? LiveFault.EnqueuedTimeUnusable
        : Offset is null ? LiveFault.OffsetUnusable
        : null;

    /// <summary>Whether this is the name of the number or of the offset. A record has these two outside its annotations.</summary>
    public static bool IsNumberOrOffset(ReadOnlySpan<byte> key) =>
        Ascii.Equals(key, SequenceNumberKey) || Ascii.Equals(key, OffsetKey);

    /// <summary>Whether this is the name of one of the three.</summary>
    public static bool IsOneOfThem(ReadOnlySpan<byte> key) =>
        IsNumberOrOffset(key) || Ascii.Equals(key, EnqueuedTimeKey);

    /// <summary>Takes the annotation in, if it is one of the three. False for any other.</summary>
    public bool TryTake(string key, in AmqpValue value)
    {
        switch (key)
        {
            case SequenceNumberKey:
                SequenceNumber = !_hasNumber && value.Kind is AmqpKind.Long ? value.Bits : null;
                _hasNumber = true;
                return true;
            case EnqueuedTimeKey:
                EnqueuedTime =
                    !_hasTime && value.Kind is AmqpKind.Timestamp ? UtcTime.FromMilliseconds(value.Bits) : null;
                _hasTime = true;
                return true;
            case OffsetKey:
                Offset =
                    !_hasOffset && value is { Kind: AmqpKind.String, Bytes.IsEmpty: false }
                        ? Encoding.UTF8.GetString(value.Bytes)
                        : null;
                _hasOffset = true;
                return true;
            default:
                return false;
        }
    }
}
