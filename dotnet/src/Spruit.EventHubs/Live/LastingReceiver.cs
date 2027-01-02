using System.Runtime.InteropServices;
using Spruit.EventHubs.Connecting;
using Spruit.EventHubs.Events;
using Spruit.EventHubs.Questions;
using Spruit.EventHubs.Reading;
using Spruit.EventHubs.Retries;

namespace Spruit.EventHubs.Live;

/// <summary>The hub no longer has the last event of the read, and gives a later one first.</summary>
/// <param name="Number">The number of that one.</param>
/// <param name="Found">That event. Null if its time can't be used.</param>
internal sealed record PlaceGone(long Number, EventPosition? Found);

/// <summary>
/// What came of one wait of a <see cref="LastingReceiver"/>: new messages, the end, that events have gone, or nothing because the caller gave the wait up.
/// </summary>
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

    /// <summary>What the strategy has thrown as it heard of the answer behind <see cref="Failure"/>. Null if it hasn't. Which of the two the program hears of is the caller's to say.</summary>
    public LiveFailure? Thrown { get; init; }

    /// <summary>
    /// The hub has removed everything that it had behind the last event, or from the start on, and nothing has come since. It is said once, and the read goes on (decision 0166).
    /// </summary>
    public bool IsGone { get; private init; }

    /// <summary>
    /// Events can be missing before what came: before the first of the messages, or before the message that ends the read. Null if the hub still had the last event, or if no gap item
    /// is due.
    /// </summary>
    public PlaceGone? Lost { get; init; }

    /// <summary>All has gone.</summary>
    public static LastingDelivery Gone => new() { IsGone = true };

    /// <summary>The caller gave the wait up, which loses nothing, or closed this.</summary>
    public bool IsGivenUp => Messages is null && Failure is null && !IsGone;
}

/// <summary>How a read opens the hub, and for how long it tries.</summary>
/// <param name="Connector">Opens a receiver.</param>
/// <param name="Strategy">The program's strategy for the hub, or Spruit's own.</param>
/// <param name="Limit">So long Spruit tries. Null for no limit.</param>
/// <param name="Worked">Whether a name and a token have ever worked for this hub. All its reads share it.</param>
/// <param name="Clock">The clock.</param>
/// <param name="Question">Asks how far the partition goes: for some starts, at a jump in the numbers, and if nothing comes.</param>
internal sealed record HubAccess(
    IHubConnector Connector,
    IRetryStrategy Strategy,
    TimeSpan? Limit,
    StorageMemory Worked,
    TimeProvider Clock,
    IHubQuestion Question
)
{
    /// <summary>So long a live link may bring nothing before the hub is asked.</summary>
    public SilenceTime Silence { get; init; } = SilenceTime.Default;
}

/// <summary>
/// A receiver that outlives its connection. After a break it opens the hub again at the last event. The caller gets new messages alone, and hears nothing of the break (decision 0110),
/// unless the hub no longer has that event: then it hears that events can be missing. If the hub gives anything else, the read ends.
/// </summary>
/// <remarks>
/// For one caller at a time, who closes it only between two calls. If the caller gives a wait up, all stays as it is: an opening goes on, and the next call waits for the same one. Until one of
/// these holds, no message comes out, and the connection does not count as repaired.
/// </remarks>
/// <param name="access">How to open the hub.</param>
/// <param name="request">What to read.</param>
/// <param name="maxMapEntries">The most application properties that a message may have, and the most annotations.</param>
/// <param name="silence">What follows if the hub gives nothing. It is closed with this.</param>
#pragma warning disable CA1001 // Close lets go of what it holds. The read has no other end.
internal sealed class LastingReceiver(HubAccess access, ReceiverRequest request, int maxMapEntries, SilentLink silence)
#pragma warning restore CA1001
{
    /// <summary>So long one opening may take (decision 0110, point 4). The wait for the program's credential counts too, unlike there.</summary>
    public static readonly TimeSpan OpeningLimit = TimeSpan.FromSeconds(30);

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

    /// <summary>The connection on which a receiver fell silent last. It can be dead without a word, so no new receiver uses it (decision 0110, point 6).</summary>
    private long? _silentConnection = request.AvoidConnection;

    /// <summary>When the receiver was opened, on the clock's own count.</summary>
    private long _openedAt;

    /// <summary>So often a receiver has brought nothing in its time, or a try has failed. Only that it has changed says something: a silence that is also a failed try counts for both.</summary>
    public int Waits { get; private set; }

    /// <summary>What has to come back first. Null once it has.</summary>
    private PlaceAgain? _proof;

    /// <summary>
    /// Why the receiver was opened anew after a silence, and what the hub had named: whatever comes first now, or that nothing does, says what the silence means. Null if there is
    /// no such look.
    /// </summary>
    private (NewestMeans Why, PartitionRange? Named)? _sought;

    /// <summary>
    /// The hub was opened again at a resume, and the read has no event yet. So something has to come within the answer time, or the hub is asked (decision 0166, point 7). What comes, the caller
    /// compares with the checkpoint's event. False once something has come, or the hub's answer has settled it.
    /// </summary>
    private bool _awaitsStart;

    /// <summary>
    /// Only looks at the messages of the proof, to see which events they are. It remembers the last number, and after a break the numbers begin again at an old one. So
    /// each opening has a new one.
    /// </summary>
    private LiveEventReader? _look;

    /// <summary>New messages that came with the proof of the place, or with the sign that it is lost.</summary>
    private LastingDelivery? _rest;

    /// <summary>The strategy has yet to hear that this receiver works.</summary>
    private bool _owesRepair;

    private HubEnding? _lastEnding;

    /// <summary>The silence was over at the last step already.</summary>
    private bool _wasSilent;

    /// <summary>A receiver has been open in this read.</summary>
    private bool _hasOpened;
    private bool _isClosed;

    /// <summary>Where the hub is opened until one of the two events below is there, but for a look at the newest event of the start. The caller can change it until then.</summary>
    public HubPlace Place { get; set; } = request.Place;

    /// <summary>So many receivers were open. If one more has opened and there is neither of the two events below, the hub gives its events again from <see cref="Place"/> on.</summary>
    public int Openings { get; private set; }

    /// <summary>
    /// The last event of the read, as the hub gave it. Or that of the checkpoint, once a later one was reported as unreadable, also if the hub no longer has it (decision 0171). Null as
    /// long as there is neither. The caller sets it.
    /// </summary>
    public (EventPosition Position, string Offset)? Last { get; set; }

    /// <summary>The newest event behind <see cref="Last"/> that was reported as unreadable. Null if there is none. The caller sets it.</summary>
    public (EventPosition Position, string Offset)? Unreadable { get; set; }

    /// <summary>The one of these two at which the hub is opened again (decision 0171). Null if that is at <see cref="Place"/>.</summary>
    private (EventPosition Position, string Offset)? OpensAt => Last ?? Unreadable;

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

    /// <summary>
    /// The receiver is open, and something has to come from it within the answer time. Whoever only looks whether the hub has the start has a time of their own for that.
    /// </summary>
    private bool IsLooking =>
        _sought is not null || _proof is { NeedNotComeBack: false } || (_awaitsStart && silence.Counts);

    /// <summary>What the hub's newest event is held against.</summary>
    private SilentPlace Reached =>
        (Unreadable ?? Last) is var (last, _)
            ? new SilentPlace(last, IsDue: false, From: null, Newest: null)
            : silence.Start;

    /// <summary>Sees to it that a receiver is open and stands at the right place.</summary>
    /// <param name="stop">Fires when the caller waits no longer.</param>
    /// <returns>Null if it is so. Otherwise the end, or that the wait was given up.</returns>
    /// <exception cref="OutOfMemoryException">There was not enough memory. The caller has to close this then.</exception>
    public async ValueTask<LastingDelivery?> OpenAsync(CancellationToken stop)
    {
        while (!_isClosed)
        {
            LastingDelivery? end = EndByQuestion();
            end ??=
                _receiver is null ? await ConnectAsync(stop).ConfigureAwait(false)
                : IsLooking ? await FindAsync(_receiver, stop).ConfigureAwait(false)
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
            if (_receiver is not null && !IsLooking)
            {
                return EndByQuestion();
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
        if (delivery.Messages is null || Repaired() is not { } over)
        {
            return delivery;
        }
        // The events stay out. What is missing in front of them is known all the same.
        return over with { Lost = delivery.Lost, Thrown = over.Failure };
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
                return rest;
            }
            RangeReply? reply = null;
            HubDelivery delivery;
            if (IsSilent())
            {
                (delivery, reply) = await AskAsync(receiver, stop).ConfigureAwait(false);
            }
            else
            {
                delivery = await TakeAsync(receiver, stop).ConfigureAwait(false);
            }
            LastingDelivery? over = null;
            if (delivery.Messages is { } messages)
            {
                EndSilence();
                if (_proof is null)
                {
                    _awaitsStart = false; // It can be set still if somebody has only looked so far.
                    return new LastingDelivery(messages);
                }
                over = Compare(_proof, _look!, messages); // It comes with the proof.
            }
            else if (delivery.Ending is { } ending)
            {
                over = HearEndOrThrow(ending);
            }
            else if (reply is not null)
            {
                over = HearNewest(reply);
            }
            else if (!stop.IsCancellationRequested && _owesRepair && LeftOf(RepairedAfter) <= TimeSpan.Zero)
            {
                over = Repaired();
            }
            if (over is not null)
            {
                return over.GetValueOrDefault();
            }
            if (stop.IsCancellationRequested && _rest is null)
            {
                return default;
            }
        }
    }

    /// <summary>Whether the silence is over. Each one counts once as a wait, by its own end and not by what comes of the question.</summary>
    private bool IsSilent()
    {
        bool isSilent = silence.Counts && silence.Steps.IsOver;
        if (isSilent && !_wasSilent)
        {
            Waits++;
        }
        _wasSilent = isSilent;
        return isSilent;
    }

    /// <summary>Something has come. It can have come just as the time was over, and then that counts as a wait too.</summary>
    private void EndSilence()
    {
        _ = IsSilent();
        silence.Steps.BeginAnew();
    }

    /// <summary>
    /// Asks the hub for its newest event, and goes on to receive meanwhile. What comes from the receiver goes first: then the question is given up. An answer that was there by then is remembered, but not handed on.
    /// </summary>
    /// <returns>What came from the receiver, and the reply if nothing did. Neither if the caller gave the wait up: then the question goes on.</returns>
    /// <exception cref="OutOfMemoryException">There was not enough memory.</exception>
    private async ValueTask<(HubDelivery Delivery, RangeReply? Reply)> AskAsync(
        IHubReceiver receiver,
        CancellationToken stop
    )
    {
#pragma warning disable CA2000, IDISP001 // It is let go of as soon as one of the two is there. If memory is lacking, the read ends.
        CancellationTokenSource either = CancellationTokenSource.CreateLinkedTokenSource(stop);
#pragma warning restore CA2000, IDISP001
        Task<HubDelivery> coming = receiver.ReceiveAsync(either.Token).AsTask();
        Task<RangeReply?> asking = silence.AskAsync(either.Token).AsTask();
        await Task.WhenAny(coming, asking).ConfigureAwait(false);
        HubSignIn.StopAndLetGo(either);
        try
        {
            RangeReply? reply = await asking.ConfigureAwait(false);
            HubDelivery delivery = await coming.ConfigureAwait(false);
            if (delivery.IsGivenUp)
            {
                return (delivery, reply);
            }
            await silence.GiveUpAsync().ConfigureAwait(false);
            return (delivery, null);
        }
        catch (OutOfMemoryException)
        {
            LeftBehind.LookAt(coming);
            throw;
        }
    }

    /// <summary>The hub has answered in a silence, or has given no answer.</summary>
    /// <returns>The end of the read. Null if it goes on: with the same receiver, or with another look.</returns>
    private LastingDelivery? HearNewest(RangeReply reply)
    {
        silence.Steps.BeginAnew();
        if (reply.Answer is not { } answer)
        {
            return null;
        }
        NewestMeans means = silence.Steps.Judge(Reached, answer.Range);
        if (silence.IsAtSwitch && means is not NewestMeans.Later)
        {
            return null;
        }
        switch (means)
        {
            case NewestMeans.Quiet:
                silence.IsConfirmed = Reached.Last is not null;
                break;
            case NewestMeans.AnotherHistory:
                return EndByAnswer(AnotherHistory(answer.Range));
            default:
                _silentConnection = _receiver?.Connection;
                if (_owesRepair && !silence.Steps.Covers)
                {
                    // It fell silent before the repair, so the try has failed (ITEM-25), but for an open gap item. There is another try, or the next opening says that there is none.
                    HearEnd(new HubEnding(HubEndingKind.GivenUp, HubStep.Receiving, Connection: _silentConnection));
                }
                else
                {
                    LetGoOfTheReceiver();
                }
                _sought = (means, answer.Range);
                break;
        }
        return null;
    }

    /// <summary>The hub has another event than <see cref="SilentPlace.Newest"/>, or says that the partition never had one.</summary>
    /// <param name="found">What it names now. Null if it says that the partition never had an event.</param>
    private LiveFailure AnotherHistory(PartitionRange? found) =>
        new Reference(silence.Start.Newest.GetValueOrDefault(), silence.NewestOffset) is var newest && found is null
            ? LiveFailure.Of(new PlaceLost(newest, Found: null))
            : LiveFailure.Of(
                new Mismatch(
                    newest,
                    new Reference(new EventPosition(found.NewestNumber, found.NewestTime), found.NewestOffset)
                )
            );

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
        // It goes on behind the last event, or behind the newest one that was reported. Before there is one, the start is made again.
        silence.Opens?.Invoke();
        ReceiverRequest next = request with
        {
            Place =
                _sought is { Why: NewestMeans.BeforeNewest } && silence.Start.Newest is { } newest
                    ? HubPlace.At(newest.SequenceNumber)
                : OpensAt is { } known ? HubPlace.At(known.Position.SequenceNumber)
                : Place,
            AvoidConnection = _silentConnection,
        };
        return access.Connector.OpenAsync(next, _openingTime.Token);
    }

    /// <summary>What the opening has brought.</summary>
    /// <exception cref="OutOfMemoryException">There was not enough memory for the token.</exception>
    private LastingDelivery? Take(HubOpening came)
    {
        if (came.Receiver is not { } receiver)
        {
            HubEnding ending = came.Ending ?? new HubEnding(HubEndingKind.Other, HubStep.OpeningLink);
            NoteWhatWorked(ending);
            if (came.Thrown is { } thrown)
            {
                // No try went out. So the strategy hears of this opening only once the caller closes this.
                _lastEnding = ending;
                return new LastingDelivery(LiveFailure.Of(ending, thrown));
            }
            return HearEndOrThrow(ending);
        }
        access.Worked.TokenCame();
        access.Worked.NameWasFound();
        _receiver = receiver;
        _lastEnding = null;
        bool isAgain = _hasOpened;
        _hasOpened = true;
        Openings++;
        _openedAt = access.Clock.GetTimestamp();
        _owesRepair = true;
        silence.IsConfirmed = false;
        _proof = new PlaceAgain(AsReference(Last), AsReference(Unreadable)) { NeedNotComeBack = silence.Steps.Covers };
        _look = new LiveEventReader(new EventResolver(), maxMapEntries);
        if (_proof.NeedsNothing)
        {
            _proof = null;
            // At a switch after a stall, one more empty look isn't enough: that begins anew (decision 0187, point 3).
            _awaitsStart = isAgain && silence.Start.Last is not null && !silence.Steps.Covers && !silence.IsAtSwitch;
        }
        if (!IsLooking)
        {
            _tries.StandStill();
            if (silence.IsAtSwitch)
            {
                silence.Steps.BeginWith(silence.AnswerTime);
            }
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

    /// <summary>One step of a look: takes a delivery, or finds out what it means that none comes.</summary>
    /// <returns>Why the caller gets nothing more here. Null to go on.</returns>
    /// <exception cref="OutOfMemoryException">There was not enough memory.</exception>
    private async ValueTask<LastingDelivery?> FindAsync(IHubReceiver receiver, CancellationToken stop)
    {
        TimeSpan left = LeftOf(silence.AnswerTime);
        bool isCutShort = AtMost(left) < left;
        HubDelivery delivery = await WithinAsync(receiver, AtMost(left), stop).ConfigureAwait(false);
        RangeReply? reply = null;
        if (delivery.IsGivenUp && !stop.IsCancellationRequested && _sought is null && !isCutShort)
        {
            (delivery, reply) = await AskAsync(receiver, stop).ConfigureAwait(false);
        }
        if (!delivery.IsGivenUp)
        {
            // An earlier call can have left its question under way. The answer to that is as old as this look, and the next silence must not take it for its own.
            await silence.GiveUpAsync().ConfigureAwait(false);
        }
        if (delivery.Messages is { } messages)
        {
            return HearFirst(messages);
        }
        if (delivery.Ending is { } ending)
        {
            return HearEndOrThrow(ending);
        }
        if (stop.IsCancellationRequested && reply is null)
        {
            return default(LastingDelivery);
        }
        return isCutShort ? HearSilence(receiver) : HearNothing(receiver, reply);
    }

    /// <summary>The first messages of a look.</summary>
    private LastingDelivery? HearFirst(IReadOnlyList<ReadOnlyMemory<byte>> messages)
    {
        silence.Steps.BeginAnew();
        if (_sought is (NewestMeans.BeforeNewest, _))
        {
            return CompareWithNewest(messages);
        }
        if (_proof is not null)
        {
            return Compare(_proof, _look!, messages); // It comes with the proof.
        }
        _rest = new LastingDelivery(messages);
        IsProven();
        return null;
    }

    /// <summary>
    /// The hub had named less than <see cref="SilentPlace.Newest"/>, another event under that number, or none at all, and was opened at that event. That one, or a later one, says nothing against the start. If
    /// the start is at this very place, the receiver stays, and all that it has brought counts (decision 0185). Otherwise the hub is opened at the start again, since it can still hold events from there on, and
    /// what came here is let go. If an event with no greater number can't be compared, the read ends.
    /// </summary>
    private LastingDelivery? CompareWithNewest(IReadOnlyList<ReadOnlyMemory<byte>> messages)
    {
        LiveReading reading = _look!.Read(messages[0].Span);
        if (reading.Error is { } error && !(error.SequenceNumber > silence.Start.Newest?.SequenceNumber))
        {
            return EndByAnswer(
                silence.Start.Newest is { } newestThen
                && new Reference(newestThen, silence.NewestOffset) is var known
                && WithoutOffset(error, known) is { } another
                    ? LiveFailure.Of(new Mismatch(known, another))
                    : LiveFailure.Of(error)
            );
        }
        if (
            reading.Error is null
            && silence.Start.Newest is { } newest
            && Which(reading).Event is var found
            && found.Position.SequenceNumber <= newest.SequenceNumber
        )
        {
            if (!SilenceSteps.IsSame(found.Position, newest))
            {
                return EndByAnswer(LiveFailure.Of(new Mismatch(new Reference(newest, silence.NewestOffset), found)));
            }
            silence.BringsNewest?.Invoke();
        }
        if (silence.Start.Newest is { } looked && Place.IsAt(looked.SequenceNumber))
        {
            _rest = new LastingDelivery(messages);
            IsProven();
            return null;
        }
        // The program doesn't get these from here, but the hub has returned them.
        for (int at = 0; at < messages.Count; at++)
        {
            silence.Shows?.Invoke(at == 0 ? reading : _look.Read(messages[at].Span));
        }
        LetGoOfTheReceiver();
        return null;
    }

    /// <summary>A look has brought nothing within the answer time.</summary>
    /// <param name="receiver">The receiver of the look. It stays open unless the try has failed.</param>
    /// <param name="reply">What the hub said after a break. Null in a look after a silence: there it has been asked before.</param>
    private LastingDelivery? HearNothing(IHubReceiver receiver, RangeReply? reply)
    {
        Waits++;
        SilentPlace place = Reached;
        PartitionRange? named = reply is null ? _sought?.Named : reply.Answer?.Range;
        NewestMeans? means =
            reply is null ? _sought?.Why
            : reply.Answer is null ? null
            : silence.Steps.Judge(place, named);
        EmptyLook follows = silence.Steps.LookedInVain(place, means, named);
        if (follows is EmptyLook.Failed)
        {
            return HearSilence(receiver);
        }
        silence.IsConfirmed = means is NewestMeans.Quiet && place.Last is not null;
        silence.Steps.BeginAnew();
        _sought = null;
        _awaitsStart = false;
        if (_proof is not null)
        {
            _proof.NeedNotComeBack = true;
        }
        _tries.StandStill();
        return follows is EmptyLook.Gone ? LastingDelivery.Gone : null;
    }

    /// <summary>An open receiver without the last event is a failed try, like an opening that takes too long.</summary>
    private LastingDelivery? HearSilence(IHubReceiver receiver)
    {
        _silentConnection = receiver.Connection;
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
                PlaceGone? gone =
                    error.SequenceNumber is { } number && proof.IsLostAt(number)
                        ? new PlaceGone(number, error.EnqueuedTime is { } time ? new EventPosition(number, time) : null)
                        : null;
                return EndByAnswer(LiveFailure.Of(error), gone);
            }
            (Reference came, bool isReadable) = Which(reading);
            PlaceAgainStep step = proof.Take(came, isReadable);
            switch (step)
            {
                case PlaceAgainStep.Proven:
                case PlaceAgainStep.New:
                case PlaceAgainStep.Lost:
                    int next = step is PlaceAgainStep.Proven ? at + 1 : at;
                    PlaceGone? lost =
                        step is PlaceAgainStep.Lost ? new PlaceGone(came.Position.SequenceNumber, came.Position) : null;
                    _rest =
                        next < messages.Count ? new LastingDelivery([.. messages.Skip(next)]) { Lost = lost } : null;
                    IsProven();
                    return null;
                case PlaceAgainStep.Mismatch:
                    return EndByAnswer(LiveFailure.Of(new Mismatch(proof.Awaited!, came))); // It is the one with that number.
                case PlaceAgainStep.Falls:
                    LiveError falls = new(
                        LiveFault.SequenceNumberNotRising,
                        came.Position.SequenceNumber,
                        came.Position.EnqueuedTime
                    );
                    return EndByAnswer(LiveFailure.Of(falls));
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

    /// <summary>
    /// The event of this error, if it has the number of a known one and another time, and only its offset can't be used. At a start, that is enough to show another history, as long as the known one has an
    /// offset (decision 0182). Null otherwise: then nobody can tell which event it is.
    /// </summary>
    public static Reference? WithoutOffset(LiveError error, Reference known) =>
        known.Offset.Length > 0
        && error.SequenceNumber == known.Position.SequenceNumber
        && error.EnqueuedTime is { } time
        && !SilenceSteps.IsSame(new EventPosition(known.Position.SequenceNumber, time), known.Position)
            ? new Reference(new EventPosition(known.Position.SequenceNumber, time), "")
            : null;

    private void IsProven()
    {
        _sought = null;
        _awaitsStart = false;
        _proof = null;
        _look = null;
        _tries.StandStill();
    }

    /// <summary>Waits for messages, until the connection counts as repaired if it does not yet, and until the silence is over.</summary>
    /// <exception cref="OutOfMemoryException">There was not enough memory.</exception>
    private async ValueTask<HubDelivery> TakeAsync(IHubReceiver receiver, CancellationToken stop)
    {
        // What is there already needs no timer. A call that has been given up takes it, and waits for nothing.
        HubDelivery there = await receiver.ReceiveAsync(new CancellationToken(canceled: true)).ConfigureAwait(false);
        if (!there.IsGivenUp)
        {
            return there;
        }
        TimeSpan? left = _owesRepair ? LeftOf(RepairedAfter) : null;
        if (silence.Counts && !(left < silence.Steps.Left))
        {
            left = silence.Steps.Left;
        }
        long began = access.Clock.GetTimestamp();
        HubDelivery delivery = left is { } time
            ? await WithinAsync(receiver, time, stop).ConfigureAwait(false)
            : await receiver.ReceiveAsync(stop).ConfigureAwait(false);
        if (silence.Counts)
        {
            silence.Steps.Passed(access.Clock.GetElapsedTime(began));
        }
        return delivery;
    }

    /// <summary>A receiver has ended, or did not open.</summary>
    /// <returns>The end of the read. Null if there is another try.</returns>
    private LastingDelivery? HearEnd(HubEnding ending)
    {
        if (_sought is (NewestMeans.BeforeNewest, var named) && ending.Kind is HubEndingKind.PlaceRefused)
        {
            // In one history, the hub never refuses the place of an event that it has named.
            return EndByAnswer(AnotherHistory(named));
        }
        // A look at SilentPlace.Newest isn't over before something says what has become of that. The next try looks there again.
        (NewestMeans, PartitionRange?)? unfinished = _sought is (NewestMeans.BeforeNewest, _) ? _sought : null;
        LetGoOfTheReceiver();
        _lastEnding = ending;
        if (HubTryFailure.Of(ending) is { } why)
        {
            Waits++;
            _sought = unfinished;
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
            ending.Kind is HubEndingKind.PlaceRefused && AsReference(OpensAt) is { } known
                ? LiveFailure.Of(new PlaceLost(known, Found: null))
                : LiveFailure.Of(ending)
        );
    }

    /// <summary>The same for what the connector or the receiver says. If memory ran out for a token, that ends the read, and there is no other try (decision 0132, point 7).</summary>
    /// <exception cref="OutOfMemoryException">There was not enough memory for a token.</exception>
    private LastingDelivery? HearEndOrThrow(HubEnding ending)
    {
        if (ending.Kind is not HubEndingKind.TokenLacksMemory)
        {
            return HearEnd(ending);
        }
        if (ending.Connection is not null)
        {
            // If the opening still waits for its outcome, it has failed (decision 0148, point 1). Without a connection, no try went out. The strategy hears which of the two once the caller closes this.
            _tries.Failed(RetryFailure.BrokenOff);
        }
#pragma warning disable CA2201, MA0012 // As in every other read (decisions 0043 and 0074). The runtime's own has ended the opening or the receiver, which hand on values alone.
        throw new OutOfMemoryException();
#pragma warning restore CA2201, MA0012
    }

    /// <summary>
    /// The question in a silence has failed so that the read ends (decision 0166, point 6). New messages that came beside it go out first. It says nothing of the receiver. So the strategy hears of that
    /// request only once the caller closes this: it was given up.
    /// </summary>
    /// <returns>Null if there was no such failure, and as long as there are such messages.</returns>
    private LastingDelivery? EndByQuestion() =>
        _rest is null && silence.End is { } end ? new LastingDelivery(end) : null;

    /// <summary>The hub's answer ends the read. What the strategy throws as it hears of that goes along (decision 0200, point 3).</summary>
    /// <param name="failure">What the answer says.</param>
    /// <param name="lost">What it shows to be missing in front of that.</param>
    private LastingDelivery EndByAnswer(LiveFailure failure, PlaceGone? lost = null)
    {
        LetGoOfTheReceiver();
        _tries.Answered();
        return new LastingDelivery(failure) { Lost = lost, Thrown = _tries.End is null ? null : Exhausted().Failure };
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
        _sought = null;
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
        silence.Close();
        HubSignIn.StopAndLetGo(_closing);
        if (_opening is { } opening)
        {
            HubReader.CloseOnceThere(opening);
        }
        LetGoOfTheOpening();
        _tries.Stop(isCancelled: true);
    }
}
