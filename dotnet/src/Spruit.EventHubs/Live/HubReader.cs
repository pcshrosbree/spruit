using Spruit.EventHubs.Connecting;
using Spruit.EventHubs.Events;
using Spruit.EventHubs.Reading;

namespace Spruit.EventHubs.Live;

/// <summary>
/// Reads one partition from the hub, item after item, and opens the hub again after a break. For one caller at a time. The read from files and hub (<see cref="PartitionReader"/>) uses it, and no program can.
/// </summary>
/// <remarks>
/// After a break it goes on only if the hub gives the last event again as it was. Otherwise the read ends with an error of its own, also where decision 0110 would look
/// for another place. It reads nothing ahead beside what the receiver may hold and the one delivery that it goes through.
/// </remarks>
internal sealed class HubReader
{
    private readonly Start _start;
    private readonly TimeSpan _answerTime;
    private readonly TimeProvider _clock;

    /// <summary>When the look for the place began, on the clock's own count. Null before that.</summary>
    private long? _began;
    private readonly EventResolver _resolver = new();
    private readonly LiveEventReader _reader;

    /// <summary>Only looks at a message. What it finds counts for nothing in the read.</summary>
    private readonly LiveEventReader _look;

    private readonly LastingReceiver _receiver;

    /// <summary>What came of the look for the place. Null before that.</summary>
    private PlaceCheck? _check;

    /// <summary>The delivery that it goes through, and the place of the next message in it.</summary>
    private IReadOnlyList<ReadOnlyMemory<byte>> _messages = [];
    private int _at;

    /// <summary>The last event that the program has had, in this read or before it.</summary>
    private EventPosition? _lastHad;

    /// <summary>The number of the last event that this read has given.</summary>
    private long? _lastGiven;

    /// <summary>The number of the last message, readable or not. The next one has to be greater.</summary>
    private long? _lastSeen;

    /// <summary>What comes next, behind the events in hand: gap items, and then the end.</summary>
    private readonly Queue<Gap> _gaps = new();
    private LiveFailure? _due;
    private bool _ended;

    /// <param name="access">How to open the hub, and how long to try.</param>
    /// <param name="request">What to read, and how much may wait. Its place is not used: the start says it.</param>
    /// <param name="start">Where to begin. After files, that is behind their last event, with its merge time.</param>
    /// <param name="maxMapEntries">The most application properties that a message may have, and the most annotations.</param>
    /// <param name="answerTime">So long the search for an offset waits for the hub's first event, the opening included (decision 0067).</param>
    /// <exception cref="NotSupportedException">The read can't start there yet.</exception>
    public HubReader(HubAccess access, ReceiverRequest request, Start start, int maxMapEntries, TimeSpan answerTime)
    {
        _start = start;
        _answerTime = answerTime;
        _clock = access.Clock;
        _reader = new LiveEventReader(_resolver, maxMapEntries);
        _look = new LiveEventReader(new EventResolver(), maxMapEntries);
        _receiver = new LastingReceiver(access, request with { Place = LivePlace.Of(start) }, maxMapEntries);
        _lastHad = LivePlace.LastHad(start);
        if (start is Start.Resume { MergeTime: DateTimeOffset mergeTime })
        {
            _resolver.StartAtMergeTime(mergeTime);
        }
    }

    /// <summary>The events, after <see cref="PartitionItem.Events"/>. The next call of <see cref="ReadAsync"/> changes the list.</summary>
    public List<EventHubsEvent> Events { get; } = [];

    /// <summary>The gap, after <see cref="PartitionItem.Gap"/>.</summary>
    public Gap Gap { get; private set; }

    /// <summary>Why the read ended, after <see cref="PartitionItem.Failed"/>.</summary>
    public LiveFailure? Failure { get; private set; }

    /// <summary>
    /// Why the hub could not be reached, for a caller that has waited long enough. Null if a receiver is open: then the hub is silent. It stays after
    /// <see cref="Close"/>.
    /// </summary>
    public LiveFailure? LastTrouble => _receiver.LastTrouble;

    /// <summary>
    /// Opens the receiver and looks for the place, once. Nothing has been given out by then, so whoever asks can still go on elsewhere. The first
    /// <see cref="ReadAsync"/> does it too. After a lack of memory, the reader is closed. A closed reader opens nothing: if it had not found the outcome before,
    /// that stays <see cref="PlaceOutcome.NoAnswer"/>.
    /// </summary>
    /// <param name="stop">
    /// Fires when the caller waits no longer. If nothing is known by then, the outcome is <see cref="PlaceOutcome.NoAnswer"/>, and the next call goes on with
    /// the same receiver if it is open.
    /// </param>
    /// <exception cref="OutOfMemoryException">There was not enough memory.</exception>
    public async ValueTask<PlaceCheck> CheckAsync(CancellationToken stop)
    {
        if (_check is { } known)
        {
            return known;
        }
        if (_ended)
        {
            return default;
        }
        try
        {
            return await FindPlaceAsync(stop).ConfigureAwait(false);
        }
        catch (Exception failure) when (failure is not OperationCanceledException)
        {
            // A delivery can be lost with it. A second look would take the next one for the hub's first.
            Close();
            throw;
        }
    }

    /// <exception cref="OutOfMemoryException">There was not enough memory.</exception>
    private async ValueTask<PlaceCheck> FindPlaceAsync(CancellationToken stop)
    {
        _began ??= _clock.GetTimestamp();
        if (_start is Start.Earliest)
        {
            // It names no event, so there is nothing to wait for once the hub is open.
            return await _receiver.OpenAsync(stop).ConfigureAwait(false) is not { } end
                    ? Settle(new PlaceCheck(PlaceOutcome.Passed))
                : end.Failure is { } why ? Settle(Failed(why))
                : default;
        }
        bool isSearch = _start is Start.AtOffset or Start.AfterOffset;
        LastingDelivery first = isSearch
            ? await SearchAsync(_began.GetValueOrDefault(), stop).ConfigureAwait(false)
            : await _receiver.LookAsync(stop).ConfigureAwait(false);
        if (first.IsGivenUp)
        {
            // The hub can hold nothing from the offset on, and then it says nothing. A search ends all the same. If the hub could not be reached, that is why.
            return stop.IsCancellationRequested || !isSearch
                ? default
                : Settle(Failed(LastTrouble ?? LiveFailure.OffsetNotFound(otherNumber: null)));
        }
        if (first.Messages is not { } messages)
        {
            return first.Failure is { } why ? Settle(Failed(why)) : default;
        }
        (_messages, _at) = (messages, 0);
        PlaceCheck check = Compare(messages);
        // An event that the program has had already is no sign of a repair (decision 0110, point 3).
        bool hasNew = messages.Count > 1 || !IsPassedOver(check);
        return Settle(hasNew && _receiver.Repaired() is { Failure: { } thrown } ? Failed(thrown) : check);
    }

    /// <summary>The hub's first event is the one of the start, and stays out of the stream.</summary>
    private bool IsPassedOver(PlaceCheck check) =>
        check.Outcome is PlaceOutcome.Passed or PlaceOutcome.ProbablyPassed && LivePlace.IsBehind(_start);

    /// <summary>Waits for the first event for what is left of the answer time. An event that is there by its end counts.</summary>
    /// <exception cref="OutOfMemoryException">There was not enough memory.</exception>
    private async Task<LastingDelivery> SearchAsync(long began, CancellationToken stop)
    {
        long left = Math.Max(0, _answerTime.Ticks - _clock.GetElapsedTime(began).Ticks);
#pragma warning disable CA2000, IDISP001 // Each way out of here disposes of it.
        LimitedTime time = new(TimeSpan.FromTicks(left), _clock, stop);
#pragma warning restore CA2000, IDISP001
        bool hasLeft = false;
        try
        {
            return await _receiver.LookAsync(time.Token).ConfigureAwait(false);
        }
        catch (OutOfMemoryException)
        {
            // If memory is lacking just as this method begins to wait, the finally below may not run.
            hasLeft = true;
            time.Dispose();
            throw;
        }
        finally
        {
            if (!hasLeft)
            {
                time.Dispose();
            }
        }
    }

    private static PlaceCheck Failed(LiveFailure why) => new(PlaceOutcome.Failed, Failure: why);

    private PlaceCheck Compare(IReadOnlyList<ReadOnlyMemory<byte>> messages)
    {
        LiveReading reading = _look.Read(messages[0].Span);
        if (reading.Error is { } error)
        {
            return LivePlace.CheckFaulty(_start, error);
        }
        // The other two each say which event it is.
        (Reference first, _) = LastingReceiver.Which(reading);
        return LivePlace.Check(_start, first, messages.Count > 1 ? Look(messages[1]) : null);
    }

    /// <summary>Which event a message is. Null if that can't be told.</summary>
    private EventPosition? Look(ReadOnlyMemory<byte> message)
    {
        LiveReading reading = _look.Read(message.Span);
        return reading.Event is { } found ? PositionOf(found) : reading.Unreadable?.Position;
    }

    private static EventPosition PositionOf(EventHubsEvent found) => new(found.SequenceNumber, found.EnqueuedTime);

    /// <summary>Notes what follows from the look.</summary>
    private PlaceCheck Settle(PlaceCheck check)
    {
        if (check.Outcome is PlaceOutcome.Passed or PlaceOutcome.ProbablyPassed && check.Found is { } found)
        {
            // As the hub gave it: in a file, the same event can have another offset.
            _receiver.Last = (found.Position, found.Offset);
        }
        if (IsPassedOver(check))
        {
            _at++;
            GoOnAfter(check.Found);
        }
        else if (check.Outcome is PlaceOutcome.SomethingLater && _start is Start.Resume resume)
        {
            GoOnAfter(resume.Event);
        }
        if (check.Gap is { } gap)
        {
            _gaps.Enqueue(gap);
        }
        _due = check.Failure;
        _check = check;
        return check;
    }

    private void GoOnAfter(Reference? last)
    {
        if (last is not null)
        {
            _resolver.GoOnAfter(last.Position);
            _lastSeen = last.Position.SequenceNumber;
        }
    }

    /// <summary>Closes a receiver that nobody waits for any more, once it is there.</summary>
    internal static void CloseOnceThere(Task<HubOpening> opening) =>
        opening
            .ConfigureAwait(false)
            .GetAwaiter()
            .UnsafeOnCompleted(() =>
            {
                if (opening.IsCompletedSuccessfully)
                {
#pragma warning disable VSTHRD002, Ex0100 // It is there already, so nobody waits, and this throws nothing.
                    opening.Result.Receiver?.Close();
#pragma warning restore VSTHRD002, Ex0100
                }
                else
                {
                    LeftBehind.LookAt(opening);
                }
            });

    /// <summary>Goes on to the next item. After <see cref="PartitionItem.Failed"/> or an exception other than the first one here, the read is at its end.</summary>
    /// <param name="stop">Fires when the program gives the wait up. That loses nothing: the next call goes on.</param>
    /// <exception cref="OperationCanceledException">The program gave the wait up.</exception>
    /// <exception cref="OutOfMemoryException">There was not enough memory.</exception>
    public async ValueTask<PartitionItem> ReadAsync(CancellationToken stop)
    {
        if (_ended)
        {
            return PartitionItem.End;
        }
        try
        {
            PartitionItem item = await ReadOnAsync(stop).ConfigureAwait(false);
            if (item is PartitionItem.Failed)
            {
                Close();
            }
            return item;
        }
        catch (Exception failure) when (failure is not OperationCanceledException)
        {
            Close();
            throw;
        }
    }

    /// <exception cref="OperationCanceledException">The program gave the wait up.</exception>
    /// <exception cref="OutOfMemoryException">There was not enough memory.</exception>
    private async ValueTask<PartitionItem> ReadOnAsync(CancellationToken stop)
    {
        Events.Clear();
        if ((await CheckAsync(stop).ConfigureAwait(false)).Outcome is PlaceOutcome.NoAnswer)
        {
            throw new OperationCanceledException(stop);
        }
        while (true)
        {
            while (_gaps.Count == 0 && _due is null && _at < _messages.Count)
            {
                Read(_messages[_at++]);
            }
            if (_at >= _messages.Count)
            {
                // The events have their own copies, so the program's work on them need not hold the delivery too.
                _messages = [];
                _at = 0;
            }
            if (Events.Count > 0)
            {
                _lastHad = PositionOf(Events[^1]);
                _lastGiven = Events[^1].SequenceNumber;
                return PartitionItem.Events;
            }
            if (_gaps.TryDequeue(out Gap gap))
            {
                Gap = gap;
                return PartitionItem.Gap;
            }
            if (_due is { } why)
            {
                Failure = why with { LastSequenceNumber = _lastGiven };
                return PartitionItem.Failed;
            }
            await ReceiveAsync(stop).ConfigureAwait(false);
        }
    }

    /// <summary>Goes through one message: an event, a gap item in its place, or the end.</summary>
    private void Read(ReadOnlyMemory<byte> message)
    {
        LiveReading reading = _reader.Read(message.Span);
        if (reading.Error is { } error)
        {
            _due = LiveFailure.Of(error);
            return;
        }
        // One of the two is there.
        EventPosition position = reading.Event is { } found
            ? PositionOf(found)
            : reading.Unreadable.GetValueOrDefault().Position;
        if (position.SequenceNumber <= _lastSeen)
        {
            // The resolver knows only the events, and not those that could not be read.
            _due = LiveFailure.Of(
                new LiveError(LiveFault.SequenceNumberNotRising, position.SequenceNumber, position.EnqueuedTime)
            );
            return;
        }
        _lastSeen = position.SequenceNumber;
        if (reading.Event is { } sound)
        {
            Events.Add(sound);
            _receiver.Last = (position, sound.Offset);
            _receiver.Unreadable = null;
        }
        else
        {
            EventPosition? lastKnown = Events.Count > 0 ? PositionOf(Events[^1]) : _lastHad;
            if (position != _receiver.Last?.Position)
            {
                // The event at which the read began has to come back anyway.
                _receiver.Unreadable = (position, reading.Unreadable.GetValueOrDefault().Offset);
            }
            _gaps.Enqueue(new Gap(GapReason.EventUnreadable, lastKnown, NextFound: null, UnreadableEvent: position));
        }
    }

    /// <summary>Waits for the next delivery, or for the end.</summary>
    /// <exception cref="OperationCanceledException">The program gave the wait up.</exception>
    /// <exception cref="OutOfMemoryException">There was not enough memory.</exception>
    private async ValueTask ReceiveAsync(CancellationToken stop)
    {
        // All that had come is read by now. So the receiver knows what has to come again after a break.
        LastingDelivery delivery = await _receiver.ReceiveAsync(stop).ConfigureAwait(false);
        if (delivery.Messages is { } messages)
        {
            _messages = messages;
        }
        else if (delivery.Failure is { } why)
        {
            _due = why;
        }
        else
        {
            throw new OperationCanceledException(stop);
        }
    }

    /// <summary>Closes the receiver, and lets go of what was not given out. To do it twice does no harm.</summary>
    public void Close()
    {
        _ended = true;
        _messages = [];
        _receiver.Close();
    }
}
