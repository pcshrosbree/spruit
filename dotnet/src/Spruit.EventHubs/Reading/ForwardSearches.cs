using System.Runtime.InteropServices;
using Spruit.EventHubs.Events;

namespace Spruit.EventHubs.Reading;

/// <summary>Where a search stops in a block.</summary>
/// <param name="Place">The place of the event, from 0.</param>
/// <param name="Fault">What is wrong with it, or null if it is the one that was looked for.</param>
[StructLayout(LayoutKind.Auto)]
internal readonly record struct SearchStop(int Place, EventFault? Fault);

/// <summary>
/// Looks for the first event that was enqueued at a time or later (ITEM-19). Enqueued times can go back, so no later file rules out an earlier one,
/// and the search begins at the first.
/// </summary>
/// <param name="start">The time.</param>
internal sealed class TimeSearch(DateTimeOffset start)
{
    /// <summary>The number of the event before, in the same file. Null at its first one.</summary>
    private long? _last;

    /// <summary>The numbers have to rise inside a file, and not from one to the next.</summary>
    public void BeginFile() => _last = null;

    /// <summary>
    /// Looks through a block. The number and the time of each event have to be good, up to the one that is looked for. The offset doesn't count here.
    /// </summary>
    /// <returns>Null if the search goes on behind this block.</returns>
    public SearchStop? Look<TEvents>(TEvents events)
        where TEvents : struct, IBlockEvents
    {
        for (int place = 0; place < events.Count; place++)
        {
            EventFields found = events[place];
            if (!EventFields.Rises(found.Number, _last))
            {
                return new SearchStop(place, EventFault.SequenceNumberNotRising);
            }
            if (found.Time is not DateTimeOffset time)
            {
                return new SearchStop(place, EventFault.EnqueuedTimeUnusable);
            }
            if (time >= start)
            {
                return new SearchStop(place, Fault: null);
            }
            _last = found.Number;
        }
        return null;
    }
}

/// <summary>
/// Looks for the first event with exactly this offset, and with this number if one is given (ITEM-19, decision 0119). Nothing else of the events before
/// it counts, and a file that cannot be read is passed over: the event can be in a later one. Only a request that has failed for good, or a lack of memory,
/// ends the search.
/// </summary>
/// <param name="offset">The offset.</param>
/// <param name="number">The number. Null if any will do.</param>
internal sealed class OffsetSearch(string offset, long? number)
{
    /// <summary>It has its room from the beginning, so that none can be lacking when a file fails.</summary>
    private readonly int[] _unread = new int[FilesFailure.MostUnreadFiles];

    /// <summary>How many files could not be read to their end.</summary>
    public int UnreadCount { get; private set; }

    /// <summary>The places in the list of the first <see cref="FilesFailure.MostUnreadFiles"/> of them.</summary>
    public ReadOnlySpan<int> Unread => _unread.AsSpan(0, Math.Min(UnreadCount, _unread.Length));

    /// <summary>The number of the first event that has the offset, and not the number of the start. Null if none was met.</summary>
    public long? OtherNumber { get; private set; }

    /// <summary>Looks through a block. The event that is looked for has to be good itself, but its number is not compared with the one before it.</summary>
    /// <returns>Null if the search goes on behind this block.</returns>
    public SearchStop? Look<TEvents>(TEvents events)
        where TEvents : struct, IBlockEvents
    {
        for (int place = 0; place < events.Count; place++)
        {
            if (!string.Equals(events.OffsetAt(place), offset, StringComparison.Ordinal))
            {
                continue;
            }
            EventFields found = events[place];
            if (number is null || number == found.Number)
            {
                return new SearchStop(place, found.FaultBehind(last: null));
            }
            // It counts also if a later block of this file is damaged.
            OtherNumber ??= found.Number;
        }
        return null;
    }

    /// <summary>The file at this place could not be read to its end.</summary>
    public void PassOver(int file)
    {
        if (UnreadCount < _unread.Length)
        {
            _unread[UnreadCount] = file;
        }
        UnreadCount++;
    }
}
