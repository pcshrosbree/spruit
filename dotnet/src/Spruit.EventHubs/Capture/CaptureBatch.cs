using System.Text;

namespace Spruit.EventHubs.Capture;

/// <summary>
/// The stored events of one block. An event becomes part of the batch when it is ended; one that is not is dropped when the
/// next one starts. For one caller at a time.
/// </summary>
/// <remarks>
/// What a program can get of an event has memory of its own (decision 0036). The rest, and the stored events themselves, are
/// used again for the next block.
/// </remarks>
internal sealed class CaptureBatch
{
    /// <summary>What an event counts towards the limit, besides its values. The same in Rust.</summary>
    public const int EventCharge = 96;

    /// <summary>What a property counts towards the limit, besides its key and value. The same in Rust.</summary>
    public const int PropertyCharge = 40;

    private readonly List<StoredEvent> _events = [];

    /// <summary>Every event object made so far. The first of them are those in <see cref="_events"/>.</summary>
    private readonly List<StoredEvent> _made = [];
    private readonly PieceBuffer<StoredProperty> _systemProperties = new();
    private readonly PieceBuffer<byte> _enqueuedTimesUtc = new();
    private readonly List<StoredProperty> _properties = [];

    /// <summary>The limit. Zero, so nothing, until <see cref="Clear"/> sets it.</summary>
    private long _maxBytes;

    /// <summary>What counts towards the limit so far. An event that is not ended still counts.</summary>
    private long _held;
    private int _place;
    private long _sequenceNumber;
    private string _offset = "";

    /// <summary>
    /// The events, in the order stored. Only the batch changes the list. Its type is the class and not an interface, so that
    /// a loop over it makes no call through an interface for each event.
    /// </summary>
    public List<StoredEvent> Events => _events;

    /// <summary>
    /// Empties the batch, which then refuses to grow over <paramref name="maxBytes"/>. The events that were in it are no longer
    /// valid. An offset, a body or the application properties that were taken from one are: nothing here uses their memory again.
    /// </summary>
    /// <remarks>
    /// Values count with their stored size, and each event and property with a fixed charge, so that both languages refuse
    /// the same block. What .NET really allocates is more: text takes two bytes for each character.
    /// </remarks>
    public void Clear(long maxBytes)
    {
        _maxBytes = maxBytes;
        _held = 0;
        foreach (StoredEvent stored in _events)
        {
            stored.Forget();
        }
        _events.Clear();
        ClearEvent();
        _systemProperties.Clear();
        _enqueuedTimesUtc.Clear();
    }

    /// <summary>
    /// To be called once for each block, when all of its events are there. System properties and time texts have a buffer each,
    /// and <see cref="Clear"/> gives one back if the last blocks needed far less of it. For the event objects, whoever counts the
    /// events calls <see cref="ReleaseEvents"/>. The memory for one event's application properties always stays: the limit on
    /// them bounds it.
    /// </summary>
    public void CountBlock()
    {
        _systemProperties.CountBlock();
        _enqueuedTimesUtc.CountBlock();
    }

    /// <summary>Forgets the events and gives back the memory of their objects. Allocates nothing.</summary>
    public void ReleaseEvents()
    {
        _events.Clear();
        _events.TrimExcess();
        _made.Clear();
        _made.TrimExcess();
    }

    /// <summary>Empties the batch and gives back all memory that it would use again. Allocates nothing.</summary>
    public void Release()
    {
        Clear(0);
        ReleaseEvents();
        _properties.TrimExcess();
        _systemProperties.Release();
        _enqueuedTimesUtc.Release();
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
        _enqueuedTimesUtc.Add(enqueuedTimeUtc);
    }

    /// <summary>Adds an entry to <c>SystemProperties</c>, after the ones already there.</summary>
    /// <exception cref="CaptureFormatException">The batch goes over its limit.</exception>
    public void AddSystemProperty(ReadOnlySpan<byte> key, in BorrowedValue value)
    {
        TakeRoomForProperty(key, value);
        StoredProperty property = new(SystemKeys.ToText(key), value);
        _systemProperties.Add(new ReadOnlySpan<StoredProperty>(in property));
    }

    /// <summary>Adds an entry to <c>Properties</c>, after the ones already there.</summary>
    /// <exception cref="CaptureFormatException">The batch goes over its limit.</exception>
    public void AddProperty(ReadOnlySpan<byte> key, in BorrowedValue value)
    {
        TakeRoomForProperty(key, value);
        _properties.Add(new StoredProperty(Encoding.UTF8.GetString(key), value));
    }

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
        _systemProperties.Drop();
        _enqueuedTimesUtc.Drop();
        _properties.Clear();
        _offset = "";
    }

    /// <exception cref="CaptureFormatException">The batch goes over its limit.</exception>
    private void TakeRoomForProperty(ReadOnlySpan<byte> key, in BorrowedValue value) =>
        TakeRoom((long)PropertyCharge + key.Length + value.Bytes.Length);

    private void End(ReadOnlyMemory<byte>? body)
    {
        if (_events.Count == _made.Count)
        {
            _made.Add(new StoredEvent());
        }
        StoredProperty[] properties = [.. _properties];
        StoredEvent stored = _made[_events.Count];
        // Added first, since the list can run out of memory: Clear forgets only the values of the events in it.
        _events.Add(stored);
        stored.SequenceNumber = _sequenceNumber;
        stored.Offset = _offset;
        stored.EnqueuedTimeUtc = _enqueuedTimesUtc.End();
        stored.SystemProperties = _systemProperties.End();
        stored.Properties = properties;
        stored.Body = body;
    }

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
