using System.Runtime.InteropServices;
using Spruit.EventHubs.Events;
using Spruit.EventHubs.Questions;

namespace Spruit.EventHubs.Live;

/// <summary>How long a live link may be silent before the reader asks the hub.</summary>
/// <param name="Time">The silence time of the live link (decision 0067).</param>
/// <param name="Share">
/// Draws from 0 up to 1, anew for each silence. Half of that share of the time comes on top. Without it, all partitions of a hub whose senders stop together would ask at once.
/// </param>
internal sealed record SilenceTime(TimeSpan Time, Func<double> Share)
{
    /// <summary>One minute, and up to half a minute on top.</summary>
    public static readonly SilenceTime Default = new(TimeSpan.FromMinutes(1), Random.Shared.NextDouble);
}

/// <summary>What the hub's newest event is held against (decision 0166).</summary>
/// <param name="Last">The last event that the reader has got, or the one at or behind which a resume goes on. Null if there is none yet.</param>
/// <param name="IsDue">That event still has to come out.</param>
/// <param name="From">Without a last event: the number at which the read starts. Null at a start at the earliest event.</param>
/// <param name="Newest">
/// Without a last event: the newest event that the hub named when the reader looked for the start. At a start at a time, the newest one that the reader knows from the hub so far.
/// </param>
/// <param name="Time">
/// The time of a start at a time, and null for any other. An event before it is none of the read. If the hub names another event under the number of <paramref name="Newest"/>, a receiver there has to show it (decision 0165, point 5).
/// </param>
[StructLayout(LayoutKind.Auto)]
internal readonly record struct SilentPlace(
    EventPosition? Last,
    bool IsDue,
    long? From,
    EventPosition? Newest,
    DateTimeOffset? Time = null
);

/// <summary>What the hub's newest event says about a silent link.</summary>
internal enum NewestMeans
{
    /// <summary>Nothing new: the partition is quiet.</summary>
    Quiet,

    /// <summary>The reader hasn't got that event. A new receiver shows whether the link has stalled or the event has gone.</summary>
    Later,

    /// <summary>The hub names less than the reader has got, or another event under the same number. The answer is old, or the hub has another history.</summary>
    Unclear,

    /// <summary>
    /// The same before the first event: the hub names less than <see cref="SilentPlace.Newest"/>, or at a start at a time, also another event under that number. A receiver at that event then shows
    /// which it is.
    /// </summary>
    BeforeNewest,

    /// <summary>The hub has another event under the number of the one that was the newest at the start.</summary>
    AnotherHistory,
}

/// <summary>What follows if a new receiver has brought nothing either.</summary>
internal enum EmptyLook
{
    /// <summary>Nothing. The reader goes on waiting.</summary>
    Wait,

    /// <summary>All that the hub has named has gone, and the program hears so once.</summary>
    Gone,

    /// <summary>It counts as a failed try.</summary>
    Failed,
}

/// <summary>
/// The rules for a live link that brings nothing (decision 0166). They say when the hub is due to be asked, and what its answer means. They are told how much time has gone by
/// and what has come. They ask nobody and have no clock.
/// </summary>
/// <remarks>
/// A silence is a sum of waits: only the time counts in which somebody waited for an event. So a program that never waits long enough brings no question, and hears of a loss with
/// the next event (decision 0163).
/// </remarks>
internal sealed class SilenceSteps
{
    private readonly SilenceTime _time;

    /// <summary>So much of this silence has gone by, in ticks like the next one.</summary>
    private long _waited;

    /// <summary>So long this silence may last.</summary>
    private long _length;

    /// <summary>The event that the hub had named when a new receiver brought nothing, if nothing has come since. Named once more, it says nothing new, unless it is less than what the reader knows by then.</summary>
    private EventPosition? _accounted;

    /// <param name="time">How long a silence may last.</param>
    public SilenceSteps(SilenceTime time)
    {
        _time = time;
        BeginAnew();
    }

    /// <summary>So long nothing is due.</summary>
    public TimeSpan Left => TimeSpan.FromTicks(Math.Max(0, _length - _waited));

    /// <summary>The hub is due to be asked.</summary>
    public bool IsOver => _waited >= _length;

    /// <summary>
    /// A gap item has said that everything has gone up to the next event, and that one hasn't come yet. So it needs no other item, whatever its number, and a silent receiver is no
    /// failed try.
    /// </summary>
    public bool Covers { get; private set; }

    /// <summary>Somebody has waited so long, and nothing has come.</summary>
    public void Passed(TimeSpan time) => _waited += time.Ticks;

    /// <summary>The next silence begins.</summary>
    public void BeginAnew() =>
        (_waited, _length) = (0, _time.Time.Ticks + (long)(_time.Time.Ticks / 2 * _time.Share()));

    /// <summary>The next silence lasts so long, and the ones behind it as long as ever.</summary>
    public void BeginWith(TimeSpan length) => (_waited, _length) = (0, length.Ticks);

    /// <summary>An event has come into the stream, readable or not.</summary>
    public void Came() => (Covers, _accounted) = (false, null);

    /// <summary>What the hub's answer means. Each answer counts as it is, also if it names less than an earlier one: that is what shows another history.</summary>
    /// <param name="place">What the reader has got, or where it starts.</param>
    /// <param name="range">The answer. Null if the partition never had an event.</param>
    public NewestMeans Judge(SilentPlace place, PartitionRange? range)
    {
        EventPosition? named = Named(range);
        long? number = named?.SequenceNumber;
        // This goes first: also the event of a look that was in vain can be less than what the reader knows by now.
        if (place.Newest is { } newest && !(number > newest.SequenceNumber) && !IsSame(named, newest))
        {
            return number == newest.SequenceNumber && place.Time is null
                ? NewestMeans.AnotherHistory
                : NewestMeans.BeforeNewest;
        }
        if (named is not null && IsSame(named, _accounted))
        {
            return NewestMeans.Quiet;
        }
        if (place.Last is { } last)
        {
            return IsSame(named, last)
                ? place.IsDue
                    ? NewestMeans.Later
                    : NewestMeans.Quiet
                : number > last.SequenceNumber
                    ? NewestMeans.Later
                    : NewestMeans.Unclear;
        }
        // At the earliest event, each one is part of the read. At a time, the place alone doesn't tell: none lies behind the greatest number that there is.
        bool isOfTheRead = number >= (place.From ?? 0) && !(named?.EnqueuedTime < place.Time);
        return isOfTheRead ? NewestMeans.Later : NewestMeans.Quiet;
    }

    /// <summary>A new receiver has brought nothing either, or the one after a break.</summary>
    /// <param name="place">What the reader has got, or where it starts.</param>
    /// <param name="means">What the answer meant. Null if there was none that helps.</param>
    /// <param name="range">The answer.</param>
    public EmptyLook LookedInVain(SilentPlace place, NewestMeans? means, PartitionRange? range)
    {
        if (means is not NewestMeans.Later)
        {
            return means is NewestMeans.Quiet || Covers ? EmptyLook.Wait : EmptyLook.Failed;
        }
        _accounted = Named(range);
        if (Covers || (place.Last is null && place.From is null))
        {
            // At the earliest event, the program has named none that could be missing.
            return EmptyLook.Wait;
        }
        Covers = true;
        return EmptyLook.Gone;
    }

    /// <summary>
    /// Whether the two are one event. The offset says nothing: over HTTPS, the hub can write another one (decision 0098). A checkpoint can hold a finer time than whole
    /// milliseconds.
    /// </summary>
    public static bool IsSame(EventPosition? one, EventPosition? other) =>
        one is { } a
        && other is { } b
        && a.SequenceNumber == b.SequenceNumber
        && a.EnqueuedTime.ToUnixTimeMilliseconds() == b.EnqueuedTime.ToUnixTimeMilliseconds();

    private static EventPosition? Named(PartitionRange? range) =>
        range is null ? null : new EventPosition(range.NewestNumber, range.NewestTime);
}
