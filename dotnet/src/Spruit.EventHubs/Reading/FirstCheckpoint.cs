using Spruit.EventHubs.Events;

namespace Spruit.EventHubs.Reading;

/// <summary>
/// The checkpoint that stands right in front of the first event of a read (decisions 0066 and 0197). It has the form of a start, since a later read makes it its own. The reader tells it what it finds; whoever
/// reads may ask for it at any time, also from another thread while a call of the reader waits.
/// </summary>
/// <param name="start">Where the read starts.</param>
internal sealed class FirstCheckpoint(Start start)
{
    private Start? _place = start is Start.Newest ? null : start;

    /// <summary>A gap item has come out. Events can be missing in front of the first one, so a start that is to be made again stays one.</summary>
    private bool _hasGap;

    /// <summary>The first event has come out. From then on nothing changes.</summary>
    private bool _isFixed;

    /// <summary>
    /// That of the reader that made this one, with the same start. It hears at once what is found here, and not only with the next item: that can take long, and the program may ask meanwhile. Null if there is none.
    /// </summary>
    public FirstCheckpoint? Above { get; set; }

    /// <summary>
    /// The checkpoint as it stands: an event, or a start to make again. Null if there is none: at the newest event before that is known, and for good if a read of files alone can't name their last event.
    /// </summary>
    public Start? Place => Volatile.Read(ref _place);

    /// <summary>The read begins right behind this event, which the program doesn't get: the newest one, or the one at whose offset it was to begin.</summary>
    /// <param name="last">Its fields. If one of them can't be used, it can't be named, and nothing changes. Nor does it if the read goes on from a checkpoint that names an event: that one stays.</param>
    public void BeginsBehind(in EventFields last)
    {
        if (Place is not Start.Resume && last.Position is { } position && last.Offset.Length > 0)
        {
            Find(new Start.Resume(new Reference(position, last.Offset), IsDue: false, null, PastUnreadable: false));
        }
    }

    /// <summary>There has never been an event, so the newest one is still to come. A read that begins at the earliest event misses none.</summary>
    public void HasNoEventYet() => Find(new Start.Earliest());

    /// <summary>This item comes out.</summary>
    /// <param name="item">Its kind.</param>
    /// <param name="events">The events, if it is some.</param>
    public void Comes(PartitionItem item, List<EventHubsEvent> events)
    {
        _hasGap |= item is PartitionItem.Gap;
        if (item is not PartitionItem.Events)
        {
            return;
        }
        if (!_hasGap && Place is not Start.Resume)
        {
            EventHubsEvent first = events[0];
            EventPosition position = new(first.SequenceNumber, first.EnqueuedTime);
            Set(new Start.Resume(new Reference(position, first.Offset), IsDue: true, null, PastUnreadable: false));
        }
        _isFixed = true;
    }

    private void Find(Start place)
    {
        Set(place);
        Above?.Set(place);
    }

    private void Set(Start place)
    {
        if (!_isFixed)
        {
            Volatile.Write(ref _place, place);
        }
    }
}
