using Spruit.EventHubs.Reading;

namespace Spruit.EventHubs.Live;

/// <summary>What one message says of the place, after the hub was opened again.</summary>
internal enum PlaceAgainStep
{
    /// <summary>The message was seen before the break. More has to come back.</summary>
    NotYet,

    /// <summary>The message was seen before the break, and with it all has come back. What comes next is new.</summary>
    Proven,

    /// <summary>The message is new, though what was awaited has not come back: it may be missing (<see cref="PlaceAgain.NeedNotComeBack"/>).</summary>
    New,

    /// <summary>The message is new, and the hub no longer has what was awaited. So events can be missing before it (ITEM-18, "A lost place").</summary>
    Lost,

    /// <summary>The hub has another event under the number of the one that was awaited (ITEM-18, "A mismatch"). The read can't go on here.</summary>
    Mismatch,

    /// <summary>The number is lower than the one at which the hub was opened, which is the last event's, or the unreadable one's if there is no last one. Or it doesn't rise. The read can't go on here.</summary>
    Falls,

    /// <summary>The hub gives something else than before the break, in another way than the ones above. The read can't go on here.</summary>
    Another,
}

/// <summary>
/// Says whether the hub gives again what it had given before a break, or has removed it since. The number alone proves nothing: a hub that has moved to its other region can give a
/// new event under an old number.
/// </summary>
/// <remarks>
/// It remembers two events at most: the last one that the read has given, and the newest one behind it that could not be read. Those between the two need not be
/// remembered, since the newest one has to come back as it was. It waits for nothing and asks nobody. For one opening.
/// </remarks>
/// <param name="last">The last event as the hub gave it, or the one at which the read began. Null if there is none.</param>
/// <param name="unreadable">The newest event behind it that was reported as unreadable. Null if there is none.</param>
internal sealed class PlaceAgain(Reference? last, Reference? unreadable)
{
    private bool _lastIsBack = last is null;
    private long? _before;

    /// <summary>
    /// What is awaited may have gone: the hub has confirmed the place, or a gap item covers what comes next (decision 0166). If it does come, it is still no new event.
    /// </summary>
    public bool NeedNotComeBack { get; set; }

    /// <summary>Nothing has to come back, so the place needs no proof.</summary>
    public bool NeedsNothing => last is null && unreadable is null;

    /// <summary>The event that has to come back next. Null if there is none.</summary>
    public Reference? Awaited => _lastIsBack ? unreadable : last;

    /// <summary>
    /// Whether a message with this number, as the next one, shows that the hub has removed what was awaited. The hub removes its oldest events first. So only the first message can
    /// show that: if an older one has come back, what is missing behind it has not gone by its age.
    /// </summary>
    public bool IsLostAt(long number) =>
        _before is null && !NeedNotComeBack && number > (unreadable ?? last)?.Position.SequenceNumber;

    /// <summary>Takes the hub's next message. Only after <see cref="PlaceAgainStep.NotYet"/> is there another one.</summary>
    /// <param name="came">Its number, time and offset. A message without one of them ends the read before this is asked.</param>
    /// <param name="isReadable">
    /// Whether it can be read. For the last event that changes nothing: the program has had it, and its place is the same (decision 0113, point 8).
    /// </param>
    public PlaceAgainStep Take(Reference came, bool isReadable)
    {
        long number = came.Position.SequenceNumber;
        if (number <= _before || number < (last ?? unreadable)?.Position.SequenceNumber)
        {
            return PlaceAgainStep.Falls;
        }
        bool isLost = IsLostAt(number);
        _before = number;
        if (isLost)
        {
            return PlaceAgainStep.Lost;
        }
        if (NeedNotComeBack && number > (unreadable ?? last)?.Position.SequenceNumber)
        {
            return PlaceAgainStep.New;
        }
        if (!_lastIsBack && unreadable is not null && number > last?.Position.SequenceNumber)
        {
            // The last event has gone, and what was reported behind it is still there. All between the two was seen, so nothing is missing.
            _lastIsBack = true;
        }
        if (Awaited is { } awaited && number == awaited.Position.SequenceNumber && came.Position != awaited.Position)
        {
            return PlaceAgainStep.Mismatch;
        }
        if (!_lastIsBack)
        {
            _lastIsBack = came == last;
            return !_lastIsBack ? PlaceAgainStep.Another
                : unreadable is null ? PlaceAgainStep.Proven
                : PlaceAgainStep.NotYet;
        }
        if (unreadable is not { } newest || isReadable)
        {
            return PlaceAgainStep.Another;
        }
        // The lower ones were reported too. The newest one says whether they are the same.
        return number < newest.Position.SequenceNumber ? PlaceAgainStep.NotYet
            : came == newest ? PlaceAgainStep.Proven
            : PlaceAgainStep.Another;
    }
}
