using System.Text.Json.Nodes;
using Shouldly;
using Spruit.EventHubs.Events;
using Spruit.EventHubs.Live;
using Spruit.EventHubs.Questions;
using Spruit.EventHubs.Reading;
using Spruit.EventHubs.Retries;
using Spruit.EventHubs.Tests.Live;
using Spruit.EventHubs.Tests.Storage;
using Xunit;
using static Spruit.EventHubs.Tests.Live.AmqpBytes;

#pragma warning disable VSTHRD003 // The tests start the read, do something else meanwhile, and wait for it only then.

namespace Spruit.EventHubs.Tests.Reading;

/// <summary>
/// A read from files and hub whose connection breaks, or does not come about: in the look before the first event, in the check at the switch, and right behind it. What
/// a break does further on is in <see cref="OpenAgainTests"/>.
/// </summary>
public sealed class PartitionOpenAgainTests
{
    private static readonly TimeSpan s_tick = TimeSpan.FromTicks(1);
    private static readonly HubEnding s_busy = new(HubEndingKind.Busy, HubStep.OpeningLink, HubCondition.ServerBusy);

    private readonly SetClock _clock = new();
    private readonly NotedStrategy _strategy = new();

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    /// <summary>Stands before the hub. Some openings come to nothing.</summary>
    private sealed class Door(HubStandIn hub) : IHubConnector
    {
        public int Openings { get; private set; }

        /// <summary>What comes of the opening with this number, from one on. Null for the hub's own answer.</summary>
        public Func<int, HubEnding?> Refuses { get; init; } = static _ => null;

        /// <summary>From this opening on, none gets an answer.</summary>
        public int SilentFrom { get; init; } = int.MaxValue;

        /// <summary>Somebody waits for such an answer.</summary>
        public bool IsAsked { get; private set; }

        public async Task<HubOpening> OpenAsync(ReceiverRequest request, CancellationToken stop)
        {
            Openings++;
            if (Openings >= SilentFrom)
            {
                TaskCompletionSource never = new(TaskCreationOptions.RunContinuationsAsynchronously);
                IsAsked = true;
                await never.Task.WaitAsync(stop).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                IsAsked = false;
                return new HubOpening(new HubEnding(HubEndingKind.GivenUp, HubStep.Tcp));
            }
            return Refuses(Openings) is { } ending ? new HubOpening(ending) : await hub.OpenAsync(request, stop);
        }
    }

    private static StoredEntry[] Files(string sketch) =>
        [new StoredEntry(StoredPartition.NameAt(0), FileSketch.Of(sketch).InAList(0).Bytes.ToArray())];

    /// <summary>The hub's message for the event that a file has under this number. Its offset can be another one there.</summary>
    private static HeldEvent Held(long number, string? offset = null)
    {
        string own = offset ?? FileSketch.OffsetOf($"{number}");
        DateTimeOffset time = FileSketch.Moment.AddSeconds(number);
        byte[] annotations = Section(
            0x72,
            LongMap([
                Symbol("x-opt-sequence-number"),
                LiveMessages.Number(number),
                Symbol("x-opt-offset"),
                Text(own),
                Symbol("x-opt-enqueued-time"),
                LiveMessages.Timestamp(time.ToUnixTimeMilliseconds()),
            ])
        );
        return new HeldEvent(number, own, (byte[])[.. annotations, .. Section(0x75, Binary(1, 2, 3))]);
    }

    private static HubStandIn HubWith(params HeldEvent[] events)
    {
        HubStandIn hub = new();
        hub.Partition().Arrive(events);
        return hub;
    }

    private Task JoinAsync(
        StoredEntry[] entries,
        IHubConnector hub,
        Func<PartitionReader, Task> read,
        TimeSpan? limit = null,
        CancellationToken? stop = null,
        IHubQuestion? question = null
    ) =>
        StoredPartition.JoinAsync(
            entries,
            new PartitionRead
            {
                HubStrategy = _strategy,
                HubQuestion = question,
                HubTimeout = limit ?? TimeSpan.FromMinutes(5),
                Stop = stop,
            },
            hub,
            most: 100,
            _clock,
            (reader, _) => read(reader.ShouldNotBeNull())
        );

    private static async Task<string> NextAsync(PartitionReader reader) =>
        await reader.ReadAsync() switch
        {
            PartitionItem.Events =>
                $"{reader.Origin} {string.Join(' ', reader.Events.Select(static one => one.SequenceNumber))}",
            PartitionItem.Gap => $"{reader.Gap.Reason}",
            PartitionItem item => $"{item}",
        };

    /// <summary>Once somebody waits until this moment, it comes.</summary>
    private async Task GoToAsync(double seconds)
    {
        TimeSpan moment = TimeSpan.FromSeconds(seconds);
        await SignInStage.UntilAsync(() => _clock.WaitsFor(moment));
        _clock.Advance(moment - _clock.GetElapsedTime(0));
    }

    /// <summary>
    /// The connection breaks right behind the switch, before the hub has given anything new. What has to come back is the hub's own copy of the files' last event, and
    /// not the files' one: with another offset, that would end a healthy read.
    /// </summary>
    [Theory]
    [InlineData(null)]
    [InlineData("in the other region")]
    public async Task ReadAsync_ABreakRightBehindTheSwitch_GoesOnWithTheHubsNextEvent(string? offsetAtTheHub)
    {
        HubStandIn hub = HubWith(Held(1), Held(2, offsetAtTheHub));

        await JoinAsync(Files("1 2"), hub, async reader =>
        {
            (await NextAsync(reader)).ShouldBe("Files 1 2");
            (await NextAsync(reader)).ShouldBe("ModeChange");
            if (offsetAtTheHub is not null)
            {
                (await NextAsync(reader)).ShouldBe("PositionUnproven");
            }
            hub.Current.Break();
            hub.Partition().Arrive(Held(3), Held(4));
            (await NextAsync(reader)).ShouldBe("Live 3 4");
        });

        hub.Openings.Select(static one => one.Place).ShouldBe([HubPlace.Beginning, HubPlace.At(2), HubPlace.At(2)]);
        hub.OpenReceivers.ShouldBe(1);
    }

    /// <summary>Events 4 and 5 come and go while the read waits in the hub, and nothing follows. It hears of that after its silence time, like a read from the hub alone (decision 0166).</summary>
    [Fact]
    public async Task ReadAsync_EverythingGoesBehindTheSwitch_IsReported()
    {
        HubStandIn hub = HubWith(Held(1), Held(2), Held(3));

        await JoinAsync(
            Files("1 2"),
            hub,
            async reader =>
            {
                (await NextAsync(reader)).ShouldBe("Files 1 2");
                (await NextAsync(reader)).ShouldBe("ModeChange");
                (await NextAsync(reader)).ShouldBe("Live 3");
                Task<string> next = NextAsync(reader);
                await WaitsAsync(openings: 2);
                hub.Partition().ArriveAndAgeOut(5, Held(4), Held(5));
                // The share on top of the silence is drawn by chance. So the clock goes to the end of the wait, whenever that is.
                _clock.Advance(_clock.Next.ShouldNotBeNull());
                await WaitsAsync(openings: 3);
                hub.Questions.ShouldBe(1);
                hub.Openings[^1].Place.ShouldBe(HubPlace.At(3));
                _clock.Advance(_clock.Next.ShouldNotBeNull());

                (await SignInStage.SoonAsync(next)).ShouldBe("LivePositionMissing");
                reader.Gap.LastKnown.ShouldNotBeNull().SequenceNumber.ShouldBe(3);
                hub.Partition().Arrive(Held(6));
                (await NextAsync(reader)).ShouldBe("Live 6");
            },
            question: hub
        );

        // Its receiver is open, and nothing but its wait has a timer.
        Task WaitsAsync(int openings) =>
            SignInStage.UntilAsync(() =>
                hub.Openings.Count == openings && hub.OpenCalls == 1 && _clock.Next is not null
            );
    }

    /// <summary>The shared case, with a break between the switch and the next event. The hub's copy of the last event can't be read, and shows the place all the same.</summary>
    [Fact]
    public async Task ReadAsync_ABreakBehindASwitchAtAnUnreadableMessage_GivesTheSameItems()
    {
        string folder = Path.Combine(LiveCaseTests.s_root, "caught-up-at-an-unreadable-message");
        // As in the case, but for the last event: it comes only after the break.
        HeldEvent[] events = LiveCaseTests.EventsOf(folder);
        HubStandIn hub = HubWith(events[..^1]);
        hub.Partition().AgeOut(1);
        List<JsonNode> lines = [];
        int expected = (await File.ReadAllLinesAsync(Path.Combine(folder, "expected.jsonl"), Cancel)).Length;

        await JoinAsync(SwitchCaseTests.FilesOf(folder), hub, async reader =>
        {
            while (lines.Count < expected)
            {
                PartitionItem item = await reader.ReadAsync();
                item.ShouldNotBe(PartitionItem.Failed, $"{reader.Failure}");
                lines.AddRange(SwitchCaseTests.LinesOf(reader, item, includeOffset: false));
                if (item is PartitionItem.ModeChange)
                {
                    hub.Current.Break();
                    hub.Partition().Arrive(events[^1]);
                }
            }
        });

        SwitchCaseTests.ShouldBe(lines, folder);
        hub.Openings.Count.ShouldBe(3);
        hub.Openings[2].Place.ShouldBe(hub.Openings[1].Place);
    }

    /// <summary>Until the time of the look was over, no receiver had opened. So the hub was not silent: the error says what failed last.</summary>
    [Fact]
    public async Task ReadAsync_NoOpeningWorksInTheLook_SaysWhatFailedLast()
    {
        Door door = new(new HubStandIn()) { Refuses = static _ => s_busy };
        _strategy.Wait = TimeSpan.FromSeconds(3);

        await JoinAsync(Files("1 2"), door, async reader =>
        {
            Task<PartitionItem> reading = reader.ReadAsync().AsTask();
            await GoToAsync(3);
            await GoToAsync(6);
            await SignInStage.UntilAsync(() => _clock.WaitsFor(TimeSpan.FromSeconds(9)));
            await GoToAsync(StoredPartition.AnswerTime.TotalSeconds);
            (await reading).ShouldBe(PartitionItem.Failed);
            reader.Failure.ShouldBe(new PartitionFailure { Hub = LiveFailure.Of(s_busy) });
        });

        (door.Openings, _clock.Waiting).ShouldBe((2, 0));
    }

    /// <summary>The first opening gets no answer, as behind a firewall that drops everything. So nobody has asked the hub yet, and it was not silent.</summary>
    [Fact]
    public async Task ReadAsync_TheFirstOpeningHangsInTheLook_DoesNotSayThatTheHubIsSilent()
    {
        Door door = new(new HubStandIn()) { SilentFrom = 1 };

        await JoinAsync(Files("1 2"), door, async reader =>
        {
            Task<PartitionItem> reading = reader.ReadAsync().AsTask();
            await SignInStage.UntilAsync(() => door.Openings == 1);
            await GoToAsync(StoredPartition.AnswerTime.TotalSeconds);
            (await reading).ShouldBe(PartitionItem.Failed);
            reader.Failure.ShouldBe(
                new PartitionFailure { Hub = LiveFailure.Of(new HubEnding(HubEndingKind.GivenUp, HubStep.Name)) }
            );
        });

        _clock.Waiting.ShouldBe(0);
    }

    /// <summary>A receiver has opened in the end, and the hub gives nothing. That is the hub's silence, whatever had failed before.</summary>
    [Fact]
    public async Task ReadAsync_AnOpeningWorksLaterAndTheHubIsSilent_SaysThatItIsSilent()
    {
        HubStandIn hub = new();
        Door door = new(hub) { Refuses = static number => number == 1 ? s_busy : null };

        await JoinAsync(Files("1 2"), door, async reader =>
        {
            Task<PartitionItem> reading = reader.ReadAsync().AsTask();
            await SignInStage.UntilAsync(() => hub.OpenCalls == 1);
            await GoToAsync(StoredPartition.AnswerTime.TotalSeconds);
            (await reading).ShouldBe(PartitionItem.Failed);
            reader.Failure.ShouldBe(new PartitionFailure { IsHubSilent = true });
        });

        (door.Openings, _clock.Waiting).ShouldBe((2, 0));
    }

    /// <summary>The start is made again, and the time of the look does not begin anew.</summary>
    [Fact]
    public async Task ReadAsync_ABreakInTheLook_LeavesItsTimeAsItWas()
    {
        HubStandIn hub = new();

        await JoinAsync(Files("1 2"), hub, async reader =>
        {
            Task<PartitionItem> reading = reader.ReadAsync().AsTask();
            await SignInStage.UntilAsync(() => hub.OpenCalls == 1);
            _clock.Advance(TimeSpan.FromSeconds(3));
            hub.Current.Break();
            await SignInStage.UntilAsync(() => hub is { Openings.Count: 2, OpenCalls: 1 });
            _clock.Advance(StoredPartition.AnswerTime - TimeSpan.FromSeconds(3) - s_tick);
            reading.IsCompleted.ShouldBeFalse();
            _clock.Advance(s_tick);
            (await SignInStage.SoonAsync(reading)).ShouldBe(PartitionItem.Failed);
            reader.Failure.ShouldBe(new PartitionFailure { IsHubSilent = true });
        });

        hub.Openings.ShouldAllBe(static one => one.Place == HubPlace.Beginning);
        (hub.OpenReceivers, _clock.Waiting).ShouldBe((0, 0));
    }

    [Fact]
    public async Task ReadAsync_OpeningsFailAtTheSwitchAndALaterOneWorks_GoesOnLive()
    {
        HubStandIn hub = HubWith(Held(1), Held(2), Held(3));
        Door door = new(hub) { Refuses = static number => number is 2 or 3 ? s_busy : null };

        await JoinAsync(Files("1 2"), door, async reader =>
        {
            (await NextAsync(reader)).ShouldBe("Files 1 2");
            (await NextAsync(reader)).ShouldBe("ModeChange");
            (await NextAsync(reader)).ShouldBe("Live 3");
        });

        door.Openings.ShouldBe(4);
    }

    /// <summary>
    /// The hub can't be opened. The tries of a check come to nothing, and the read goes on in the files. No new file comes for the silence time. With the hub away, nobody can tell a stalled Capture from a quiet
    /// partition, so the read needs the hub then (decision 0110, point 12). Its tries come to nothing too, and that is a failure with all that is known of it, and never a cancellation.
    /// </summary>
    [Theory]
    [InlineData(nameof(HubEndingKind.Busy), nameof(RetryFailure.Busy))]
    [InlineData(nameof(HubEndingKind.TooManyReaders), nameof(RetryFailure.TooManyReaders))]
    [InlineData(nameof(HubEndingKind.ConnectionFailed), nameof(RetryFailure.BrokenOff))]
    [InlineData(nameof(HubEndingKind.Other), nameof(RetryFailure.Unknown))]
    public async Task ReadAsync_NoOpeningWorksAtTheSwitch_SaysHowOftenItWasTried(string kind, string heard)
    {
        HubEnding ending = new(Enum.Parse<HubEndingKind>(kind), HubStep.OpeningLink);
        Door door = new(HubWith(Held(1), Held(2))) { Refuses = number => number > 1 ? ending : null };
        _strategy.Most = 3;

        await JoinAsync(Files("1 2"), door, async reader =>
        {
            (await NextAsync(reader)).ShouldBe("Files 1 2");
            Task<PartitionItem> reading = reader.ReadAsync().AsTask();
            await PassSilenceAsync(door, reading);
            (await reading).ShouldBe(PartitionItem.Failed);
            RequestEnd end = new(RequestEndReason.GivenUp, TimeSpan.Zero, Tries: 3, Enum.Parse<RetryFailure>(heard));
            reader.Failure.ShouldBe(new PartitionFailure { Hub = LiveFailure.Of(ending, end), LastSequenceNumber = 2 });
        });

        // The look before the first event, three tries of each of the three checks within the silence, and three at the switch.
        door.Openings.ShouldBe(1 + (3 * 3) + 3);
    }

    /// <summary>Lets the silence of the files go by in small steps, and what the hub's limit allows at the switch.</summary>
    /// <param name="door">Stands before the hub.</param>
    /// <param name="reading">The read's next item.</param>
    /// <param name="limit">So long the hub is tried. Null if no opening waits for an answer.</param>
    private async Task PassSilenceAsync(Door door, Task reading, TimeSpan? limit = null)
    {
        int seen = 0;
        TimeSpan? over = null;
        TimeSpan step = TimeSpan.FromSeconds(0.25);
        // The silence stands still while the hub is asked (decision 0187, point 10).
        TimeSpan atTheHub = TimeSpan.Zero;
        // An opening waits for its answer once its limit has a timer. The clock hasn't moved since it was asked for.
        bool WaitsForTheHub()
        {
            if (!door.IsAsked)
            {
                return false;
            }
            if (door.Openings != seen)
            {
                (seen, over) = (door.Openings, _clock.GetElapsedTime(0) + limit);
            }
            return over is { } moment && _clock.WaitsFor(moment);
        }
        // The switch has a timer for the next listing too, also while its tries run. So that timer alone shows a rest only before the silence is over.
        bool WaitsForFiles() =>
            _clock.GetElapsedTime(0) - atTheHub < StoredPartition.Wait.Silence
            && SwitchCaseTests.WaitsInTheFiles(_clock);
        while (!reading.IsCompleted)
        {
            await SignInStage.UntilAsync(() => WaitsForTheHub() || WaitsForFiles() || reading.IsCompleted);
            _clock.GetElapsedTime(0).ShouldBeLessThan(TimeSpan.FromMinutes(2));
            atTheHub += WaitsForTheHub() ? step : TimeSpan.Zero;
            _clock.Advance(step);
        }
        _clock.GetElapsedTime(0).ShouldBeGreaterThanOrEqualTo(StoredPartition.Wait.Silence);
    }

    /// <summary>The same with openings that get no answer. The time for all tries is over before a check is.</summary>
    [Fact]
    public async Task ReadAsync_NoOpeningIsAnsweredAtTheSwitch_SaysHowLongItWasTried()
    {
        Door door = new(HubWith(Held(1), Held(2))) { SilentFrom = 2 };
        TimeSpan limit = StoredPartition.AnswerTime - TimeSpan.FromSeconds(2);

        await JoinAsync(
            Files("1 2"),
            door,
            async reader =>
            {
                (await NextAsync(reader)).ShouldBe("Files 1 2");
                Task<PartitionItem> reading = reader.ReadAsync().AsTask();
                await PassSilenceAsync(door, reading, limit);
                (await reading).ShouldBe(PartitionItem.Failed);
                LiveFailure failure = reader.Failure.ShouldNotBeNull().Hub.ShouldNotBeNull();
                failure.Ending.ShouldNotBeNull().Kind.ShouldBe(HubEndingKind.GivenUp);
                failure.Tries.ShouldBe(new RequestEnd(RequestEndReason.TimeIsUp, limit, Tries: 1, LastFailure: null));
            },
            limit
        );

        _clock.Waiting.ShouldBe(0);
    }

    /// <summary>
    /// At the files' end the hub begins later than it should, so the read waits for new files. None comes for the silence time, and by then the hub can't be reached. The read tries it for as long as its limit
    /// allows. The hub was not silent, and the error says so.
    /// </summary>
    [Fact]
    public async Task ReadAsync_TheHubCannotBeReachedAfterTheSilenceOfTheFiles_DoesNotSayThatItIsSilent()
    {
        HubStandIn hub = HubWith(Held(1), Held(2), Held(5));
        Door door = new(hub) { SilentFrom = 3 };
        TimeSpan limit = TimeSpan.FromSeconds(10);

        await JoinAsync(
            Files("1 2"),
            door,
            async reader =>
            {
                (await NextAsync(reader)).ShouldBe("Files 1 2");
                hub.Partition().AgeOut(2);
                Task<PartitionItem> reading = reader.ReadAsync().AsTask();
                await PassSilenceAsync(door, reading, limit);
                (await reading).ShouldBe(PartitionItem.Failed);
                PartitionFailure failure = reader.Failure.ShouldNotBeNull();
                (failure.IsHubSilent, failure.LastSequenceNumber).ShouldBe((false, 2));
                failure
                    .Hub.ShouldNotBeNull()
                    .Tries.ShouldBe(new RequestEnd(RequestEndReason.TimeIsUp, limit, Tries: 1, LastFailure: null));
            },
            limit
        );

        door.Openings.ShouldBe(3);
        _clock.Waiting.ShouldBe(0);
    }

    /// <summary>
    /// Lets the time go by from one timer to the next, until this has come. Each step ends a wait, so the read comes on with each. If only a longer time than the answer time is left, such as the read's limit, the read is
    /// just about to go on, and the clock stands still.
    /// </summary>
    internal static async Task PassTimersAsync(SetClock clock, Func<bool> hasCome)
    {
        for (int steps = 0; !hasCome(); steps++)
        {
            steps.ShouldBeLessThan(1_000, "it never comes");
            TimeSpan? next = null;
            await SignInStage.UntilAsync(() => hasCome() || (next = clock.Next) <= StoredPartition.AnswerTime);
            if (hasCome())
            {
                // The time that was read belongs to what was there before.
                return;
            }
            clock.Advance(next.GetValueOrDefault());
        }
    }

    /// <summary>
    /// The strategy never gives up, but waits a second before each other try. So the time of each check is over in the middle of the tries, and no receiver was ever open. That shows that the hub is away too. After the
    /// silence of the files the read needs the hub, and ends by its limit.
    /// </summary>
    [Fact]
    public async Task ReadAsync_TheTimeOfEachCheckEndsBetweenTwoTries_CountsAsAway()
    {
        Door door = new(HubWith(Held(1), Held(2))) { Refuses = static number => number > 1 ? s_busy : null };

        await JoinAsync(
            Files("1 2"),
            door,
            async reader =>
            {
                (await NextAsync(reader)).ShouldBe("Files 1 2");
                // It would wait before the first try of all too.
                _strategy.Wait = TimeSpan.FromSeconds(1);
                Task<PartitionItem> reading = reader.ReadAsync().AsTask();
                await PassTimersAsync(_clock, () => reading.IsCompleted);
                (await reading).ShouldBe(PartitionItem.Failed);
                PartitionFailure failure = reader.Failure.ShouldNotBeNull();
                failure.IsHubSilent.ShouldBeFalse();
                failure.Hub.ShouldNotBeNull().Ending.ShouldBe(s_busy);
            },
            TimeSpan.FromSeconds(20)
        );

        _clock.GetElapsedTime(0).ShouldBeGreaterThanOrEqualTo(StoredPartition.Wait.Silence);
    }

    /// <summary>The hub can be reached, and has removed the last event. So each check brings nothing, as on a quiet partition, and the hub still names that event as its newest one (decision 0192). That is no sign of a stall, and the read goes on listing the files.</summary>
    [Fact]
    public async Task ReadAsync_TheHubIsThereAndHasNothing_NeverSwitches()
    {
        HubStandIn hub = HubWith(Held(1), Held(2));
        Door door = new(hub);
        using CancellationTokenSource program = CancellationTokenSource.CreateLinkedTokenSource(Cancel);

        await JoinAsync(
            Files("1 2"),
            door,
            async reader =>
            {
                (await NextAsync(reader)).ShouldBe("Files 1 2");
                hub.Partition().AgeOut(2);
                Task<PartitionItem> reading = reader.ReadAsync().AsTask();
                await PassTimersAsync(_clock, () =>
                    _clock.GetElapsedTime(0) > StoredPartition.Wait.Silence * 4 || reading.IsCompleted
                );
                reading.IsCompleted.ShouldBeFalse($"{reader.Failure}");
                // One question for each check. The first opening was the look before the read's first event, and the last check can still be under way.
                hub.Questions.ShouldBeGreaterThan(2);
                hub.Questions.ShouldBeInRange(door.Openings - 2, door.Openings - 1);
                await program.CancelAsync();
                await Should.ThrowAsync<OperationCanceledException>(() => SignInStage.SoonAsync(reading));
            },
            stop: program.Token,
            question: hub
        );
    }

    /// <summary>The program cancels while Spruit tries at the switch. That alone is a cancellation.</summary>
    [Fact]
    public async Task ReadAsync_CancelledWhileItTriesAtTheSwitch_IsCancelled()
    {
        Door door = new(HubWith(Held(1), Held(2))) { SilentFrom = 2 };
        using CancellationTokenSource program = CancellationTokenSource.CreateLinkedTokenSource(Cancel);

        await JoinAsync(
            Files("1 2"),
            door,
            async reader =>
            {
                (await NextAsync(reader)).ShouldBe("Files 1 2");
                Task<PartitionItem> reading = reader.ReadAsync().AsTask();
                await SignInStage.UntilAsync(() => door.Openings == 2);
                await program.CancelAsync();
                await Should.ThrowAsync<OperationCanceledException>(() => SignInStage.SoonAsync(reading));
                reader.Failure.ShouldBeNull();
            },
            stop: program.Token
        );

        _clock.Waiting.ShouldBe(0);
    }
}
