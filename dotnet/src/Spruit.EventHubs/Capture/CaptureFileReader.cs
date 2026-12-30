using System.Diagnostics.CodeAnalysis;
using Spruit.EventHubs.Events;
using Spruit.EventHubs.Reading;

namespace Spruit.EventHubs.Capture;

/// <summary>Reads the events of one file, block after block, from its first byte. For one caller at a time.</summary>
internal sealed class CaptureFileReader
{
    /// <summary>The whole file, if it is in memory. The bytes of one that arrives in pieces belong to whoever brings them.</summary>
    private readonly CaptureWindow _file;
    private readonly CaptureBlockReader _reader;
    private readonly ReadState _state;
    private EventError? _fault;

    /// <summary>Reads the header. The read goes on with <paramref name="state"/>, which it may have from an earlier file.</summary>
    /// <exception cref="CaptureFormatException">
    /// The header is damaged or goes over a limit, or has a schema or a codec that Spruit does not read.
    /// </exception>
    public CaptureFileReader(ReadOnlyMemory<byte> file, CaptureLimits limits, ReadState state)
        : this(CaptureWindow.Whole(file), limits, state) => _file = CaptureWindow.Whole(file);

    /// <summary>
    /// The same for a file that arrives in pieces. The window holds the header, and <see cref="ReadBlock(in CaptureWindow)"/> is
    /// given another one for each block.
    /// </summary>
    /// <exception cref="CaptureFormatException">
    /// The header is damaged or goes over a limit, or has a schema or a codec that Spruit does not read.
    /// </exception>
    public CaptureFileReader(in CaptureWindow file, CaptureLimits limits, ReadState state)
    {
        _state = state;
        CaptureHeader header = CaptureHeader.Read(file, limits);
        if (header.Codec is CaptureCodec.Null)
        {
            // The files behind it are most likely the same, and would never use the buffer again.
            state.Inflater.Release();
        }
        _reader = new CaptureBlockReader(header, CaptureSchemaText.Identify(header), limits, state.Inflater);
    }

    /// <summary>The framing of the blocks, to ask what it needs of a file that arrives in pieces.</summary>
    public CaptureBlocks Blocks => _reader.Blocks;

    /// <summary>Where the block that was read last starts in the file.</summary>
    public long BlockOffset => _reader.BlockOffset;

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

    private long? Last => _state.Resolver.LastGiven;

    /// <summary>
    /// Reads the next block into <see cref="Events"/>, in place of what was there. False means the end of the file. After the
    /// caller has given the events out, it asks <see cref="ThrowIfAtFault"/> before it goes on.
    /// </summary>
    /// <exception cref="CaptureFormatException">The block is damaged or goes over a limit. None of its events comes out.</exception>
    public bool ReadBlock() => ReadBlock(_file);

    /// <summary>The same with a window that holds what <see cref="Blocks"/> asked for.</summary>
    /// <exception cref="CaptureFormatException">As above.</exception>
    public bool ReadBlock(in CaptureWindow file)
    {
        if (!ReadStored(file))
        {
            return false;
        }
        Resolve(first: 0);
        return true;
    }

    /// <summary>
    /// Lets go of the events of the block that was read last, so that they are not held while the next one is read from a disk. An
    /// event that a program has kept stays as it is. If one of them cannot be used, that has to be reported first.
    /// </summary>
    public void LetGo()
    {
        _state.StartBlock();
        // The next block sets its own limit.
        _state.Stored.Clear(maxBytes: 0);
    }

    /// <summary>
    /// Reads the next block and leaves its events in the state as they are stored, for a search. It can have none. False means
    /// the end of the file.
    /// </summary>
    /// <exception cref="CaptureFormatException">The block is damaged or goes over a limit.</exception>
    public bool ReadStored() => ReadStored(_file);

    /// <summary>The same with a window that holds what <see cref="Blocks"/> asked for.</summary>
    /// <exception cref="CaptureFormatException">The block is damaged or goes over a limit.</exception>
    public bool ReadStored(in CaptureWindow file)
    {
        // First, so that the events of the block before can be collected while this one is decoded.
        _state.StartBlock();
        try
        {
            if (!_reader.ReadBlock(file, _state.Stored))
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
        return true;
    }

    /// <summary>
    /// Works out what the stored events of the block mean, from the one at <paramref name="first"/> on, and puts them into
    /// <see cref="Events"/>.
    /// </summary>
    public void Resolve(int first) => _fault = _state.Resolver.ResolveBlock(_state.Stored.Events, Events, first);

    /// <summary>Ends the read if the block has an event that cannot be used. The good ones before it have come out.</summary>
    /// <exception cref="CaptureFormatException">It has one.</exception>
    public void ThrowIfAtFault()
    {
        if (_fault is EventError fault)
        {
            ThrowUnusable(fault.Fault, fault.Place);
        }
    }

    /// <summary>Ends the read because of the stored event at <paramref name="place"/> in the block.</summary>
    /// <exception cref="CaptureFormatException">Always.</exception>
    [DoesNotReturn]
    public void ThrowUnusable(EventFault fault, int place) => throw Unusable(fault, place);

    /// <summary>The error for the stored event at <paramref name="place"/> in the block.</summary>
    public CaptureFormatException Unusable(EventFault fault, int place)
    {
        long number = _state.Stored.Events[place].SequenceNumber;
        return CaptureFormatException.OfEvent(ErrorOf(fault), BlockOffset, place, number, Last);
    }

    /// <summary>The public name of what is wrong with an event.</summary>
    public static CaptureError ErrorOf(EventFault fault) =>
        fault switch
        {
            EventFault.SequenceNumberNotRising => CaptureError.SequenceNumberNotRising,
            EventFault.EnqueuedTimeUnusable => CaptureError.EnqueuedTimeUnusable,
            _ => CaptureError.OffsetUnusable,
        };
}
