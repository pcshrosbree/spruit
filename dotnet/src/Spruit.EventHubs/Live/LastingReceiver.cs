using System.Runtime.InteropServices;
using Spruit.EventHubs.Events;
using Spruit.EventHubs.Questions;
using Spruit.EventHubs.Reading;
using Spruit.EventHubs.Retries;

namespace Spruit.EventHubs.Live;

/// <summary>What came of one wait of a <see cref="LastingReceiver"/>: new messages, the end, or nothing because the caller gave the wait up.</summary>
[StructLayout(LayoutKind.Auto)]
internal readonly record struct LastingDelivery
{
    /// <summary>New messages have come.</summary>
    public LastingDelivery(IReadOnlyList<ReadOnlyMemory<byte>> messages) => Messages = messages;

    /// <summary>The read can't go on.</summary>
    public LastingDelivery(LiveFailure failure) => Failure = failure;

    /// <summary>At least one message that the hub had not given before, or null.</summary>
    public IReadOnlyList<ReadOnlyMemory<byte>>? Messages { get; }

    /// <summary>Why it is over, or null.</summary>
    public LiveFailure? Failure { get; }

    /// <summary>The caller gave the wait up, which loses nothing, or closed this.</summary>
    public bool IsGivenUp => Messages is null && Failure is null;
}

/// <summary>How a read opens the hub, and for how long it tries.</summary>
/// <param name="Connector">Opens a receiver.</param>
/// <param name="Strategy">The program's strategy for the hub, or Spruit's own.</param>
/// <param name="Limit">So long Spruit tries. Null for no limit.</param>
/// <param name="Worked">Whether a name and a token have ever worked for this hub. All its reads share it.</param>
/// <param name="Clock">The clock.</param>
/// <param name="Question">Asks how far the partition goes. Null if no read of this hub starts at the newest event or at a number.</param>
internal sealed record HubAccess(
    IHubConnector Connector,
    IRetryStrategy Strategy,
    TimeSpan? Limit,
    StorageMemory Worked,
    TimeProvider Clock,
    IHubQuestion? Question = null
);

/// <summary>
/// A receiver that outlives its connection. After a break it opens the hub again at the last event, and goes on only if the hub gives that event again as it was. The
/// caller gets new messages alone, and hears nothing of the break (decision 0110).
/// </summary>
/// <remarks>
/// For one caller at a time, who closes it only between two calls. If the caller gives a wait up, all stays as it is: an opening goes on, and the next call waits for the same one. Until the hub has given
/// again what it had given before, nothing comes out, and the connection does not count as repaired.
/// </remarks>
/// <param name="access">How to open the hub.</param>
/// <param name="request">What to read.</param>
/// <param name="maxMapEntries">The most application properties that a message may have, and the most annotations.</param>
#pragma warning disable CA1001 // Close lets go of what it holds. The read has no other end.
internal sealed class LastingReceiver(HubAccess access, ReceiverRequest request, int maxMapEntries)
#pragma warning restore CA1001
{
    /// <summary>So long one opening may take (decision 0110, point 4). The wait for the program's credential counts too, unlike there.</summary>
    public static readonly TimeSpan OpeningLimit = TimeSpan.FromSeconds(30);

    /// <summary>So long the hub may take to give the last event again.</summary>
    public static readonly TimeSpan ProofLimit = TimeSpan.FromSeconds(30);

    /// <summary>After so long with an open receiver, the connection counts as repaired, also if no new event has come (decision 0110, point 3).</summary>
    public static readonly TimeSpan RepairedAfter = TimeSpan.FromSeconds(30);

    private readonly HubTries _tries = new(access.Strategy, access.Limit, access.Worked, access.Clock);

    /// <summary>Ends an opening that nobody waits for any more.</summary>
    private readonly CancellationTokenSource _closing = new();

    /// <summary>The opening that is under way, and its limit.</summary>
    private Task<HubOpening>? _opening;
#pragma warning disable IDISP006 // As above.
    private LimitedTime? _openingTime;
#pragma warning restore IDISP006

    private IHubReceiver? _receiver;

    /// <summary>When the receiver was opened, on the clock's own count.</summary>
    private long _openedAt;

    /// <summary>What has to come back first. Null once it has.</summary>
    private PlaceAgain? _proof;

    /// <summary>
    /// Only looks at the messages of the proof, to see which events they are. It remembers the last number, and after a break the numbers begin again at an old one. So
    /// each opening has a new one.
    /// </summary>
    private LiveEventReader? _look;

    /// <summary>New messages that came behind the proof, in the same delivery.</summary>
    private IReadOnlyList<ReadOnlyMemory<byte>>? _rest;

    /// <summary>The strategy has yet to hear that this receiver works.</summary>
    private bool _owesRepair;

    private HubEnding? _lastEnding;

    /// <summary>A receiver has been open in this read.</summary>
    private bool _hasOpened;
    private bool _isClosed;

    /// <summary>Where the hub is opened until <see cref="Last"/> is there. The caller can change it until then.</summary>
    public HubPlace Place { get; set; } = request.Place;

    /// <summary>So many receivers were open. If one more has opened and there is no <see cref="Last"/>, the hub gives its events again from <see cref="Place"/> on.</summary>
    public int Openings { get; private set; }

    /// <summary>The last event of the read, as the hub gave it. Null as long as the hub has given none in this read. The caller sets it.</summary>
    public (EventPosition Position, string Offset)? Last { get; set; }

    /// <summary>The newest event behind <see cref="Last"/> that was reported as unreadable. Null if there is none. The caller sets it.</summary>
    public (EventPosition Position, string Offset)? Unreadable { get; set; }

    /// <summary>Only a break needs it as an object, so a read without one makes none.</summary>
    private static Reference? AsReference((EventPosition Position, string Offset)? one) =>
        one is { } place ? new Reference(place.Position, place.Offset) : null;

    /// <summary>
    /// Why there is no open receiver, for a caller that waits no longer: what failed last, or that the first opening was given up before anything came of it. Null if a
    /// receiver is open. It stays after a close.
    /// </summary>
    public LiveFailure? LastTrouble =>
        _lastEnding is { } ending ? LiveFailure.Of(ending)
        : _hasOpened ? null
        : LiveFailure.Of(new HubEnding(HubEndingKind.GivenUp, HubStep.Name)); // Nothing is known of how far it had got.

    /// <summary>Sees to it that a receiver is open and stands at the right place.</summary>
    /// <param name="stop">Fires when the caller waits no longer.</param>
    /// <returns>Null if it is so. Otherwise the end, or that the wait was given up.</returns>
    /// <exception cref="OutOfMemoryException">There was not enough memory. The caller has to close this then.</exception>
    public async ValueTask<LastingDelivery?> OpenAsync(CancellationToken stop)
    {
        while (!_isClosed)
        {
            LastingDelivery? end =
                _receiver is null ? await ConnectAsync(stop).ConfigureAwait(false)
                : _proof is not null ? await ProveAsync(_receiver, _proof, stop).ConfigureAwait(false)
                : null;
            if (end is not null)
            {
                return end;
            }
            if (_receiver is null && stop.IsCancellationRequested)
            {
                // Each try can fail at once. Without this look, a caller that has given up could wait for all of them.
                return default(LastingDelivery);
            }
            if (_receiver is not null && _proof is null)
            {
                return null;
            }
        }
        return default(LastingDelivery);
    }

    /// <summary>Waits for new messages, or for the end. With the messages, the connection counts as repaired.</summary>
    /// <param name="stop">Fires when the caller waits no longer.</param>
    /// <exception cref="OutOfMemoryException">There was not enough memory. The caller has to close this then.</exception>
    public async ValueTask<LastingDelivery> ReceiveAsync(CancellationToken stop)
    {
        LastingDelivery delivery = await LookAsync(stop).ConfigureAwait(false);
        return delivery.Messages is null ? delivery : Repaired() ?? delivery;
    }

    /// <summary>
    /// The same for the read's first messages. The program can have had their event before this read. Whether something is new, the caller sees, and says so with
    /// <see cref="Repaired"/>.
    /// </summary>
    /// <param name="stop">Fires when the caller waits no longer.</param>
    /// <exception cref="OutOfMemoryException">There was not enough memory. The caller has to close this then.</exception>
    public async ValueTask<LastingDelivery> LookAsync(CancellationToken stop)
    {
        while (true)
        {
            if (await OpenAsync(stop).ConfigureAwait(false) is { } end)
            {
                return end;
            }
            if (_receiver is not { } receiver)
            {
                return default;
            }
            if (_rest is { } rest)
            {
                _rest = null;
                return new LastingDelivery(rest);
            }
            HubDelivery delivery = await TakeAsync(receiver, stop).ConfigureAwait(false);
            if (delivery.Messages is { } messages)
            {
                return new LastingDelivery(messages);
            }
            if (delivery.Ending is { } ending)
            {
                if (HearEnd(ending) is { } over)
                {
                    return over;
                }
                if (stop.IsCancellationRequested)
                {
                    return default;
                }
            }
            else if (stop.IsCancellationRequested)
            {
                return default;
            }
            else if (Repaired() is { } thrown)
            {
                return thrown;
            }
        }
    }

    /// <summary>One step on the way to an open receiver: a wait, or an opening.</summary>
    /// <returns>Why the caller gets nothing. Null to go on.</returns>
    /// <exception cref="OutOfMemoryException">There was not enough memory.</exception>
    private async ValueTask<LastingDelivery?> ConnectAsync(CancellationToken stop)
    {
        switch (_tries.Next())
        {
            case HubTryStep.Over:
                return Exhausted();
            case HubTryStep.Wait:
                return await SleepAsync(_tries.ToWait, stop).ConfigureAwait(false) ? null : default(LastingDelivery);
            default:
                Task<HubOpening> opening = _opening ??= BeginToOpenAsync();
                if (!await HasComeAsync(opening, stop).ConfigureAwait(false))
                {
                    return default(LastingDelivery);
                }
                HubOpening came = await opening.ConfigureAwait(false);
                LetGoOfTheOpening();
                return Take(came);
        }
    }

    private Task<HubOpening> BeginToOpenAsync()
    {
#pragma warning disable IDISP003 // The one before was let go of with its opening.
        _openingTime = new LimitedTime(AtMost(OpeningLimit), access.Clock, _closing.Token);
#pragma warning restore IDISP003
        // It goes on behind the last event. Before there is one, the start is made again.
        ReceiverRequest next = Last is { } last
            ? request with
            {
                Place = HubPlace.At(last.Position.SequenceNumber),
            }
            : request with
            {
                Place = Place,
            };
        return access.Connector.OpenAsync(next, _openingTime.Token);
    }

    /// <summary>What the opening has brought.</summary>
    private LastingDelivery? Take(HubOpening came)
    {
        if (came.Receiver is not { } receiver)
        {
            HubEnding ending = came.Ending ?? new HubEnding(HubEndingKind.Other, HubStep.OpeningLink);
            NoteWhatWorked(ending);
            return HearEnd(ending);
        }
        access.Worked.TokenCame();
        access.Worked.NameWasFound();
        _receiver = receiver;
        _lastEnding = null;
        _hasOpened = true;
        Openings++;
        _openedAt = access.Clock.GetTimestamp();
        _owesRepair = true;
        _proof = new PlaceAgain(AsReference(Last), AsReference(Unreadable));
        _look = new LiveEventReader(new EventResolver(), maxMapEntries);
        if (_proof.NeedsNothing)
        {
            IsProven();
        }
        return null;
    }

    /// <summary>The token comes first, and then the name (<see cref="HubConnector"/>).</summary>
    private void NoteWhatWorked(HubEnding ending)
    {
        bool hasConnected = ending.Connection is not null || ending.Step is HubStep.Tcp or HubStep.Tls;
        if (hasConnected || ending.Step is HubStep.Name)
        {
            access.Worked.TokenCame();
        }
        if (hasConnected)
        {
            access.Worked.NameWasFound();
        }
    }

    /// <summary>Takes one delivery on the way to the proof.</summary>
    /// <exception cref="OutOfMemoryException">There was not enough memory.</exception>
    private async ValueTask<LastingDelivery?> ProveAsync(
        IHubReceiver receiver,
        PlaceAgain proof,
        CancellationToken stop
    )
    {
        TimeSpan left = AtMost(LeftOf(ProofLimit));
        HubDelivery delivery = await WithinAsync(receiver, left, stop).ConfigureAwait(false);
        if (delivery.Messages is { } messages)
        {
            return Compare(proof, _look!, messages); // It comes with the proof.
        }
        if (delivery.Ending is { } ending)
        {
            return HearEnd(ending);
        }
        if (stop.IsCancellationRequested)
        {
            return default(LastingDelivery);
        }
        // An open receiver without the last event is a failed try, like an opening that takes too long.
        return HearEnd(new HubEnding(HubEndingKind.GivenUp, HubStep.Receiving, Connection: receiver.Connection));
    }

    private LastingDelivery? Compare(
        PlaceAgain proof,
        LiveEventReader look,
        IReadOnlyList<ReadOnlyMemory<byte>> messages
    )
    {
        for (int at = 0; at < messages.Count; at++)
        {
            LiveReading reading = look.Read(messages[at].Span);
            if (reading.Error is { } error)
            {
                return EndByAnswer(LiveFailure.Of(error));
            }
            (Reference came, bool isReadable) = Which(reading);
            switch (proof.Take(came, isReadable))
            {
                case PlaceAgainStep.Proven:
                    _rest = at + 1 < messages.Count ? [.. messages.Skip(at + 1)] : null;
                    IsProven();
                    return null;
                case PlaceAgainStep.Another:
                    return EndByAnswer(LiveFailure.Of(new PlaceLost(proof.Awaited!, came))); // There is one, or nothing would have to be proven.
                default:
                    break;
            }
        }
        return null;
    }

    /// <summary>Which event a message is that names one.</summary>
    public static (Reference Event, bool IsReadable) Which(LiveReading reading)
    {
        if (reading.Event is { } found)
        {
            return (new Reference(new EventPosition(found.SequenceNumber, found.EnqueuedTime), found.Offset), true);
        }
        UnreadableEvent unreadable = reading.Unreadable.GetValueOrDefault();
        return (new Reference(unreadable.Position, unreadable.Offset), false);
    }

    private void IsProven()
    {
        _proof = null;
        _look = null;
        _tries.StandStill();
    }

    /// <summary>Waits for messages, until the connection counts as repaired if it does not yet.</summary>
    /// <exception cref="OutOfMemoryException">There was not enough memory.</exception>
    private ValueTask<HubDelivery> TakeAsync(IHubReceiver receiver, CancellationToken stop) =>
        _owesRepair ? WithinAsync(receiver, LeftOf(RepairedAfter), stop) : receiver.ReceiveAsync(stop);

    /// <summary>A receiver has ended, or did not open.</summary>
    /// <returns>The end of the read. Null if there is another try.</returns>
    private LastingDelivery? HearEnd(HubEnding ending)
    {
        LetGoOfTheReceiver();
        _lastEnding = ending;
        if (HubTryFailure.Of(ending) is { } why)
        {
            if (ending.Kind is HubEndingKind.GivenUp && _tries.Left <= TimeSpan.Zero)
            {
                // It was cut short by the end of all tries, so nobody knows what would have come of it.
                _tries.Stop(isCancelled: false);
            }
            else
            {
                _tries.Failed(why);
            }
            return null;
        }
        // Where the hub refuses the place of an event that it had given, the place is lost.
        return EndByAnswer(
            ending.Kind is HubEndingKind.PlaceRefused && AsReference(Last) is { } last
                ? LiveFailure.Of(new PlaceLost(last, Found: null))
                : LiveFailure.Of(ending)
        );
    }

    /// <summary>The hub's answer ends the read. What the strategy throws as it hears of that goes first.</summary>
    private LastingDelivery EndByAnswer(LiveFailure failure)
    {
        LetGoOfTheReceiver();
        _tries.Answered();
        return _tries.End is null ? new LastingDelivery(failure) : Exhausted();
    }

    /// <summary>An event has come that the program has not had, or the receiver has been open for long enough. The strategy hears so once for each request.</summary>
    /// <returns>The end, if the strategy throws. Null otherwise.</returns>
    public LastingDelivery? Repaired()
    {
        if (!_owesRepair)
        {
            return null;
        }
        _owesRepair = false;
        _tries.Answered();
        if (_tries.End is null)
        {
            return null;
        }
        LetGoOfTheReceiver();
        return Exhausted();
    }

    /// <summary>There is no other try.</summary>
    private LastingDelivery Exhausted() => new(LiveFailure.Of(_lastEnding, _tries.End.GetValueOrDefault()));

    /// <summary>What is left of this time since the receiver was opened.</summary>
    private TimeSpan LeftOf(TimeSpan whole) =>
        TimeSpan.FromTicks(Math.Max(0, whole.Ticks - access.Clock.GetElapsedTime(_openedAt).Ticks));

    /// <summary>This time, or what is left for all tries if that is less.</summary>
    private TimeSpan AtMost(TimeSpan time) =>
        _tries.Left is { } left && left < time ? TimeSpan.FromTicks(Math.Max(0, left.Ticks)) : time;

    /// <summary>Waits for a delivery so long. One that is there by the end counts.</summary>
    /// <exception cref="OutOfMemoryException">There was not enough memory.</exception>
    private async ValueTask<HubDelivery> WithinAsync(IHubReceiver receiver, TimeSpan time, CancellationToken stop)
    {
#pragma warning disable CA2000, IDISP001 // Each way out of here disposes of it.
        LimitedTime limited = new(time, access.Clock, stop);
#pragma warning restore CA2000, IDISP001
        bool hasLeft = false;
        try
        {
            return await receiver.ReceiveAsync(limited.Token).ConfigureAwait(false);
        }
        catch (OutOfMemoryException)
        {
            // If memory is lacking just as this method begins to wait, the finally below may not run.
            hasLeft = true;
            limited.Dispose();
            throw;
        }
        finally
        {
            if (!hasLeft)
            {
                limited.Dispose();
            }
        }
    }

    /// <summary>Waits so long.</summary>
    /// <returns>False if the caller gave it up.</returns>
    private async ValueTask<bool> SleepAsync(TimeSpan time, CancellationToken stop)
    {
        RequestWait wait = new(access.Clock, access.Clock.GetTimestamp(), time, countsSilence: false, stop);
        await using (wait.ConfigureAwait(false))
        {
            return await wait.SettledAsync().ConfigureAwait(false) is not WaitEnd.Cancelled;
        }
    }

    /// <summary>Waits until this is over. It goes on also if the caller waits no longer.</summary>
    /// <returns>False if the caller gave it up.</returns>
    internal static async ValueTask<bool> HasComeAsync(Task work, CancellationToken stop)
    {
#pragma warning disable Ex0100 // It is told to throw nothing.
        await work.WaitAsync(stop).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
#pragma warning restore Ex0100
        return work.IsCompleted;
    }

    private void LetGoOfTheOpening()
    {
        _opening = null;
        _openingTime?.Dispose();
        _openingTime = null;
    }

    private void LetGoOfTheReceiver()
    {
        IHubReceiver? receiver = _receiver;
        _receiver = null;
        _proof = null;
        _look = null;
        _rest = null;
        _owesRepair = false;
        receiver?.Close();
    }

    /// <summary>
    /// Closes the receiver, and ends an opening that is under way. If that opens a receiver all the same, it is closed as soon as it is there. To do it twice does no
    /// harm.
    /// </summary>
    public void Close()
    {
        if (_isClosed)
        {
            return;
        }
        _isClosed = true;
        LetGoOfTheReceiver();
        HubSignIn.StopAndLetGo(_closing);
        if (_opening is { } opening)
        {
            HubReader.CloseOnceThere(opening);
        }
        LetGoOfTheOpening();
        _tries.Stop(isCancelled: true);
    }
}
