using Spruit.EventHubs.Connecting;
using Spruit.EventHubs.Events;
using Spruit.EventHubs.Questions;
using Spruit.EventHubs.Reading;

namespace Spruit.EventHubs.Live;

/// <summary>
/// Reads one partition from the hub, item after item, and opens the hub again after a break. For one caller at a time. The read from files and hub (<see cref="PartitionReader"/>) uses it, and no program can.
/// </summary>
/// <remarks>
/// After a break it goes on if the hub gives the last event again as it was or names it as its newest one, or if a gap item covers what comes next. If the hub no longer has that event
/// and gives a later one, a gap item says so (ITEM-18, "A lost place"). Otherwise the read ends with an error of its own, also where decision 0110 would look for another place. It reads nothing ahead beside what the receiver may hold and the one delivery that it goes through.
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
    private readonly SilentLink _silence;
    private readonly int _maxMapEntries;

    /// <summary>Asks how far the partition goes, before the hub is opened and once more about the time before the first event. Null if the start doesn't need that.</summary>
    private readonly LastingQuestion? _question;

    /// <summary>
    /// What <see cref="_question"/> goes through: it asks again after a failure that another try can help, and after an answer that is too old. Null if there is no such question.
    /// </summary>
    private readonly RepeatedQuestion? _repeated;

    /// <summary>The number of the caller's own first event. Null if the caller has named none.</summary>
    private long? _own;

    /// <summary>The caller's first event from the start on. The stream begins with it, unless the hub has one in front of it. Null if there is none.</summary>
    private EventPosition? _ofCaller;
    private readonly RangeQuestion _range;
    private readonly JumpCheck _jumps;

    /// <summary>
    /// What has been shown, as it counts before the first event: by the answers, unless a look has refuted one, and at a start at a time, by the events of a look too (decision 0188). At a jump behind the first event, only
    /// answers count, again without a refuted one. <see cref="_jumps"/> keeps those.
    /// </summary>
    private ShownNumbers _shown;

    /// <summary>The hub has said where the read begins.</summary>
    private bool _knowsPlace;

    /// <summary>
    /// The number at which the read starts, until its first event is found. For a start at the newest event, the hub's answer gives it, and for one at a time, <see cref="TimeStart.Place"/>. Null if the start
    /// needs no question, and from the first event on.
    /// </summary>
    private long? _from;

    /// <summary>What a start at a time goes by. Null for any other start.</summary>
    private TimeStart? _time;

    /// <summary>
    /// What was known before the hub's last answer after a silence, if that named the number of the newest known event. If it named another event there and a look follows, that look can refute it (decision 0188). Null otherwise.
    /// </summary>
    private (TimeStart Time, ShownNumbers Shown, ShownNumbers AtJumps)? _beforeDoubt;

    /// <summary>The newest event as the hub has named it at the start. If the read begins behind it and the hub gives it, it has to be the same one. Null if there never was one.</summary>
    private Reference? _newest;

    /// <summary>The first event that belongs to the read, while the hub is asked about the time before it. It is the next message.</summary>
    private (long Number, EventPosition? Position)? _first;

    /// <summary>The last number that was passed over on the way there, and the receiver from which it came.</summary>
    private (long Number, int Opening)? _passed;

    /// <summary>What came of the look for the place. Null before that.</summary>
    private PlaceCheck? _check;

    /// <summary>The delivery that it goes through, and the place of the next message in it.</summary>
    private IReadOnlyList<ReadOnlyMemory<byte>> _messages = [];
    private int _at;

    /// <summary>
    /// What was read of the message before that place, if it stands behind a jump in the numbers. It waits here until the hub has said what the jump means, and until a gap
    /// item for that has come out. It is read only once: the merge time goes on with it.
    /// </summary>
    private LiveReading? _held;

    /// <summary>The next event may have any greater number: the hub was asked about the jump before it, or a gap item covers that.</summary>
    private bool _isSettled;

    /// <summary>The last event that the program has had, in this read or before it.</summary>
    private EventPosition? _lastHad;

    /// <summary>The event behind which the read goes on, also if the program has not had it. Null if there is none, or as long as the hub has not shown which one has the offset.</summary>
    private EventPosition? _behind;

    /// <summary>The number of the last event that this read has given.</summary>
    private long? _lastGiven;

    /// <summary>The number of the last message, readable or not. The next one has to be greater.</summary>
    private long? _lastSeen;

    /// <summary>
    /// What the answers have named, until <see cref="Remembered"/> gets it. An answer can come when nobody waits for the question any more, and <see cref="_lastSeen"/> is written without a lock. So such an answer
    /// can still bring one from just before the last event, which <see cref="TakeNames"/> leaves out.
    /// </summary>
    private readonly NamedInbox _inbox;

    private readonly FirstCheckpoint _firstCheckpoint;

    /// <summary>What comes next, behind the events in hand: gap items, and then the end.</summary>
    private readonly Queue<Gap> _gaps = new();
    private LiveFailure? _due;
    private bool _ended;

    /// <param name="access">How to open the hub, and how long to try.</param>
    /// <param name="request">What to read, and how much may wait. Its place is not used: the start says it.</param>
    /// <param name="start">Where to begin. After files, that is behind their last event, with its merge time.</param>
    /// <param name="maxMapEntries">The most application properties that a message may have, and the most annotations.</param>
    /// <param name="answerTime">
    /// So long the search for an offset waits for the hub's first event, the opening included, and so long the hub has for each answer how far the partition goes (decision
    /// 0067). At a jump in the numbers, all tries together have so long.
    /// </param>
    /// <exception cref="ArgumentOutOfRangeException">The start is at a negative number.</exception>
    /// <exception cref="NotSupportedException">The read can't start there yet.</exception>
    public HubReader(HubAccess access, ReceiverRequest request, Start start, int maxMapEntries, TimeSpan answerTime)
    {
        _start = start;
        _firstCheckpoint = new FirstCheckpoint(start);
        _answerTime = answerTime;
        _clock = access.Clock;
        _maxMapEntries = maxMapEntries;
        _reader = new LiveEventReader(_resolver, maxMapEntries);
        _look = new LiveEventReader(new EventResolver(), maxMapEntries);
        _lastHad = LivePlace.LastHad(start);
        _behind = (start as Start.Resume)?.LastKnown;
        _inbox = InboxFor(start);
        _range = new RangeQuestion(request.Namespace, request.Hub, request.ConsumerGroup, request.Partition);
        _jumps = new JumpCheck(access, _range, answerTime, NoteNamed);
        _silence = new SilentLink(access, _range, answerTime, Hear, NoteNamed)
        {
            Opens = () => _time?.Open(_shown.Oldest),
            Shows = Show,
            BringsNewest = TakeBackAnswer,
            Start = start is Start.Resume { Event.Position: var place, IsDue: var isDue }
                ? new SilentPlace(place, isDue, From: null, Newest: null)
                : default,
        };
        _receiver = new LastingReceiver(access, request with { Place = LivePlace.Of(start) }, maxMapEntries, _silence);
        if (start is Start.Newest or Start.AtNumber)
        {
            _from = (start as Start.AtNumber)?.Number;
            ArgumentOutOfRangeException.ThrowIfNegative(_from.GetValueOrDefault(), nameof(start));
            if (_from is { } number)
            {
                _shown = _shown with { Start = number };
            }
        }
        if (start is Start.AtTime(var time))
        {
            _time = new TimeStart(time);
            _shown = _shown with { Since = time };
        }
        if (start is Start.Newest or Start.AtNumber or Start.AtTime)
        {
            _repeated = new RepeatedQuestion(access.Question, access.Clock)
            {
                Shown = _shown,
                Hears = _time is { } atTime ? range => HearAtTime(atTime, range) : NoteNamed,
            };
            _question = new LastingQuestion(_repeated, _range, answerTime, access.Clock);
        }
        if (start is Start.Resume { MergeTime: DateTimeOffset mergeTime })
        {
            _resolver.StartAtMergeTime(mergeTime);
        }
    }

    private static NamedInbox InboxFor(Start start) =>
        start switch
        {
            Start.Resume { Event.Position.SequenceNumber: var at, IsDue: var isDue } => new(
                isDue ? at - 1 : at,
                hasReference: true
            ),
            Start.AtNumber(var at) => new(at - 1, hasReference: false),
            Start.Earliest or Start.Newest or Start.AtTime => new(past: null, hasReference: false),
            // At an offset, the event there is found before anybody asks.
            _ => new(past: null, hasReference: true),
        };

    /// <summary>
    /// The events that the read knows of, and hasn't come to. This reader brings what the hub names. If a gap item for one of them is due in front of the next event, nobody asks about the jump there (ITEM-18). The
    /// caller says what has come out, and gives that item.
    /// </summary>
    public RememberedEvents Remembered { get; init; } = new();

    /// <summary>
    /// With a gap item for a place that was lost while the read was live: the number of the hub's next event, also if its time can't be used and the item can't name it. Null if the hub has shown none, and for the
    /// items before that. It stands until the next delivery, so also beside another item from the same one: what that item names itself goes first.
    /// </summary>
    public long? NumberBehindLoss { get; private set; }

    /// <summary>At a start at a time: of the events before it that the hub has given, the one with the greatest number. Null if there is none.</summary>
    public EventPosition? GreatestBefore => _time?.Greatest;

    /// <summary>
    /// The read leaves the hub. What the hub has named is remembered, whatever it was asked for: at the start, at a jump or in a silence.
    /// </summary>
    /// <param name="last">The number of the last event that has come out, or that a gap item has reported. This reader can have later ones in hand. Null if there is none.</param>
    public void HandOverNames(long? last) =>
        // If nothing has come out, the read begins with the caller's own event.
        Remembered.Named(_inbox.Take(last ?? _ofCaller?.SequenceNumber, keepsLast: false));

    /// <summary>The hub has disagreed with the files, and agrees again. What it has answered before that counts for nothing (decision 0191, point 4).</summary>
    public void ForgetAnswers()
    {
        _inbox.Forget();
        _jumps.TakeBack(default);
    }

    /// <summary>What the hub has named counts from now on, for the jumps to come. Before the stream's first event is known, it waits for that.</summary>
    /// <param name="keepsLast">Not what the last answer has named: it has settled a jump in this delivery, and could push out the very event that the jump goes past (decision 0191, point 4).</param>
    private void TakeNames(bool keepsLast)
    {
        if (_inbox.HasReference)
        {
            Remembered.Named(_inbox.Take(_lastSeen, keepsLast));
        }
    }

    /// <summary>
    /// Two receivers, one after the other, have brought nothing, and the hub has named a later event: all that it had for this read has gone. The gap item for that is the next one, and it comes from
    /// <see cref="ReadAsync"/>.
    /// </summary>
    public bool IsGone { get; private set; }

    /// <inheritdoc cref="LastingReceiver.Waits"/>
    public int Waits => _receiver.Waits;

    /// <summary>
    /// The files have stalled, and the hub is needed. So <see cref="CheckAsync"/> also asks it, and looks once more, if a receiver brings nothing for one answer time (decision 0187, point 2). To be called before
    /// the first check.
    /// </summary>
    public void WaitAtSwitch() => (_silence.Counts, _silence.IsAtSwitch) = (true, true);

    /// <summary>The switch has an outcome. From now on, a silence is one like any other.</summary>
    public void EndSwitch() => _silence.IsAtSwitch = false;

    /// <summary>The events, after <see cref="PartitionItem.Events"/>. The next call of <see cref="ReadAsync"/> changes the list.</summary>
    public List<EventHubsEvent> Events { get; } = [];

    /// <summary>The gap, after <see cref="PartitionItem.Gap"/>.</summary>
    public Gap Gap { get; private set; }

    /// <summary>
    /// The next event that has come and that nobody has been given yet, as after a gap item in front of it. That can be one that has waited behind a jump. Null if there is none, or if its number, its time or
    /// its offset can't be used.
    /// </summary>
    public Reference? NextInHand
    {
        get
        {
            if (_held is { } held)
            {
                return LastingReceiver.Which(held).Event;
            }
            if (_at >= _messages.Count)
            {
                return null;
            }
            // Each look has a reader of its own: one that goes on would hold the event against the one before it.
            LiveReading reading = new LiveEventReader(new EventResolver(), _maxMapEntries).Read(_messages[_at].Span);
            return reading.Error is null ? LastingReceiver.Which(reading).Event : null;
        }
    }

    /// <summary>Why the read ended, after <see cref="PartitionItem.Failed"/>.</summary>
    public LiveFailure? Failure { get; private set; }

    /// <summary>
    /// Why the hub could not be reached, for a caller that has waited long enough. Null if a receiver is open: then the hub is silent. It stays after
    /// <see cref="Close"/>.
    /// </summary>
    public LiveFailure? LastTrouble => _receiver.LastTrouble;

    /// <summary>
    /// What a question in a silence has failed with, if that ends the read and the program hasn't heard of it yet. It goes before whatever else ends the read at an event of the hub, also for the
    /// caller. Only two go before it: a sign, and if memory ran out over the question, what the strategy has thrown (decisions 0183 and 0200). Null if there is none, and as long as the question is under way.
    /// </summary>
    public LiveFailure? WaitingFailure => _silence.End;

    /// <summary>
    /// The strategy has thrown as it heard of the hub's answer, and that ends the read. <see cref="Failure"/> can be another one that goes first. Nobody looks for a way on then (decision 0200, point 1).
    /// </summary>
    public bool HasThrown { get; private set; }

    /// <summary>
    /// The first event of a start by a question is there, and a failure ends the read at that: what the strategy has thrown, or that of a question, in a silence or about what the hub has removed. The event doesn't come out, and <see cref="KnownEnd"/> says why.
    /// </summary>
    public bool HasEndedAtFirst { get; private set; }

    /// <summary>What ends the read, as soon as it is known. A gap item can still stand in front of it. Null if nothing is known.</summary>
    public LiveFailure? KnownEnd => Failure ?? _due;

    /// <summary>How far the partition went by the hub's first answer. Null if it never had an event, and before <see cref="AskAsync"/> has passed.</summary>
    public PartitionRange? Range { get; private set; }

    /// <summary>
    /// The greatest number that an answer has named as the oldest, up to the one of <see cref="Range"/>, also one that was too old for its question (decision 0164). Null if there
    /// is no range. What the hub says later isn't in it.
    /// </summary>
    public long? Oldest { get; private set; }

    /// <summary>
    /// Whether an answer has named an event of this read in front of this one, as the oldest or as the newest, also an answer that was too old for its question. So the hub had it
    /// (decision 0164). At a start at a time, one that a look has brought counts too (decision 0188).
    /// </summary>
    public bool HasNamedOneBefore(long number) => _shown.FromStart < number;

    /// <summary>
    /// At a start at a time: the number that a gap item names as asked for (decision 0165, point 1), if the hub has removed something in front of the files' first event since it was first asked, or has
    /// named an event of this read there. Null otherwise. Only for a hub that no longer holds anything in front of that event, after <see cref="AskAsync"/>.
    /// </summary>
    /// <param name="first">The number of that event.</param>
    public long? MissingFrom(long first) =>
        _time is { } start && (start.HasRemovedBefore(first) || HasNamedOneBefore(first)) ? start.Place : null;

    /// <summary>The caller has files too. To be called before the hub is asked.</summary>
    /// <param name="before">Their last event before the time. Null if they have none.</param>
    /// <param name="first">Their first event from the start on. Null if they have none.</param>
    public void Join(EventFields? before, EventPosition? first)
    {
        _ofCaller = first;
        _time?.Join(
            before is { Position: { } at, Offset: var offset } ? new Reference(at, offset) : null,
            first?.SequenceNumber
        );
    }

    /// <summary>
    /// The greatest numbers that the hub's answers have named, also those from <see cref="Remember"/>. For the next reader of the same read (decision 0163). Not to be used while the hub
    /// is asked about a jump. The answer that settles the jump is in it from the next delivery on.
    /// </summary>
    public ShownNumbers Named => _jumps.Shown;

    /// <summary>
    /// The caller has asked the hub itself, since it can't wait for a silence, and the hub has named the event of the checkpoint as its newest one. That counts like the answer after a silence: for as
    /// long as this receiver is open, its first event needs no gap item for the checkpoint's place. If only the offset differs, the caller gives the item for that. Only for a start after that event, not at it.
    /// To be called once <see cref="CheckAsync"/> has found nothing, and before the first <see cref="ReadAsync"/>.
    /// </summary>
    public void Confirm() => _silence.IsConfirmed = true;

    /// <summary>Takes over what the hub has said to an earlier reader of the same read, from its <see cref="Named"/>. To be called before anything else.</summary>
    public void Remember(ShownNumbers named)
    {
        _jumps.Hear(named);
        _shown = _shown.With(named);
    }

    /// <summary>
    /// The first event of a start by a question has come. As long as nothing has been given out, the hub is then asked about the time before it. So the hub is not silent, and the
    /// question has a limit of its own.
    /// </summary>
    public bool HasFirst => _first is not null;

    /// <summary>
    /// At a start by a question: what is wrong with the first event of the read, if its time or its offset can't be used. It can stand behind a gap item for the start. Null if nothing is, and as long as that
    /// event isn't there. At a start at a time, an event without a time is never that one: the read ends with its error.
    /// </summary>
    public LiveError? FirstFault { get; private set; }

    /// <summary>The hub's first event of the read, also if it can't be read. Null as long as it isn't there, and if its time or its offset can't be used.</summary>
    public Reference? FirstEvent { get; private set; }

    /// <summary>
    /// After <see cref="AskAsync"/> has failed because its time was over: the hub's last answer, which did not reach the number. Null if none has come, and after any other failure.
    /// </summary>
    public RangeAnswer? ShortAnswer { get; private set; }

    /// <summary>
    /// Asks how far the partition goes, and opens nothing yet. Only for a start that needs the question, and before anything else. The read then rests on the same answer. Asked
    /// again, it says the same.
    /// </summary>
    /// <param name="own">The number of the caller's own first event.</param>
    /// <param name="reach">
    /// The number of an event that the partition must have had. An answer that doesn't reach it counts as none, and the hub is asked again until the answer time is over
    /// (decision 0164).
    /// </param>
    /// <param name="stop">Fires when the caller waits no longer. If nothing is known by then, the outcome is <see cref="PlaceOutcome.NoAnswer"/>.</param>
    /// <returns><see cref="PlaceOutcome.Passed"/> once there is an answer that reaches the number.</returns>
    /// <exception cref="OutOfMemoryException">There was not enough memory.</exception>
    public async ValueTask<PlaceCheck> AskAsync(long own, long reach, CancellationToken stop)
    {
        if (_check is { } known)
        {
            return known;
        }
        if (_ended || _question is null || _repeated is null)
        {
            return default;
        }
        try
        {
            if (_repeated.Reach is null)
            {
                (_own, _repeated.Reach) = (own, reach);
            }
            PlaceCheck asked = await AskFirstAsync(_question, stop).ConfigureAwait(false);
            if (asked.Outcome is PlaceOutcome.Failed && asked.Failure?.Question is QuestionFailure.GivenUp)
            {
                ShortAnswer = _repeated.Short;
            }
            return asked;
        }
        catch (Exception failure) when (failure is not OperationCanceledException)
        {
            Close();
            throw;
        }
    }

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
        if (_question is not null)
        {
            return await FindByQuestionAsync(_question, stop).ConfigureAwait(false);
        }
        _began ??= _clock.GetTimestamp();
        if (_start is Start.Earliest)
        {
            // It names no event, so there is nothing to wait for once the hub is open.
            return await _receiver.OpenAsync(stop).ConfigureAwait(false) is not { } end
                    ? Settle(new PlaceCheck(PlaceOutcome.Passed))
                : end.Failure is { } why ? Settle(Failed(why), end.Thrown)
                : default;
        }
        string? offset =
            _start is Start.AtOffset(var at, _) ? at
            : _start is Start.AfterOffset(var after, _) ? after
            : null;
        bool isSearch = offset is not null;
        if (isSearch && !HubSource.IsOffset(offset))
        {
            return Settle(Failed(LiveFailure.NotFound(OffsetAnswer.NotAsked)));
        }
        LastingDelivery first = isSearch
            ? await SearchAsync(_began.GetValueOrDefault(), stop).ConfigureAwait(false)
            : await _receiver.LookAsync(stop).ConfigureAwait(false);
        if (first.IsGivenUp)
        {
            // The hub can hold nothing from the offset on, and then it says nothing. A search ends all the same. If the hub could not be reached, that is why.
            return stop.IsCancellationRequested || !isSearch
                ? default
                : Settle(Failed(LastTrouble ?? LiveFailure.NotFound(OffsetAnswer.Nothing)));
        }
        if (first.IsGone)
        {
            NoteGone();
            return default;
        }
        if (first.Messages is not { } messages)
        {
            return first.Failure is { } why ? Settle(Failed(isSearch ? why.OfOffset() : why), first.Thrown) : default;
        }
        (_messages, _at) = (messages, 0);
        TakeNames(keepsLast: false);
        PlaceCheck check = Compare(messages);
        // An event that the program has had already is no sign of a repair (decision 0110, point 3).
        bool hasNew = messages.Count > 1 || !IsPassedOver(check);
        return Settle(check, hasNew ? _receiver.Repaired()?.Failure : null);
    }

    /// <summary>Asks how far the partition goes, unless that is known, and works out where the read begins.</summary>
    /// <exception cref="OutOfMemoryException">There was not enough memory.</exception>
    private async ValueTask<PlaceCheck> AskFirstAsync(LastingQuestion question, CancellationToken stop)
    {
        if (_knowsPlace)
        {
            return new PlaceCheck(PlaceOutcome.Passed);
        }
        if (await question.AskAsync(stop).ConfigureAwait(false) is not { } reply)
        {
            return default;
        }
        if (reply.Answer is not { } answer)
        {
            return Settle(Failed(LiveFailure.Of(reply)));
        }
        NoteNewest(answer.Range);
        if (_time is not null)
        {
            _receiver.Place = _time.Begin(answer.Range);
            _from = _time.Place;
            if (_repeated is not null)
            {
                // The question about the time before the first event moves the place no more.
                _repeated.Hears = NoteNamed;
            }
        }
        else if ((_from ?? LivePlace.Behind(answer.Range)) is { } from)
        {
            _from = from;
            _receiver.Place = LivePlace.Of(from, answer.Range);
            _shown = _shown with { Start = from };
        }
        else
        {
            return Settle(Failed(LiveFailure.Of(QuestionFailure.InvalidAnswer, token: null)));
        }
        Range = answer.Range;
        _newest = answer.Range is { } range
            ? new Reference(new EventPosition(range.NewestNumber, range.NewestTime), range.NewestOffset)
            : null;
        NoteStart(_newest);
        HearAnswer(answer.Range);
        if (_repeated is not null)
        {
            // Also the answers that were too old for this question: what they have named was there.
            Remember(_repeated.Shown);
        }
        Oldest = Range is null ? null : _shown.Oldest;
        _knowsPlace = true;
        return new PlaceCheck(PlaceOutcome.Passed);
    }

    /// <summary>At a start at the newest event, the answer says behind which event the read begins. That holds also if no event can come behind it, and the read ends for that.</summary>
    private void NoteNewest(PartitionRange? range)
    {
        if (_start is not Start.Newest)
        {
            return;
        }
        if (range is null)
        {
            _firstCheckpoint.HasNoEventYet();
        }
        else
        {
            _firstCheckpoint.BeginsBehind(new EventFields(range.NewestNumber, range.NewestTime, range.NewestOffset));
        }
    }

    /// <summary>An answer has come. It counts for the start of the read and for each later jump.</summary>
    private void HearAnswer(PartitionRange? range)
    {
        _jumps.Hear(range);
        _shown = _shown.With(range);
    }

    /// <summary>The hub has answered before the first event of a start at a time. That can move the place.</summary>
    private void HearAtTime(TimeStart start, PartitionRange? range)
    {
        start.Hear(range);
        NoteNamed(range);
    }

    /// <summary>An answer has come, also one that is too old for its question. What it has named was there, unless a look refutes it: see <see cref="TakeBackAnswer"/>.</summary>
    private void NoteNamed(PartitionRange? range)
    {
        if (range is not null)
        {
            _inbox.Hear(range, _lastSeen);
        }
    }

    /// <summary>Tells the silent link where the read begins, as long as its first event isn't there.</summary>
    /// <param name="newest">The newest event that the hub has named, or at a start at a time, that the reader knows from it.</param>
    private void NoteStart(Reference? newest)
    {
        _silence.Start = new SilentPlace(Last: null, IsDue: false, _from, newest?.Position, _time?.Time);
        _silence.NewestOffset = newest?.Offset ?? "";
    }

    /// <summary>The hub has said at a silent link how far the partition goes. At a start at a time, that can move the place (decision 0165, point 5).</summary>
    private void Hear(PartitionRange? range)
    {
        _beforeDoubt =
            _time?.Known is { } known && range?.NewestNumber == known.Position.SequenceNumber
                ? (_time.Copy(), _shown, _jumps.Shown)
                : null;
        HearAnswer(range);
        if (_time is not null && _from is not null)
        {
            _time.Hear(range);
            _from = _time.Place;
            NoteStart(_time.Known);
        }
    }

    /// <summary>
    /// A look at the newest known event has brought this, and its receiver is let go. If it is an event of the read, the hub had it, and the program can miss it (decision 0188). If its time can't be used, nobody can
    /// tell, and it counts if it is a later one. Only for a start at a time: at the others, the newest known event stays the one that the hub named first (ITEM-18), and the place never moves.
    /// </summary>
    private void Show(LiveReading reading)
    {
        if (_time is null)
        {
            return;
        }
        Reference? found = reading.Error is null ? LastingReceiver.Which(reading).Event : null;
        long? number = found?.Position.SequenceNumber ?? reading.Error?.SequenceNumber;
        DateTimeOffset? time = found?.Position.EnqueuedTime ?? reading.Error?.EnqueuedTime;
        bool isOfTheRead = time is { } at ? _time.Has(at) : number > _time.Known?.Position.SequenceNumber;
        if (isOfTheRead && number is { } returned)
        {
            _shown = _shown.WithReturned(returned);
        }
        if (found is not null)
        {
            // The silent link hears of it with the hub's next answer, before that is judged.
            _time.Show(found);
        }
    }

    /// <summary>The look has brought the newest known event as it was. If the last answer had named another one under its number, that was wrong, and nothing of it counts for the start. The silent link still has the old place then. It hears of this one with the hub's next answer, before that is judged.</summary>
    private void TakeBackAnswer()
    {
        if (_beforeDoubt is var (time, shown, atJumps))
        {
            (_time, _shown, _from) = (time, shown, time.Place);
            _jumps.TakeBack(atJumps);
            _inbox.TakeBack(time.Known?.Position);
        }
    }

    /// <summary>Asks how far the partition goes, and opens the receiver by the answer.</summary>
    /// <exception cref="OutOfMemoryException">There was not enough memory.</exception>
    private async ValueTask<PlaceCheck> FindByQuestionAsync(LastingQuestion question, CancellationToken stop)
    {
        PlaceCheck asked = await AskFirstAsync(question, stop).ConfigureAwait(false);
        if (asked.Outcome is not PlaceOutcome.Passed)
        {
            return asked;
        }
        return await _receiver.OpenAsync(stop).ConfigureAwait(false) is not { } end
                ? Settle(new PlaceCheck(PlaceOutcome.Passed))
            : end.Failure is { } why ? Settle(Failed(why), end.Thrown)
            : default;
    }

    /// <summary>
    /// On the way to the first event of a start by a question: goes through the messages in hand up to that event. If it has a greater number than the start, events
    /// can have been removed before it. So the hub is asked once more then, before the event comes out (decision 0161).
    /// </summary>
    /// <returns>False if the caller gave the wait up. The next call goes on.</returns>
    /// <exception cref="OutOfMemoryException">There was not enough memory.</exception>
    private async ValueTask<bool> FindFirstAsync(LastingQuestion question, long from, CancellationToken stop)
    {
        if (!HasFirstAfterPassing(from))
        {
            return true;
        }
        // At a start at a time, what was passed over has moved the place.
        from = _from ?? from;
        HearFirst();
        (long number, EventPosition? position) = _first.GetValueOrDefault();
        // If it can't be read, a break behind it opens here again. What was passed over would then come back too, and look like another event.
        _receiver.Place = HubPlace.At(number);
        if (FirstEvent is { } whole && _ofCaller is { } inFiles && WayBack.IsOfAnotherHistory(whole.Position, inFiles))
        {
            // The caller ends the read by these two. What is missing in front of this one says nothing then, so nobody asks for it (decision 0162, point 2).
            _from = null;
            return true;
        }
        // The caller's own event comes out first if this one lies behind it.
        long first = _own is { } own && own >= from ? Math.Min(number, own) : number;
        // A gap item that has come out covers all up to this event.
        bool canMissSome = first > from && !_silence.Steps.Covers;
        if (HasThrown)
        {
            // Nobody asks the hub any more, so whether anything else is missing stays open (decision 0200, point 5).
            EndAtFirst(from, first, position);
            return true;
        }
        if (!canMissSome && _time is not null)
        {
            // The place needs no question.
            NoteNamedGone(from, first, position);
        }
        // Then nothing of the hub lies in front of the caller's own event, and what comes out there is the caller's to say (decision 0164, point 4).
        bool beginsWithTheCallers = _own > from && Oldest == _own;
        if (canMissSome && !beginsWithTheCallers)
        {
            if (FirstFault is not null && _silence.End is { } earlier)
            {
                // The read ends here whatever the hub says.
                _due = earlier;
                EndAtFirst(from, first, position);
                return true;
            }
            if (await question.AskAsync(stop).ConfigureAwait(false) is not { } reply)
            {
                return false;
            }
            // An answer that doesn't know of the event in hand is older, and says nothing of what was removed before that. It counts as none, so what comes here reaches it.
            if (reply.Answer?.Range is not { } range)
            {
                EndBy(LiveFailure.Of(reply));
                EndAtFirst(from, first, position);
                return true;
            }
            NoteStartGone(from, first, position, range);
        }
        _from = null;
        return true;
    }

    /// <summary>Goes through the messages in hand up to the first event of the read.</summary>
    /// <returns>False if that one isn't among them, or if the read ends in front of it.</returns>
    private bool HasFirstAfterPassing(long from)
    {
        while (_first is null)
        {
            if (_at >= _messages.Count || _due is not null)
            {
                return false;
            }
            PassOver(_messages[_at], from);
        }
        return true;
    }

    /// <summary>The read ends at its first event, which doesn't come out. What an earlier answer had named in front of that is gone, and a later read wouldn't know of it. So that is said first (decision 0200, point 5).</summary>
    /// <inheritdoc cref="NoteNamedGone"/>
    private void EndAtFirst(long from, long first, EventPosition? position)
    {
        if (_repeated is not null)
        {
            // Also by an answer to the last question, if that was too old for it.
            Remember(_repeated.Shown);
        }
        NoteNamedGone(from, first, position);
        _from = null;
        HasEndedAtFirst = true;
    }

    /// <summary>The hub has named an event of this read in front of the first one. So it had that, and no question is needed to know that it is gone.</summary>
    /// <param name="from">The number at which the read starts.</param>
    /// <param name="first">The number of the event that comes out first: the hub's, or the caller's own.</param>
    /// <param name="position">The hub's first event. Null if its time can't be used.</param>
    private void NoteNamedGone(long from, long first, EventPosition? position)
    {
        if (!_silence.Steps.Covers && _shown.FromStart < first)
        {
            _gaps.Enqueue(new Gap(GapReason.StartUnavailable, LastKnown: null, position, Requested: from));
        }
    }

    /// <summary>The first event is new. What was passed over in front of it is no sign of a repair. So only now the strategy hears that the receiver has worked.</summary>
    private void HearFirst()
    {
        if (_receiver.Repaired() is { Failure: { } thrown })
        {
            HasThrown = true;
            _due = First(thrown);
        }
    }

    /// <summary>The hub has answered about the time before the first event. If events of the read can have gone there, a gap item says so.</summary>
    /// <param name="from">The number at which the read starts.</param>
    /// <param name="first">The number of the event that comes out first: this one, or the caller's own.</param>
    /// <param name="position">The hub's first event. Null if its time can't be used.</param>
    /// <param name="range">The answer, which knows of the first event.</param>
    private void NoteStartGone(long from, long first, EventPosition? position, PartitionRange range)
    {
        if (_repeated is not null)
        {
            // As at the first question.
            Remember(_repeated.Shown);
        }
        ShownNumbers earlier = _shown;
        _jumps.Hear(range);
        // At the start's own number too: the receiver has just gone past that one, so the hub doesn't have it any more. At a start at a time, an event that the hub still holds in front of the first one is
        // from before that time, and so are all in front of it (decision 0165).
        long leastGone = _time is null ? from : first;
        // An earlier answer has named an event of this read, and the receiver has gone past it. So that one is gone, whatever this answer says.
        if (earlier.FromStart < first || Math.Max(range.OldestNumber, earlier.Oldest) >= leastGone)
        {
            _gaps.Enqueue(new Gap(GapReason.StartUnavailable, LastKnown: null, position, Requested: from));
        }
    }

    /// <summary>
    /// Looks at one message. If its number is lower than the start's, or at a start at a time, if it is from before that, it is passed over, whatever else is wrong with it (ITEM-19). Only this ends the read
    /// there too: a number that can't be used or doesn't rise, and another event under the number of the one that was the newest, or one there whose time can't be used. At a start at a time, each time that
    /// can't be used does, and so does a first event that shows another history.
    /// </summary>
    private void PassOver(ReadOnlyMemory<byte> message, long from)
    {
        // Each message is looked at by itself. This reader has no last number, so it has none to compare with.
        LiveReading reading = new LiveEventReader(new EventResolver(), _maxMapEntries).Read(message.Span);
        LiveError? error = reading.Error;
        Reference? found = error is null ? LastingReceiver.Which(reading).Event : null;
        EventPosition? position =
            found is not null ? found.Position
            : error is { SequenceNumber: { } its, EnqueuedTime: { } time } ? new EventPosition(its, time)
            : (EventPosition?)null;
        if (
            (position?.SequenceNumber ?? error?.SequenceNumber) is not { } number
            || (_time is not null && position is null)
        )
        {
            EndBy(LiveFailure.Of(error.GetValueOrDefault()));
            return;
        }
        if (_passed is var (last, opening) && opening == _receiver.Openings && number <= last)
        {
            EndBy(LiveFailure.Of(new LiveError(LiveFault.SequenceNumberNotRising, number, position?.EnqueuedTime)));
            return;
        }
        bool isOfTheRead = _time is null ? number >= from : _time.Has(position.GetValueOrDefault().EnqueuedTime);
        if (Contradicted(number, position, isOfTheRead) is { } known)
        {
            if ((found ?? WithoutOffset(error.GetValueOrDefault(), known)) is not { } other)
            {
                // Nobody can tell which event it is.
                EndBy(LiveFailure.Of(error.GetValueOrDefault()));
                return;
            }
            // The hub counts anew. The offset says nothing: over HTTPS, the hub can write another one (decision 0098).
            EndBy(
                LiveFailure.Of(new Mismatch(known, other)),
                new Gap(GapReason.PositionMismatch, LastKnown: null, NextFound: null)
            );
        }
        else if (isOfTheRead)
        {
            _first = (number, position);
            (FirstEvent, FirstFault) = (found, error);
            if (_repeated is not null)
            {
                // The question about the time before it has not begun yet. Its answer also has to reach all that the hub has named before.
                (_repeated.Reach, _repeated.Shown) = (number, _shown);
            }
        }
        else
        {
            _passed = (number, _receiver.Openings);
            _at++;
            if (_time is not null && position is { } passed)
            {
                _time.PassOver(found ?? new Reference(passed, ""));
                _from = _time.Place; // The silent link hears of it with the hub's next answer, before that is judged.
            }
        }
    }

    /// <summary>
    /// An event ends the read, or a question about one. The strategy hears that the receiver has worked, unless it has heard so before. If it throws at that, <see cref="First"/> says which of the failures the
    /// program hears of.
    /// </summary>
    /// <param name="why">What the event says, or the question.</param>
    /// <param name="shown">What a gap item says about that event. It is known already, whatever has failed.</param>
    private void EndBy(LiveFailure why, Gap? shown = null)
    {
        LiveFailure? thrown = _receiver.Repaired()?.Failure;
        HasThrown |= thrown is not null;
        if (shown is { } gap)
        {
            _gaps.Enqueue(gap);
        }
        _due = First(why, thrown);
    }

    /// <summary>
    /// What the read ends with, if several things have failed: the lowest by <see cref="LiveFailure.Rank"/>, and among equal ones a question in a silence, then what the hub has shown or said (decision 0200). A question that is still
    /// under way doesn't count.
    /// </summary>
    /// <param name="why">What the hub has shown or said.</param>
    /// <param name="thrown">What the strategy has thrown as it heard of that. Null if it hasn't.</param>
    /// <param name="isShown">A gap item in front shows the other history already. Then the error for it says nothing new.</param>
    private LiveFailure First(LiveFailure why, LiveFailure? thrown = null, bool isShown = false)
    {
        (LiveFailure first, FailureRank rank) = (why, isShown ? FailureRank.Other : why.Rank);
        if (thrown is not null && thrown.Rank < rank)
        {
            (first, rank) = (thrown, thrown.Rank);
        }
        return _silence.End is { } asked && asked.Rank <= rank ? asked : first;
    }

    /// <summary>
    /// The event that the hub has shown before and that this one can't stand beside, if it has another history now. Null if there is none. The newest event of the start is compared only where the read begins
    /// behind it, since the hub was opened there. At a start at a time, that holds for the first event of the read too: the place can have moved on since.
    /// </summary>
    private Reference? Contradicted(long number, EventPosition? position, bool isOfTheRead)
    {
        bool beginsBehindNewest =
            _newest is not null && (_time is null ? !isOfTheRead : !_time.Has(_newest.Position.EnqueuedTime));
        if (beginsBehindNewest && number == _newest?.Position.SequenceNumber && position != _newest.Position)
        {
            return _newest;
        }
        return isOfTheRead && position is { } first ? _time?.Contradicts(first) : null;
    }

    /// <summary>The same as <see cref="LastingReceiver.WithoutOffset"/>. An event that only the files have shown isn't compared without an offset here (ITEM-18, "A mismatch").</summary>
    private Reference? WithoutOffset(LiveError error, Reference known) =>
        _time?.IsOnlyInFiles(known) is true ? null : LastingReceiver.WithoutOffset(error, known);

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
            return LivePlace.CheckFaulty(_start, error, reading.OffsetAtFault);
        }
        // The other two each say which event it is.
        (Reference first, _) = LastingReceiver.Which(reading);
        return LivePlace.Check(_start, first);
    }

    private static EventPosition PositionOf(EventHubsEvent found) => new(found.SequenceNumber, found.EnqueuedTime);

    /// <summary>The event at whose offset the read was to begin is found, also if the strategy has thrown as it heard of that. So the checkpoint names it.</summary>
    /// <exception cref="OutOfMemoryException">There was not enough memory, and the strategy hasn't thrown.</exception>
    private void NameFound(Reference found, bool hasThrown)
    {
        try
        {
            _firstCheckpoint.BeginsBehind(
                new EventFields(found.Position.SequenceNumber, found.Position.EnqueuedTime, found.Offset)
            );
        }
        catch (OutOfMemoryException) when (hasThrown)
        {
            // What the strategy has thrown goes first (decision 0200, point 1). The checkpoint stays the offset, which holds as well.
        }
    }

    /// <summary>Notes what follows from the look.</summary>
    /// <param name="check">What came of it.</param>
    /// <param name="thrown">What the strategy has thrown as it heard of that. The read ends then, and the hub's first event doesn't come out. Null if it hasn't.</param>
    /// <exception cref="OutOfMemoryException">There was not enough memory to name the event of an offset, and the strategy hasn't thrown.</exception>
    private PlaceCheck Settle(PlaceCheck check, LiveFailure? thrown = null)
    {
        bool isCovered = IsCovered(check);
        if (_start is Start.AfterOffset && check is { Outcome: PlaceOutcome.Passed, Found: { } its })
        {
            NameFound(its, thrown is not null);
        }
        if (thrown is not null)
        {
            HasThrown = true;
            check = check with { Outcome = PlaceOutcome.Failed, Failure = check.Failure ?? thrown, HasThrown = true };
        }
        if (check.Failure is { } why)
        {
            check = check with { Failure = First(why, thrown) };
        }
        if (check.Outcome is PlaceOutcome.Passed or PlaceOutcome.ProbablyPassed && check.Found is { } found)
        {
            // As the hub gave it: in a file, the same event can have another offset.
            _receiver.Last = (found.Position, found.Offset);
        }
        if (IsPassedOver(check))
        {
            _at++;
            GoOnAfter(check.Found);
            _behind ??= check.Found?.Position;
        }
        else if (check.Outcome is PlaceOutcome.SomethingLater && _start is Start.Resume resume)
        {
            GoOnAfter(resume.Event);
            // Its gap item says already that events can be missing before the first one. If the hub has confirmed the place, there is none, and a jump is one like any other.
            _isSettled = _silence.Steps.Covers || !_silence.IsConfirmed;
        }
        if (check.Gap is { } gap && !isCovered)
        {
            _gaps.Enqueue(gap);
        }
        _due = check.Failure;
        _check = check;
        return check;
    }

    /// <summary>
    /// The hub begins behind the event of the checkpoint, and that needs no gap item: one has come out before, or the hub has named the event as its newest one, and nothing had come
    /// behind it by then (decision 0166).
    /// </summary>
    private bool IsCovered(PlaceCheck check) =>
        check is { Outcome: PlaceOutcome.SomethingLater, Failure: null }
        && (_silence.Steps.Covers || _silence.IsConfirmed);

    /// <summary>Everything that the hub had for this read has gone, and nothing has come since. The item covers all up to the next event.</summary>
    private void NoteGone()
    {
        IsGone = true;
        _gaps.Enqueue(
            _from is { } from
                ? new Gap(GapReason.StartUnavailable, LastKnown: null, NextFound: null, Requested: from)
                : new Gap(GapReason.LivePositionMissing, _lastHad ?? _behind, NextFound: null)
        );
        _isSettled = true;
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

    /// <summary>
    /// The checkpoint in front of the first event, as it stands now (ITEM-19). Null at the newest event until the hub has named that. It may be asked for while a call waits.
    /// </summary>
    public Start? FirstCheckpoint => _firstCheckpoint.Place;

    /// <inheritdoc cref="Reading.FirstCheckpoint.Above"/>
    public FirstCheckpoint? Above
    {
        init => _firstCheckpoint.Above = value;
    }

    /// <summary>
    /// The step in front of the first item: afterwards, <see cref="FirstCheckpoint"/> is known. Only at the newest event does it have to ask the hub for that, and the read then begins by the same answer. It gives no
    /// item and opens no receiver: an error or a gap item that is due behind the place comes with <see cref="ReadAsync"/>, which does all this if nobody has called it.
    /// </summary>
    /// <param name="stop">Fires when the program gives the wait up. That loses nothing: the next call goes on with the same question.</param>
    /// <returns>False if the read has ended on the way: see <see cref="Failure"/>.</returns>
    /// <exception cref="OperationCanceledException">The program gave the wait up.</exception>
    /// <exception cref="OutOfMemoryException">There was not enough memory.</exception>
    public async ValueTask<bool> FindFirstCheckpointAsync(CancellationToken stop)
    {
        if (_firstCheckpoint.IsKnown || _ended || _question is null)
        {
            return true;
        }
        PlaceOutcome outcome;
        try
        {
            outcome = (await AskFirstAsync(_question, stop).ConfigureAwait(false)).Outcome;
        }
        catch (Exception failure) when (failure is not OperationCanceledException)
        {
            Close();
            throw;
        }
        if (outcome is PlaceOutcome.NoAnswer)
        {
            throw new OperationCanceledException(stop);
        }
        // Without a place, what has failed is the next thing that the reader has to say.
        return _firstCheckpoint.IsKnown
            || outcome is not PlaceOutcome.Failed
            || await ReadAsync(stop).ConfigureAwait(false) is not PartitionItem.Failed;
    }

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
        long? lastGiven = _lastGiven;
        try
        {
            PartitionItem item = await ReadOnAsync(stop).ConfigureAwait(false);
            _firstCheckpoint.Comes(item, Events);
            if (item is PartitionItem.Failed)
            {
                Close();
            }
            return item;
        }
        catch (Exception failure) when (failure is not OperationCanceledException)
        {
            Close();
            if (WaitingBefore(failure) is not { } first)
            {
                throw;
            }
            // Good events that were to come with this call stay out (decision 0200, point 7).
            Events.Clear();
            Failure = first with { LastSequenceNumber = lastGiven };
            return PartitionItem.Failed;
        }
    }

    /// <summary>
    /// What the program hears of in place of this exception: something that is known already and has no higher rank, such as what the strategy has thrown at a question (decision 0200, point 1). Null if nothing
    /// is. No gap item can wait then: one comes out with the call that has noted it, and nothing in between needs memory.
    /// </summary>
    private LiveFailure? WaitingBefore(Exception failure)
    {
        FailureRank rank = failure is OutOfMemoryException ? FailureRank.NoMemory : FailureRank.Other;
        LiveFailure? known = _due is { } due ? First(due) : _silence.End;
        return known?.Rank <= rank ? known : null;
    }

    /// <exception cref="OperationCanceledException">The program gave the wait up.</exception>
    /// <exception cref="OutOfMemoryException">There was not enough memory.</exception>
    private async ValueTask<PartitionItem> ReadOnAsync(CancellationToken stop)
    {
        Events.Clear();
        _silence.Counts = true;
        // The check may have noted already that all has gone. Then that item is due, and nobody waits for the hub first.
        bool isItemDue = IsGone && _gaps.Count > 0;
        if (isItemDue || (await CheckAsync(stop).ConfigureAwait(false)).Outcome is PlaceOutcome.NoAnswer)
        {
            if (TakeGap())
            {
                return PartitionItem.Gap;
            }
            throw new OperationCanceledException(stop);
        }
        while (true)
        {
            if (
                _from is { } from
                && _question is not null
                && !await FindFirstAsync(_question, from, stop).ConfigureAwait(false)
            )
            {
                throw new OperationCanceledException(stop);
            }
            while (_from is null && _gaps.Count == 0 && _due is null && TakeNext()) { }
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
            if (TakeGap())
            {
                return PartitionItem.Gap;
            }
            if (_due is { } why)
            {
                Failure = why with { LastSequenceNumber = _lastGiven };
                return PartitionItem.Failed;
            }
            if (_held is { } held)
            {
                if (!await FindOutAsync(PositionOf(held), stop).ConfigureAwait(false))
                {
                    throw new OperationCanceledException(stop);
                }
                continue;
            }
            await ReceiveAsync(stop).ConfigureAwait(false);
        }
    }

    /// <summary>Takes the gap item that is due next, if there is one.</summary>
    private bool TakeGap()
    {
        if (!_gaps.TryDequeue(out Gap gap))
        {
            return false;
        }
        Gap = gap;
        return true;
    }

    /// <summary>
    /// The next event stands behind a jump in the numbers, and all before the jump has come out. Finds out what that means, and notes a gap item if events can be missing there
    /// (decision 0163).
    /// </summary>
    /// <returns>False if the caller gave the wait up. The next call goes on.</returns>
    /// <exception cref="OutOfMemoryException">There was not enough memory.</exception>
    private async ValueTask<bool> FindOutAsync(EventPosition next, CancellationToken stop)
    {
        long last = _lastSeen.GetValueOrDefault(); // Without one, there is no jump.
        // All before the jump has come out by now.
        if (Remembered.IsDueWithoutQuestion(last, next))
        {
            _isSettled = true;
            return true;
        }
        Jump jump = JudgeJump(last, next.SequenceNumber);
        if (jump is Jump.Unknown)
        {
            if (!await _jumps.AskAsync(Reach(next.SequenceNumber), stop).ConfigureAwait(false))
            {
                return false;
            }
            _due = _jumps.Failure is { } why ? First(why) : null;
            // The answers that were too old for the question count at once. The one that has settled the jump comes in behind this delivery.
            TakeNames(keepsLast: _jumps.Said is not null);
            jump = JudgeJump(last, next.SequenceNumber);
        }
        if (jump is Jump.Lost or Jump.Unproven)
        {
            GapReason reason = jump is Jump.Lost ? GapReason.LivePositionMissing : GapReason.LiveContinuityUnproven;
            _gaps.Enqueue(new Gap(reason, _lastHad ?? _behind, next));
        }
        _isSettled = true;
        return true;
    }

    private Jump JudgeJump(long last, long next) => _jumps.Judge(last, Remembered.HasNamedBetween(last, next));

    /// <summary>
    /// The number that the hub's answer has to reach, so that it is not older than what is in hand: the greatest one there that can be used. That is the last one, unless the
    /// numbers fall. Then the read ends where they do, but what stands before that still comes out.
    /// </summary>
    /// <param name="next">The number behind the jump.</param>
    private long Reach(long next)
    {
        long greatest = next;
        for (int at = _at; at < _messages.Count; at++)
        {
            LiveReading reading = new LiveEventReader(new EventResolver(), _maxMapEntries).Read(_messages[at].Span);
            long? number = reading.Error is { } error ? error.SequenceNumber : PositionOf(reading).SequenceNumber;
            greatest = Math.Max(greatest, number ?? next);
        }
        return greatest;
    }

    /// <summary>Which event a message is that has no error.</summary>
    private static EventPosition PositionOf(LiveReading reading) =>
        reading.Event is { } found ? PositionOf(found) : reading.Unreadable.GetValueOrDefault().Position;

    /// <summary>Goes through one message: an event, a gap item in its place, or the end.</summary>
    /// <returns>False if there is none in hand, or if it stands behind a jump and has to wait for the hub's answer.</returns>
    private bool TakeNext()
    {
        if (_held is { } held)
        {
            if (_isSettled)
            {
                _held = null;
                Take(held, PositionOf(held));
            }
            return _held is null;
        }
        if (_at >= _messages.Count)
        {
            return false;
        }
        LiveReading reading = _reader.Read(_messages[_at++].Span);
        if (reading.Error is { } error)
        {
            EndBy(LiveFailure.Of(error));
            return true;
        }
        EventPosition position = PositionOf(reading);
        if (position.SequenceNumber <= _lastSeen)
        {
            // The resolver knows only the events, and not those that could not be read.
            EndBy(
                LiveFailure.Of(
                    new LiveError(LiveFault.SequenceNumberNotRising, position.SequenceNumber, position.EnqueuedTime)
                )
            );
            return true;
        }
        if (position.SequenceNumber - 1 > _lastSeen && !_isSettled)
        {
            _held = reading;
            return false;
        }
        Take(reading, position);
        return true;
    }

    /// <summary>Takes an event into the stream, or notes the gap item in its place.</summary>
    private void Take(LiveReading reading, EventPosition position)
    {
        _isSettled = false;
        _silence.Steps.Came();
        if (!_inbox.HasReference)
        {
            // The hub's first event comes out. If the caller's own lies in front of it, the stream begins with that one.
            // This goes before the line below: a late answer goes by that number, and would drop a name that lies between the two.
            Remembered.Named(
                _inbox.Take(
                    Math.Min(position.SequenceNumber, _ofCaller?.SequenceNumber ?? long.MaxValue),
                    keepsLast: false
                )
            );
        }
        _lastSeen = position.SequenceNumber;
        FirstEvent ??= LastingReceiver.Which(reading).Event;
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
                // A checkpoint's event is still the place of the read, also if the hub no longer had it (decision 0171).
                _receiver.Last ??= _start is Start.Resume { Event: var began } ? (began.Position, began.Offset) : null;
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
        NumberBehindLoss = null;
        // All that had come is read by now. So the receiver knows what has to come again after a break.
        LastingDelivery delivery = _from is null
            ? await _receiver.ReceiveAsync(stop).ConfigureAwait(false)
            : await _receiver.LookAsync(stop).ConfigureAwait(false);
        if (delivery.Messages is { } messages)
        {
            _messages = messages;
            _jumps.Begin();
            TakeNames(keepsLast: false);
            NoteLost(delivery.Lost);
        }
        else if (delivery.Failure is { } why)
        {
            NoteLost(delivery.Lost);
            // Before the first event, a Mismatch or PlaceLost from the receiver concerns SilentPlace.Newest (decision 0161, point 2).
            bool isShown = why.Mismatch is not null || (_from is not null && why.PlaceLost is not null);
            if (isShown)
            {
                _gaps.Enqueue(new Gap(GapReason.PositionMismatch, _lastHad ?? _behind, NextFound: null));
            }
            HasThrown |= delivery.Thrown is not null;
            _due = First(why, delivery.Thrown, isShown);
        }
        else if (delivery.IsGone)
        {
            NoteGone();
        }
        else
        {
            throw new OperationCanceledException(stop);
        }
    }

    /// <summary>
    /// The hub no longer has the last event of the read, and begins with a later one. A gap item says so, and the step to that one needs no question.
    /// </summary>
    private void NoteLost(PlaceGone? lost)
    {
        if (lost is null)
        {
            return;
        }
        _isSettled = true;
        NumberBehindLoss = lost.Number;
        _gaps.Enqueue(new Gap(GapReason.LivePositionMissing, _lastHad ?? _behind, lost.Found));
    }

    /// <summary>Closes the receiver, and lets go of what was not given out. To do it twice does no harm.</summary>
    public void Close()
    {
        _ended = true;
        _messages = [];
        _held = null;
        _question?.Close();
        _jumps.Close();
        _receiver.Close();
    }
}
