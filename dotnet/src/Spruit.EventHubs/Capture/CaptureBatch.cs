using System.Text;

namespace Spruit.EventHubs.Capture;

/// <summary>
/// The stored events of one block, each with memory of its own (decision 0036). An event becomes part of the batch when
/// it is ended; one that is not is dropped when the next one starts. For one caller at a time.
/// </summary>
internal sealed class CaptureBatch
{
    /// <summary>What an event counts towards the limit, besides its values. The same in Rust.</summary>
    public const int EventCharge = 96;

    /// <summary>What a property counts towards the limit, besides its key and value. The same in Rust.</summary>
    public const int PropertyCharge = 40;

    private readonly List<StoredEvent> _events = [];
    private readonly List<StoredProperty> _systemProperties = [];
    private readonly List<StoredProperty> _properties = [];

    /// <summary>The limit. Zero, so nothing, until <see cref="Clear"/> sets it.</summary>
    private long _maxBytes;

    /// <summary>What counts towards the limit so far. An event that is not ended still counts.</summary>
    private long _held;
    private int _place;
    private long _sequenceNumber;
    private string _offset = "";
    private string _enqueuedTimeUtc = "";

    /// <summary>
    /// The events, in the order stored. Only the batch changes the list. Its type is the class and not an interface, so that
    /// a loop over it makes no call through an interface for each event.
    /// </summary>
    public List<StoredEvent> Events => _events;

    /// <summary>
    /// Empties the batch, which then refuses to grow over <paramref name="maxBytes"/>. The events that were in it stay valid.
    /// </summary>
    /// <remarks>
    /// Values count with their stored size, and each event and property with a fixed charge, so that both languages refuse
    /// the same block. What .NET really allocates is more: text takes two bytes for each character.
    /// </remarks>
    public void Clear(long maxBytes)
    {
        _maxBytes = maxBytes;
        _held = 0;
        _events.Clear();
        ClearEvent();
    }

    /// <summary>
    /// Starts a new event. The two texts are UTF-8, already checked. <paramref name="place"/> is where its record starts,
    /// for the error if it goes over the limit.
    /// </summary>
    /// <exception cref="CaptureFormatException">The batch goes over its limit.</exception>
    public void StartEvent(
        int place,
        long sequenceNumber,
        ReadOnlySpan<byte> offset,
        ReadOnlySpan<byte> enqueuedTimeUtc
    )
    {
        _place = place;
        ClearEvent();
        TakeRoom((long)EventCharge + offset.Length + enqueuedTimeUtc.Length);
        _sequenceNumber = sequenceNumber;
        _offset = Encoding.UTF8.GetString(offset);
        _enqueuedTimeUtc = Encoding.UTF8.GetString(enqueuedTimeUtc);
    }

    /// <summary>Adds an entry to <c>SystemProperties</c>, after the ones already there.</summary>
    /// <exception cref="CaptureFormatException">The batch goes over its limit.</exception>
    public void AddSystemProperty(ReadOnlySpan<byte> key, in BorrowedValue value) => Add(_systemProperties, key, value);

    /// <summary>Adds an entry to <c>Properties</c>, after the ones already there.</summary>
    /// <exception cref="CaptureFormatException">The batch goes over its limit.</exception>
    public void AddProperty(ReadOnlySpan<byte> key, in BorrowedValue value) => Add(_properties, key, value);

    /// <summary>Ends the event with a null body.</summary>
    public void EndEvent() => End(null);

    /// <summary>Ends the event with this body, which can be empty.</summary>
    /// <exception cref="CaptureFormatException">The batch goes over its limit.</exception>
    public void EndEvent(ReadOnlySpan<byte> body)
    {
        TakeRoom(body.Length);
        End(new ReadOnlyMemory<byte>(body.ToArray()));
    }

    /// <summary>Forgets what an event had that was not ended, or whose values the batch no longer needs.</summary>
    private void ClearEvent()
    {
        _systemProperties.Clear();
        _properties.Clear();
        _offset = "";
        _enqueuedTimeUtc = "";
    }

    /// <exception cref="CaptureFormatException">The batch goes over its limit.</exception>
    private void Add(List<StoredProperty> properties, ReadOnlySpan<byte> key, in BorrowedValue value)
    {
        TakeRoom((long)PropertyCharge + key.Length + value.Bytes.Length);
        properties.Add(new StoredProperty(Encoding.UTF8.GetString(key), value));
    }

    private void End(ReadOnlyMemory<byte>? body) =>
        _events.Add(
            new StoredEvent
            {
                SequenceNumber = _sequenceNumber,
                Offset = _offset,
                EnqueuedTimeUtc = _enqueuedTimeUtc,
                SystemProperties = [.. _systemProperties],
                Properties = [.. _properties],
                Body = body,
            }
        );

    /// <summary>Counts <paramref name="more"/> towards the limit, before the memory for it is allocated.</summary>
    /// <exception cref="CaptureFormatException">The batch goes over its limit.</exception>
    private void TakeRoom(long more)
    {
        // The total is within the limit, so this difference is not negative.
        if (more > _maxBytes - _held)
        {
            CaptureFormatException.ThrowLimit(CaptureLimitName.BatchBytes, _maxBytes, _place, "The record");
        }
        _held += more;
    }
}
