using Spruit.EventHubs.Events;
using Spruit.EventHubs.Reading;

namespace Spruit.EventHubs.Capture;

/// <summary>Reads the events of one file, block after block, from its first byte. For one caller at a time.</summary>
internal sealed class CaptureFileReader
{
    private readonly CaptureBlockReader _reader;
    private readonly ReadState _state;
    private EventError? _fault;

    /// <summary>Reads the header. The read goes on with <paramref name="state"/>, which it may have from an earlier file.</summary>
    /// <exception cref="CaptureFormatException">
    /// The header is damaged or goes over a limit, or has a schema or a codec that Spruit does not read.
    /// </exception>
    public CaptureFileReader(ReadOnlyMemory<byte> file, CaptureLimits limits, ReadState state)
    {
        _state = state;
        CaptureHeader header = CaptureHeader.Read(file.Span, limits);
        if (header.Codec is CaptureCodec.Null)
        {
            // The files behind it are most likely the same, and would never use the buffer again.
            state.Inflater.Release();
        }
        _reader = new CaptureBlockReader(file, header, CaptureSchemaText.Identify(header), limits, state.Inflater);
    }

    /// <summary>The events of the block that was read last, up to one that cannot be used.</summary>
    public List<EventHubsEvent> Events => _state.Events;

    /// <summary>
    /// The number of the first event of the block that was read last, whether it can be used or not, and where it is, or null
    /// if its time cannot be used. Null for a block without events.
    /// </summary>
    public (long Number, EventPosition? Position)? First
    {
        get
        {
            if (Events.Count > 0)
            {
                EventHubsEvent first = Events[0];
                return (first.SequenceNumber, new EventPosition(first.SequenceNumber, first.EnqueuedTime));
            }
            return _fault is EventError fault ? (fault.SequenceNumber, fault.Position) : null;
        }
    }

    private long? Last => _state.Resolver.Last?.SequenceNumber;

    /// <summary>
    /// Reads the next block into <see cref="Events"/>, in place of what was there. False means the end of the file. After the
    /// caller has given the events out, it asks <see cref="ThrowIfAtFault"/> before it goes on.
    /// </summary>
    /// <exception cref="CaptureFormatException">The block is damaged or goes over a limit. None of its events comes out.</exception>
    public bool ReadBlock()
    {
        // First, so that the events of the block before can be collected while this one is decoded.
        _state.StartBlock();
        try
        {
            if (!_reader.ReadBlock(_state.Stored))
            {
                return false;
            }
        }
        catch (CaptureFormatException fault)
        {
            fault.SetLast(Last);
            throw;
        }
        _state.CountBlock();
        _fault = _state.Resolver.ResolveBlock(_state.Stored.Events, Events);
        return true;
    }

    /// <summary>Ends the read if the block has an event that cannot be used. The good ones before it have come out.</summary>
    /// <exception cref="CaptureFormatException">It has one.</exception>
    public void ThrowIfAtFault()
    {
        if (_fault is not EventError fault)
        {
            return;
        }
        CaptureError error = fault.Fault switch
        {
            EventFault.SequenceNumberNotRising => CaptureError.SequenceNumberNotRising,
            EventFault.EnqueuedTimeUnusable => CaptureError.EnqueuedTimeUnusable,
            _ => CaptureError.OffsetUnusable,
        };
        CaptureFormatException.ThrowEvent(error, _reader.BlockOffset, fault.Place, fault.SequenceNumber, Last);
    }
}
