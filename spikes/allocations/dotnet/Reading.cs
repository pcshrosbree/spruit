using Spruit.EventHubs;
using Spruit.EventHubs.Capture;
using Spruit.EventHubs.Events;

namespace Spruit.Spikes.Allocations;

/// <summary>What the steps of one pass over the file allocated on this thread, in bytes.</summary>
internal struct Steps
{
    public long Header;
    public long Schema;
    public long Construct;
    public long FirstBlock;
    public long LaterBlocks;
    public long Resolve;
    public long End;
    public long Events;
    public long Blocks;

    public readonly long Total => Header + Schema + Construct + FirstBlock + LaterBlocks + Resolve + End;
}

/// <summary>
/// Reads the file from its start to its end, as a reader does with one file after the other. What holds the state of one file is new
/// for each. The batch and the list of events are used again, or with <paramref name="fresh"/> new for each file too, as in the
/// public read.
/// </summary>
internal sealed class Reading(byte[] file, bool plant, int hold, bool fresh)
{
    private CaptureBatch _batch = new();
    private List<EventHubsEvent> _events = [];
    private readonly Queue<EventHubsEvent[]> _held = new();

    /// <summary>So that no read can be left out by the compiler.</summary>
    public long Seen { get; private set; }

    /// <summary>What the file's array takes, with its header.</summary>
    public long FileBytes => (24L + file.Length + 7) & ~7L;

    /// <summary>Called after each block, outside what the steps count.</summary>
    public Action<List<StoredEvent>, List<EventHubsEvent>>? AfterBlock { get; set; }

    public Steps Pass()
    {
        Steps steps = default;
        long at = GC.GetAllocatedBytesForCurrentThread();
        CaptureHeader header = CaptureHeader.Read(file, CaptureLimits.Default);
        steps.Header = Since(ref at);
        CaptureSchema schema = CaptureSchemaText.Identify(header);
        steps.Schema = Since(ref at);
        CaptureBlockReader reader = new(file, header, schema, CaptureLimits.Default);
        EventResolver resolver = new();
        if (fresh)
        {
            _batch = new CaptureBatch();
            _events = [];
        }
        steps.Construct = Since(ref at);
        while (reader.ReadBlock(_batch))
        {
            long read = Since(ref at);
            if (steps.Blocks == 0)
            {
                steps.FirstBlock = read;
            }
            else
            {
                steps.LaterBlocks += read;
            }
            if (resolver.ResolveBlock(_batch.Events, _events) is EventError error)
            {
                throw new InvalidDataException($"The file has a fault: {error}.");
            }
            if (plant)
            {
                Plant();
            }
            steps.Resolve += Since(ref at);
            steps.Blocks++;
            steps.Events += _events.Count;
            Consume();
            at = GC.GetAllocatedBytesForCurrentThread();
        }
        steps.End = Since(ref at);
        return steps;
    }

    private static long Since(ref long at)
    {
        long now = GC.GetAllocatedBytesForCurrentThread();
        long allocated = now - at;
        at = now;
        return allocated;
    }

    private void Plant()
    {
        for (int i = 0; i < _events.Count; i++)
        {
            GC.KeepAlive(new byte[24]);
        }
    }

    private void Consume()
    {
        foreach (EventHubsEvent found in _events)
        {
            Seen += found.SequenceNumber + found.Body.Length + found.Properties.Count;
        }
        AfterBlock?.Invoke(_batch.Events, _events);
        if (hold > 0)
        {
            _held.Enqueue([.. _events]);
            if (_held.Count > hold)
            {
                _held.Dequeue();
            }
        }
        // The resolver empties the list only when it has the next block. Until then it would keep this one in memory.
        _events.Clear();
    }
}
