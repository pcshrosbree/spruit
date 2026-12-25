using Spruit.EventHubs.Events;

namespace Spruit.EventHubs.Capture;

/// <summary>Reads the events of one file, block after block, from its first byte. For one caller at a time.</summary>
internal sealed class CaptureFileReader
{
    private readonly CaptureBlockReader _reader;
    private readonly CaptureBatch _batch = new();
    private readonly EventResolver _resolver = new();
    private EventError? _fault;
    private long? _last;

    /// <summary>Reads the header.</summary>
    /// <exception cref="CaptureFormatException">
    /// The header is damaged or goes over a limit, or has a schema or a codec that Spruit does not read.
    /// </exception>
    public CaptureFileReader(ReadOnlyMemory<byte> file, CaptureLimits limits)
    {
        CaptureHeader header = CaptureHeader.Read(file.Span, limits);
        _reader = new CaptureBlockReader(file, header, CaptureSchemaText.Identify(header), limits);
    }

    /// <summary>The events of the block that was read last, up to one that cannot be used.</summary>
    public List<EventHubsEvent> Events { get; } = [];

    /// <summary>
    /// Reads the next block into <see cref="Events"/>, in place of what was there. False means the end of the file. After the
    /// caller has given the events out, it asks <see cref="ThrowIfAtFault"/> before it goes on.
    /// </summary>
    /// <exception cref="CaptureFormatException">The block is damaged or goes over a limit. None of its events comes out.</exception>
    public bool ReadBlock()
    {
        // First, so that the events of the block before can be collected while this one is decoded.
        Events.Clear();
        try
        {
            if (!_reader.ReadBlock(_batch))
            {
                return false;
            }
        }
        catch (CaptureFormatException fault)
        {
            fault.SetLast(_last);
            throw;
        }
        _fault = _resolver.ResolveBlock(_batch.Events, Events);
        if (Events.Count > 0)
        {
            _last = Events[^1].SequenceNumber;
        }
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
        CaptureFormatException.ThrowEvent(error, _reader.BlockOffset, fault.Place, fault.SequenceNumber, _last);
    }
}
