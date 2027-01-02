using Spruit.EventHubs.Live;
using Spruit.EventHubs.Questions;

namespace Spruit.EventHubs.Tests.Live;

/// <summary>One event in a partition of the stand-in.</summary>
/// <param name="Number">Its sequence number.</param>
/// <param name="Offset">Its offset.</param>
/// <param name="Message">The message that a receiver gets.</param>
/// <param name="Time">When the hub took it. Only a receiver behind a time and the answer how far the partition goes need that.</param>
internal sealed record HeldEvent(
    long Number,
    string Offset,
    ReadOnlyMemory<byte> Message,
    DateTimeOffset Time = default
);

/// <summary>
/// Stands in for one hub and one consumer group of it. A test says what the partitions hold and what happens. What a receiver gets follows
/// from that, by what the runs against a real hub have shown (<c>spikes/results/hub-run.md</c>) and, for epochs, by what Microsoft
/// documents. It has no clock, and nothing in it is left to chance.
/// </summary>
/// <remarks>It fails the test if it is asked for something that it does not know, instead of guessing.</remarks>
internal sealed class HubStandIn : IHubConnector, IHubQuestion
{
    /// <summary>Numbers of connections are never used again in a process, whichever hub they go to.</summary>
    private static long s_lastConnection;

    private readonly Dictionary<string, StandInPartition> _partitions = new(StringComparer.Ordinal);
    private readonly List<ReceiverRequest> _openings = [];
    private int _openCalls;

    public HubStandIn() => Current = NewConnection();

    /// <summary>Runs as somebody opens a receiver, on the same thread. Nobody else can open one meanwhile.</summary>
    public Action? OnOpen { get; set; }

    /// <summary>One lock for everything, so that each thing that happens is over before the next one begins.</summary>
    public Lock Sync { get; } = new();

    /// <summary>The connection that the next receiver opens on.</summary>
    public StandInConnection Current { get; private set; }

    /// <summary>How many messages the hub has sent, to all receivers together, whether a caller has taken them or not.</summary>
    public int Sent { get; private set; }

    /// <summary>The most messages that have waited in one receiver.</summary>
    public int MostWaiting { get; private set; }

    /// <summary>What was asked for, in order, refused openings included.</summary>
    public IReadOnlyList<ReceiverRequest> Openings
    {
        get
        {
            lock (Sync)
            {
                return [.. _openings];
            }
        }
    }

    /// <summary>How many receivers the hub has open.</summary>
    public int OpenReceivers
    {
        get
        {
            lock (Sync)
            {
                return _partitions.Values.Sum(partition => partition.Receivers.Count);
            }
        }
    }

    /// <summary>How many calls wait for messages that only the test can bring. None, while a reader works on an answer.</summary>
    public int OpenCalls
    {
        get
        {
            lock (Sync)
            {
                return _openCalls;
            }
        }
    }

    public StandInPartition Partition(string id = "0")
    {
        lock (Sync)
        {
            if (!_partitions.TryGetValue(id, out StandInPartition? partition))
            {
                partition = new StandInPartition(this);
                _partitions.Add(id, partition);
            }
            return partition;
        }
    }

    /// <summary>From now on receivers open on another connection.</summary>
    public StandInConnection NewConnection()
    {
        lock (Sync)
        {
            Current = new StandInConnection(this, Interlocked.Increment(ref s_lastConnection));
            return Current;
        }
    }

    public Task<HubOpening> OpenAsync(ReceiverRequest request, CancellationToken stop)
    {
        StandInPartition partition = Partition(request.Partition);
        lock (Sync)
        {
            if (
                _openings.Count > 0
                && (request.Namespace, request.Hub, request.ConsumerGroup)
                    != (_openings[0].Namespace, _openings[0].Hub, _openings[0].ConsumerGroup)
            )
            {
                throw new InvalidOperationException("The stand-in is one hub with one consumer group.");
            }
            if (request.Limits.Messages < 1 || request.Limits.Bytes < 1)
            {
                throw new InvalidOperationException("With such limits nothing could ever come.");
            }
            _openings.Add(request);
            OnOpen?.Invoke();
            if (stop.IsCancellationRequested)
            {
                return Task.FromResult(new HubOpening(new HubEnding(HubEndingKind.GivenUp, HubStep.Name)));
            }
            if (request.AvoidConnection == Current.Number)
            {
                NewConnection();
            }
            return Task.FromResult(partition.Open(request, Current));
        }
    }

    /// <summary>How often somebody has asked how far a partition goes.</summary>
    public int Questions { get; private set; }

    /// <summary>Says how far the partition goes at this moment.</summary>
    public Task<RangeReply> AskAsync(RangeQuestion question, CancellationToken stop)
    {
        StandInPartition partition = Partition(question.Partition);
        lock (Sync)
        {
            Questions++;
            return Task.FromResult(new RangeReply(QuestionWay.Https, new RangeAnswer(partition.Range)));
        }
    }

    /// <summary>The connection breaks, and this happens before anybody can open the next receiver.</summary>
    public void BreakAnd(Action meanwhile)
    {
        lock (Sync)
        {
            Current.Break();
            meanwhile();
        }
    }

    /// <summary>A call has begun to wait, or a wait is over.</summary>
    internal void NoteCall(int change) => _openCalls += change;

    /// <summary>One more message has come to a receiver, and now so many wait there.</summary>
    internal void NoteSent(int waiting)
    {
        Sent++;
        MostWaiting = Math.Max(MostWaiting, waiting);
    }
}

/// <summary>A connection of the stand-in.</summary>
internal sealed class StandInConnection(HubStandIn hub, long number)
{
    public long Number => number;

    /// <summary>Nothing comes over it, not even that something has ended.</summary>
    public bool IsSilent { get; private set; }

    internal List<StandInReceiver> Receivers { get; } = [];

    /// <summary>Nothing comes over it any more, for any of its receivers, and nothing says so.</summary>
    public void FallSilent()
    {
        lock (hub.Sync)
        {
            IsSilent = true;
        }
    }

    /// <summary>It works again.</summary>
    public void Resume()
    {
        lock (hub.Sync)
        {
            IsSilent = false;
            Move();
        }
    }

    /// <summary>It breaks, and each of its receivers ends. The next one opens on another connection.</summary>
    public void Break()
    {
        lock (hub.Sync)
        {
            IsSilent = false;
            foreach (StandInReceiver receiver in Receivers)
            {
                receiver.End(HubEndingKind.ConnectionFailed, HubCondition.None);
            }
            if (hub.Current == this)
            {
                hub.NewConnection();
            }
        }
    }

    internal void Move()
    {
        foreach (StandInReceiver receiver in Receivers)
        {
            receiver.Move();
        }
    }
}

/// <summary>A partition of the stand-in.</summary>
internal sealed class StandInPartition(HubStandIn hub)
{
    /// <summary>
    /// In one consumer group, a sixth receiver of a partition was refused, with the condition below (<c>spikes/results/renewal-run.md</c>).
    /// </summary>
    private const int MostReceivers = 5;

    /// <summary>Every event that there ever was. The hub still has those from <see cref="_oldest"/> on.</summary>
    private readonly List<HeldEvent> _events = [];
    private int _oldest;

    /// <summary>The places of events that the hub has lost by themselves, while it holds older ones.</summary>
    private readonly HashSet<int> _lost = [];

    /// <summary>No receiver gets an event above this number yet, although the hub holds it and names it. Null if there is no such limit.</summary>
    public long? Brings { private get; set; }

    /// <summary>A receiver that is opened behind a time begins with this number, which can be from before that time. Null if it begins where it should.</summary>
    public long? BeginsEarlyAt { private get; set; }

    /// <summary>Those that the hub has open.</summary>
    internal List<StandInReceiver> Receivers { get; } = [];

    /// <summary>The last number that the hub has given, or -1.</summary>
    private long LastGiven => _events.Count == 0 ? -1 : _events[^1].Number;

    /// <summary>How far it goes. Null if it never had an event. Once all have gone, only the newest one is still named.</summary>
    internal PartitionRange? Range =>
        _events.Count == 0
            ? null
            : new PartitionRange(
                _events[Math.Min(PastLost(_oldest), _events.Count - 1)].Number,
                LastGiven,
                _events[^1].Offset,
                _events[^1].Time
            );

    /// <summary>From now on it is as if these events alone had ever been there, and the hub had removed all of them up to a number. So its answers can name less than before.</summary>
    public void BecomeAnother(long gone, params ReadOnlySpan<HeldEvent> events)
    {
        lock (hub.Sync)
        {
            if (Receivers.Count > 0)
            {
                throw new InvalidOperationException("The stand-in doesn't know what an open receiver gives then.");
            }
            _events.Clear();
            _lost.Clear();
            _oldest = 0;
            Arrive(gone, events);
        }
    }

    /// <summary>Events come to the hub.</summary>
    public void Arrive(params ReadOnlySpan<HeldEvent> events) => Arrive(gone: -1, events);

    /// <summary>
    /// Events come to the hub, and it removes its oldest ones up to a number, before an open receiver gives anything. The receiver then goes on with the oldest one that is
    /// left. No run has shown that: the shared cases say so.
    /// </summary>
    public void ArriveAndAgeOut(long gone, params ReadOnlySpan<HeldEvent> events) => Arrive(gone, events);

    /// <summary>A step of a shared case: events come, then the hub removes or loses some, and then another limit holds for what it brings. All that happens before a receiver gives anything.</summary>
    /// <param name="gone">It removes its oldest events up to this number. -1 for none.</param>
    /// <param name="lost">It loses this one, and keeps those before it. Null for none.</param>
    /// <param name="brings">The new limit. Null for none.</param>
    /// <param name="events">They come.</param>
    public void Step(long gone, long? lost, long? brings, params ReadOnlySpan<HeldEvent> events) =>
        Arrive(gone, events, () =>
        {
            Brings = brings;
            if (lost is { } number)
            {
                Lose(number);
            }
        });

    /// <summary>The hub loses this event, and keeps those before it, as after compaction.</summary>
    public void Lose(long number)
    {
        lock (hub.Sync)
        {
            int place = _events.FindIndex(one => one.Number == number);
            if (place < 0 || place == _events.Count - 1)
            {
                throw new InvalidOperationException("It is an event that the hub had, and never the newest one.");
            }
            _lost.Add(place);
        }
    }

    private int PastLost(int index)
    {
        while (_lost.Contains(index))
        {
            index++;
        }
        return index;
    }

    private void Arrive(long gone, ReadOnlySpan<HeldEvent> events, Action? meanwhile = null)
    {
        lock (hub.Sync)
        {
            foreach (HeldEvent one in events)
            {
                if (one.Number <= LastGiven)
                {
                    throw new InvalidOperationException("The hub gives each event a greater number.");
                }
                // The test can go on writing to its own memory.
                _events.Add(one with { Message = one.Message.ToArray() });
            }
            if (gone >= 0)
            {
                AgeOut(gone);
                Receivers.ForEach(receiver => receiver.PassOver(_oldest));
            }
            meanwhile?.Invoke();
            foreach (StandInReceiver receiver in Receivers)
            {
                receiver.Move();
            }
        }
    }

    /// <summary>The hub removes its oldest events, up to this number.</summary>
    public void AgeOut(long number)
    {
        lock (hub.Sync)
        {
            while (_oldest < _events.Count && _events[_oldest].Number <= number)
            {
                _oldest++;
            }
        }
    }

    /// <summary>The hub ends every receiver of the partition. What each has taken in still comes first.</summary>
    public void EndReceivers(HubEndingKind kind, HubCondition condition = HubCondition.None)
    {
        lock (hub.Sync)
        {
            foreach (StandInReceiver receiver in Receivers.ToArray())
            {
                receiver.End(kind, condition);
            }
        }
    }

    /// <summary>The event at this index, or null if there is none yet. If the hub has lost that one, the index moves on.</summary>
    /// <exception cref="InvalidOperationException">It has gone before the receiver could take it in.</exception>
    internal HeldEvent? Get(ref int index)
    {
        index = PastLost(index);
        if (index < _oldest)
        {
            throw new InvalidOperationException(
                "No run shows what an open receiver gets when its next event ages out."
            );
        }
        return index < _events.Count && !(_events[index].Number > Brings) ? _events[index] : null;
    }

    internal HubOpening Open(ReceiverRequest request, StandInConnection connection)
    {
        if (connection.IsSilent)
        {
            throw new InvalidOperationException(
                "The stand-in opens nothing on a silent connection. A layer can do that."
            );
        }
        HubOpening Refuse(HubEndingKind kind, HubCondition condition) =>
            new(new HubEnding(kind, HubStep.OpeningLink, condition, connection.Number));

        // Microsoft's documents: a reader with an epoch puts out those with a lower or an equal one, and those without. While it is there,
        // a lower one or none is refused.
        if (Receivers.Any(other => other.Epoch is { } rank && (request.Epoch is not { } own || own < rank)))
        {
            return Refuse(HubEndingKind.AnotherReader, HubCondition.LinkStolen);
        }
        if (request.Epoch is null && Receivers.Count == MostReceivers)
        {
            return Refuse(HubEndingKind.TooManyReaders, HubCondition.ResourceLimitExceeded);
        }
        if (Find(request.Place) is not { } index)
        {
            return Refuse(HubEndingKind.PlaceRefused, HubCondition.ArgumentError);
        }
        if (request.Epoch is not null)
        {
            EndReceivers(HubEndingKind.AnotherReader, HubCondition.LinkStolen);
        }
        StandInReceiver receiver = new(hub, this, connection, request, index);
        Receivers.Add(receiver);
        connection.Receivers.Add(receiver);
        receiver.Move();
        return new HubOpening(receiver);
    }

    /// <summary>
    /// Where a receiver begins, or null if the hub refuses the place. An event that has gone does not count, and the hub does not say that it
    /// has gone. A number that the hub has not given yet is refused, though not a start behind the last one.
    /// </summary>
    private int? Find(HubPlace place) =>
        place.Kind switch
        {
            HubPlaceKind.Beginning => _oldest,
            HubPlaceKind.AtNumber or HubPlaceKind.AfterNumber when place.Number > LastGiven => null,
            HubPlaceKind.AtNumber => FirstFrom(Known(place.Number)),
            HubPlaceKind.AfterNumber when place.Number == -1 => FirstFrom(0),
            HubPlaceKind.AfterNumber => FirstBehind(Known(place.Number)),
            HubPlaceKind.AtOffset => FirstFrom(NumberOf(place.Offset)),
            HubPlaceKind.AfterOffset => FirstBehind(NumberOf(place.Offset)),
            HubPlaceKind.AfterTime when BeginsEarlyAt is { } early => FirstFrom(early),
            // Whole milliseconds, and an event of exactly that one is left out.
            HubPlaceKind.AfterTime => FirstHeld(one =>
                Known(one.Time).ToUnixTimeMilliseconds() > place.Time.ToUnixTimeMilliseconds()
            ),
            _ => throw new InvalidOperationException($"There is no other kind of place, and this is {place.Kind}."),
        };

    private int FirstFrom(long number) => First(one => one.Number >= number);

    private int FirstBehind(long number) => First(one => one.Number > number);

    /// <summary>The first event that the hub still has and that this is true of, or the next one that comes.</summary>
    private int First(Predicate<HeldEvent> isIt)
    {
        int index = _events.FindIndex(isIt);
        return Math.Max(_oldest, index < 0 ? _events.Count : index);
    }

    /// <summary>The same, for what the events before the ones that it still has can't say: their times can be higher.</summary>
    private int FirstHeld(Predicate<HeldEvent> isIt)
    {
        int index = _events.FindIndex(_oldest, isIt);
        return index < 0 ? _events.Count : index;
    }

    /// <summary>
    /// The number, if it is an event's. The hub begins to count at 0, so the numbers before the first event here are those of events that have
    /// gone.
    /// </summary>
    private long Known(long number) =>
        (number >= 0 && number < _events[0].Number) || _events.Exists(one => one.Number == number)
            ? number
            : throw new InvalidOperationException("No run shows a start at a number that no event has had.");

    private static DateTimeOffset Known(DateTimeOffset time) =>
        time != default
            ? time
            : throw new InvalidOperationException("The stand-in knows only the times that the test has given it.");

    /// <summary>The number of the event with this offset. Offsets can come again: the first event that the hub still has goes before those that have gone.</summary>
    private long NumberOf(string? offset)
    {
        bool HasIt(HeldEvent one) => string.Equals(one.Offset, offset, StringComparison.Ordinal);
        int held = _events.FindIndex(_oldest, HasIt);
        return (held < 0 ? _events.Find(HasIt) : _events[held])?.Number
            ?? throw new InvalidOperationException("The stand-in knows the offsets of its own events only.");
    }
}

/// <summary>A receiver of the stand-in. Everything in it happens under the hub's lock.</summary>
internal sealed class StandInReceiver(
    HubStandIn hub,
    StandInPartition partition,
    StandInConnection connection,
    ReceiverRequest request,
    int next
) : IHubReceiver
{
    /// <summary>What has arrived and was not taken yet.</summary>
    private readonly List<ReadOnlyMemory<byte>> _waiting = [];
    private long _waitingBytes;
    private int _next = next;

    /// <summary>Somebody has asked for messages. Before that, the hub sends none.</summary>
    private bool _hasAsked;

    /// <summary>The hub has ended it.</summary>
    private HubEnding? _ending;

    /// <summary>The ending has come over the connection, which it cannot during a silence.</summary>
    private bool _hasEndingArrived;
    private bool _isClosed;
    private TaskCompletionSource<HubDelivery>? _caller;

    public long Connection => connection.Number;

    internal long? Epoch => request.Epoch;

    public async ValueTask<HubDelivery> ReceiveAsync(CancellationToken stop)
    {
        TaskCompletionSource<HubDelivery> caller;
        lock (hub.Sync)
        {
            if (_caller is not null)
            {
                throw new InvalidOperationException("Somebody waits for this receiver already.");
            }
            if (!_hasAsked)
            {
                _hasAsked = true;
                TakeIn();
            }
            // A call that was given up before it began takes what is there, and never waits. So nobody who counts the open calls sees it.
            if (TryTake(out HubDelivery there) || _isClosed || stop.IsCancellationRequested)
            {
                return there;
            }
            _caller = caller = new TaskCompletionSource<HubDelivery>(
                TaskCreationOptions.RunContinuationsAsynchronously
            );
            hub.NoteCall(1);
        }
        // At once, if the token has fired meanwhile.
        await using (stop.UnsafeRegister(_ => GiveUp(caller), null))
        {
            return await caller.Task;
        }
    }

    public void Close()
    {
        lock (hub.Sync)
        {
            _isClosed = true;
            _waiting.Clear();
            _ending = null;
            partition.Receivers.Remove(this);
            connection.Receivers.Remove(this);
            Answer(default);
        }
    }

    internal void End(HubEndingKind kind, HubCondition condition)
    {
        // What the hub has said first counts.
        _ending ??= new HubEnding(kind, HubStep.Receiving, condition, connection.Number);
        partition.Receivers.Remove(this);
        Move();
    }

    /// <summary>The events before this index have gone.</summary>
    internal void PassOver(int oldest) => _next = Math.Max(_next, oldest);

    /// <summary>Takes in what the hub has and the limits allow, and answers a caller that waits.</summary>
    internal void Move()
    {
        TakeIn();
        AnswerIfThere();
    }

    private void TakeIn()
    {
        while (
            _hasAsked
            && !connection.IsSilent
            && _ending is null
            && !_isClosed
            && _waiting.Count < request.Limits.Messages
            && _waitingBytes < request.Limits.Bytes
            && partition.Get(ref _next) is { } one
        )
        {
            _next++;
            _waiting.Add(one.Message);
            _waitingBytes += one.Message.Length;
            hub.NoteSent(_waiting.Count);
        }
        _hasEndingArrived |= _ending is not null && !connection.IsSilent;
    }

    /// <summary>Takes what waits, or else the ending. Room is made by it, so more can come in at once.</summary>
    private bool TryTake(out HubDelivery there)
    {
        if (_waiting.Count > 0)
        {
            there = new HubDelivery([.. _waiting]);
            _waiting.Clear();
            _waitingBytes = 0;
            TakeIn();
            return true;
        }
        there = _hasEndingArrived && _ending is { } ending ? new HubDelivery(ending) : default;
        return !there.IsGivenUp;
    }

    private void AnswerIfThere()
    {
        if (_caller is not null && TryTake(out HubDelivery there))
        {
            Answer(there);
        }
    }

    private void GiveUp(TaskCompletionSource<HubDelivery> caller)
    {
        lock (hub.Sync)
        {
            if (_caller == caller)
            {
                Answer(default);
            }
        }
    }

    private void Answer(HubDelivery delivery)
    {
        TaskCompletionSource<HubDelivery>? caller = _caller;
        _caller = null;
        if (caller is not null)
        {
            hub.NoteCall(-1);
            caller.SetResult(delivery);
        }
    }
}
