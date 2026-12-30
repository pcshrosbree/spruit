using Spruit.EventHubs.Connecting;
using Spruit.EventHubs.Events;
using Spruit.EventHubs.Reading;

namespace Spruit.EventHubs.Live;

/// <summary>
/// Reads one partition from the hub, item after item, with one receiver. For one caller at a time. Nothing in Spruit reads with it yet.
/// </summary>
/// <remarks>
/// It never tries again: if the receiver does not open or ends, the read ends with that (decision 0110 asks for more). It reads nothing ahead beside what the
/// receiver may hold and the one delivery that it goes through.
/// </remarks>
internal sealed class HubReader
{
    /// <summary>So long one opening may take (decision 0110, point 4). The wait for the program's credential counts too, unlike there.</summary>
    public static readonly TimeSpan OpeningLimit = TimeSpan.FromSeconds(30);

    private readonly IHubConnector _connector;
    private readonly ReceiverRequest _request;
    private readonly Start _start;
    private readonly TimeSpan _answerTime;
    private readonly TimeProvider _clock;

    /// <summary>When the look for the place began, on the clock's own count. Null before that.</summary>
    private long? _began;
    private readonly EventResolver _resolver = new();
    private readonly LiveEventReader _reader;

    /// <summary>Only looks at a message. What it finds counts for nothing in the read.</summary>
    private readonly LiveEventReader _look;

    private IHubReceiver? _receiver;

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

    /// <param name="connector">Opens the receiver.</param>
    /// <param name="request">What to read, and how much may wait. Its place is not used: the start says it.</param>
    /// <param name="start">Where to begin. After files, that is behind their last event, with its merge time.</param>
    /// <param name="maxMapEntries">The most application properties that a message may have, and the most annotations.</param>
    /// <param name="answerTime">So long the search for an offset waits for the hub's first event, the opening included (decision 0067).</param>
    /// <param name="clock">The clock.</param>
    /// <exception cref="NotSupportedException">The read can't start there yet.</exception>
    public HubReader(
        IHubConnector connector,
        ReceiverRequest request,
        Start start,
        int maxMapEntries,
        TimeSpan answerTime,
        TimeProvider clock
    )
    {
        _connector = connector;
        _request = request with { Place = LivePlace.Of(start) };
        _start = start;
        _answerTime = answerTime;
        _clock = clock;
        _reader = new LiveEventReader(_resolver, maxMapEntries);
        _look = new LiveEventReader(new EventResolver(), maxMapEntries);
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
        if (_receiver is null)
        {
            HubOpening opening = await OpenAsync(stop).ConfigureAwait(false);
            if (!opening.IsOpen)
            {
                HubEnding ending = opening.Ending ?? new HubEnding(HubEndingKind.Other, HubStep.OpeningLink);
                // What the hub has said counts, also if the caller has given up at the same moment.
                return ending.Kind is HubEndingKind.GivenUp && stop.IsCancellationRequested
                    ? default
                    : Settle(Failed(LiveFailure.Of(ending)));
            }
            _receiver = opening.Receiver;
        }
        if (_start is Start.Earliest)
        {
            // It names no event, so there is nothing to wait for.
            return Settle(new PlaceCheck(PlaceOutcome.Passed));
        }
        bool isSearch = _start is Start.AtOffset or Start.AfterOffset;
        HubDelivery first = isSearch
            ? await SearchAsync(_receiver, _began.GetValueOrDefault(), stop).ConfigureAwait(false)
            : await _receiver.ReceiveAsync(stop).ConfigureAwait(false);
        if (first.IsGivenUp)
        {
            // The hub can hold nothing from the offset on, and then it says nothing. A search ends all the same.
            return stop.IsCancellationRequested || !isSearch
                ? default
                : Settle(Failed(LiveFailure.OffsetNotFound(otherNumber: null)));
        }
        if (first.Messages is not { } messages)
        {
            return Settle(Failed(LiveFailure.Of(first.Ending.GetValueOrDefault())));
        }
        (_messages, _at) = (messages, 0);
        return Settle(Compare(messages));
    }

    /// <summary>Waits for the first event for what is left of the answer time. An event that is there by its end counts.</summary>
    /// <exception cref="OutOfMemoryException">There was not enough memory.</exception>
    private async Task<HubDelivery> SearchAsync(IHubReceiver receiver, long began, CancellationToken stop)
    {
        long left = Math.Max(0, _answerTime.Ticks - _clock.GetElapsedTime(began).Ticks);
#pragma warning disable CA2000, IDISP001 // Each way out of here disposes of it.
        LimitedTime time = new(TimeSpan.FromTicks(left), _clock, stop);
#pragma warning restore CA2000, IDISP001
        bool hasLeft = false;
        try
        {
            return await receiver.ReceiveAsync(time.Token).ConfigureAwait(false);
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
        Reference first = reading.Event is { } found
            ? new Reference(PositionOf(found), found.Offset)
            : new Reference(
                reading.Unreadable.GetValueOrDefault().Position,
                reading.Unreadable.GetValueOrDefault().Offset
            );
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
        if (check.Outcome is PlaceOutcome.Passed or PlaceOutcome.ProbablyPassed && LivePlace.IsBehind(_start))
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

    /// <summary>
    /// Opens a receiver within the time that one opening has. If memory is lacking just as the wait for it begins, the opening can go on, and what comes of it is
    /// closed then.
    /// </summary>
    /// <exception cref="OutOfMemoryException">There was not enough memory.</exception>
    private async Task<HubOpening> OpenAsync(CancellationToken stop)
    {
#pragma warning disable CA2000, IDISP001 // Each way out of here disposes of it.
        LimitedTime time = new(OpeningLimit, _clock, stop);
#pragma warning restore CA2000, IDISP001
        Task<HubOpening>? opening = null;
        bool hasLeft = false;
        try
        {
            opening = _connector.OpenAsync(_request, time.Token);
            return await opening.ConfigureAwait(false);
        }
        catch (OutOfMemoryException)
        {
            hasLeft = true;
            // Nobody waits for the opening any more, and without its limit it might never end.
            time.GiveUp();
            CloseOnceThere(opening);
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

    private static void CloseOnceThere(Task<HubOpening>? opening) =>
        opening
            ?.ConfigureAwait(false)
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
        }
        else
        {
            EventPosition? lastKnown = Events.Count > 0 ? PositionOf(Events[^1]) : _lastHad;
            _gaps.Enqueue(new Gap(GapReason.EventUnreadable, lastKnown, NextFound: null, UnreadableEvent: position));
        }
    }

    /// <summary>Waits for the next delivery, or for the end.</summary>
    /// <exception cref="OperationCanceledException">The program gave the wait up.</exception>
    private async ValueTask ReceiveAsync(CancellationToken stop)
    {
        // The look for the place has opened it.
        HubDelivery delivery = _receiver is null ? default : await _receiver.ReceiveAsync(stop).ConfigureAwait(false);
        if (delivery.Messages is { } messages)
        {
            _messages = messages;
        }
        else if (delivery.Ending is { } ending)
        {
            _due = LiveFailure.Of(ending);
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
        _receiver?.Close();
    }

    /// <summary>The program's token and a limit, together.</summary>
    private sealed class LimitedTime : IDisposable
    {
        private readonly CancellationTokenSource _limit;
        private readonly CancellationTokenSource _both;

        public LimitedTime(TimeSpan limit, TimeProvider clock, CancellationToken stop)
        {
            _limit = new CancellationTokenSource(limit, clock);
            _both = CancellationTokenSource.CreateLinkedTokenSource(stop, _limit.Token);
        }

        public CancellationToken Token => _both.Token;

        /// <summary>Cancels what still has the token, and disposes of both then.</summary>
        public void GiveUp()
        {
            HubSignIn.StopAndLetGo(_both);
            Dispose();
        }

        public void Dispose()
        {
            _both.Dispose();
            _limit.Dispose();
        }
    }
}
