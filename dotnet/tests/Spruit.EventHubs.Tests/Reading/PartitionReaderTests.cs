using System.Reflection;
using Shouldly;
using Spruit.EventHubs.Events;
using Spruit.EventHubs.Live;
using Spruit.EventHubs.Questions;
using Spruit.EventHubs.Reading;
using Spruit.EventHubs.Retries;
using Spruit.EventHubs.Storage;
using Spruit.EventHubs.Tests.Live;
using Spruit.EventHubs.Tests.Storage;
using Xunit;
using static Spruit.EventHubs.Tests.Live.AmqpBytes;

#pragma warning disable VSTHRD003 // The tests start the read, do something else meanwhile, and wait for it only then.

namespace Spruit.EventHubs.Tests.Reading;

/// <summary>
/// What the shared cases (<see cref="SwitchCaseTests"/>) don't show of a read from files and hub: when the hub is asked and for what, and how each failure ends the
/// read. Nothing but the files' own end may lead to the hub, and nothing but a check that has passed to its events.
/// </summary>
public sealed class PartitionReaderTests
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    /// <summary>Stands before the hub, and can do something else as a receiver opens.</summary>
    private sealed class Door(HubStandIn hub) : IHubConnector
    {
        public int Openings { get; private set; }

        /// <summary>What happens in place of an opening. Null for the opening itself.</summary>
        public Func<Task<HubOpening>>? Instead { get; init; }

        /// <summary>So many openings go through before that.</summary>
        public int Before { get; init; }

        public Task<HubOpening> OpenAsync(ReceiverRequest request, CancellationToken stop)
        {
            Openings++;
            return Instead is { } other && Openings > Before ? other() : hub.OpenAsync(request, stop);
        }
    }

    internal static StoredEntry[] EntriesOf(params string[] sketches) =>
        [
            .. sketches.Select(
                (sketch, index) =>
                    new StoredEntry(StoredPartition.NameAt(index), FileSketch.Of(sketch).InAList(index).Bytes.ToArray())
            ),
        ];

    /// <summary>The hub's message for the event that a sketch of a file has under this number, or for one that comes so many milliseconds later, or has another offset.</summary>
    internal static HeldEvent Held(long number, long later = 0, string? offset = null)
    {
        offset ??= FileSketch.OffsetOf($"{number}");
        byte[] message = [.. AnnotationsOf(number, later, offset), .. Section(0x75, Binary(1, 2, 3))];
        return new HeldEvent(number, offset, message, Position(number, later).EnqueuedTime);
    }

    private static byte[] AnnotationsOf(long number, long later, string offset) =>
        Section(
            0x72,
            LongMap([
                Symbol("x-opt-sequence-number"),
                LiveMessages.Number(number),
                Symbol("x-opt-offset"),
                Text(offset),
                Symbol("x-opt-enqueued-time"),
                LiveMessages.Timestamp(Position(number, later).EnqueuedTime.ToUnixTimeMilliseconds()),
            ])
        );

    internal static HubStandIn HubWith(params HeldEvent[] events)
    {
        HubStandIn hub = new();
        hub.Partition().Arrive(events);
        return hub;
    }

    private static Task JoinAsync(
        StoredEntry[] entries,
        IHubConnector hub,
        Func<PartitionReader, Task> read,
        PartitionRead? how = null,
        TimeProvider? clock = null
    ) =>
        StoredPartition.JoinAsync(
            entries,
            how ?? new PartitionRead(),
            hub,
            most: 100,
            clock ?? new SetClock(),
            (reader, _) => read(reader.ShouldNotBeNull())
        );

    internal static async Task ShouldGiveAsync(PartitionReader reader, ReadOrigin origin, params long[] numbers)
    {
        (await reader.ReadAsync()).ShouldBe(PartitionItem.Events, $"{reader.Failure}");
        (reader.Origin, string.Join(' ', reader.Events.Select(one => one.SequenceNumber))).ShouldBe(
            (origin, string.Join(' ', numbers))
        );
    }

    internal static async Task ShouldSwitchAsync(PartitionReader reader, long reference)
    {
        (await reader.ReadAsync()).ShouldBe(PartitionItem.ModeChange, $"{reader.Failure}");
        reader.ModeChange.ShouldBe(
            new ModeChange(ReadOrigin.Files, ReadOrigin.Live, ModeChangeReason.CaughtUp, reference)
        );
    }

    /// <summary>The read is about to go past an event that it knows of. It says so first, and goes on.</summary>
    /// <param name="reader">The reader.</param>
    /// <param name="origin">Where the events come from.</param>
    /// <param name="last">The last event that has come out.</param>
    /// <param name="behind">What comes out next, behind the gap item.</param>
    internal static async Task ShouldTellAsync(
        PartitionReader reader,
        ReadOrigin origin,
        long last,
        params long[] behind
    )
    {
        (await reader.ReadAsync()).ShouldBe(PartitionItem.Gap, $"{reader.Failure}");
        reader.Gap.ShouldBe(new Gap(GapReason.KnownEventMissing, Position(last), Position(behind[0])));
        await ShouldGiveAsync(reader, origin, behind);
    }

    /// <summary>The read ends with a failure, and each further call gives the same one.</summary>
    internal static async Task<PartitionFailure> ShouldFailAsync(PartitionReader reader)
    {
        (await reader.ReadAsync()).ShouldBe(PartitionItem.Failed);
        PartitionFailure failure = reader.Failure.ShouldNotBeNull();
        (await reader.ReadAsync()).ShouldBe(PartitionItem.Failed);
        reader.Failure.ShouldBeSameAs(failure);
        return failure;
    }

    /// <summary>The read ends with an exception, and each further call gives the same one. For a cancellation, .NET makes a new one each time.</summary>
    internal static async Task<TException> ShouldThrowAsync<TException>(PartitionReader reader)
        where TException : Exception
    {
        TException first = await Should.ThrowAsync<TException>(async () => await reader.ReadAsync());
        TException second = await Should.ThrowAsync<TException>(async () => await reader.ReadAsync());
        (first is OperationCanceledException || ReferenceEquals(first, second)).ShouldBeTrue($"{second}");
        return first;
    }

    /// <summary>Most shared cases can't show where the receiver opens. If that were right behind the last event, a hub that lacks it would go unnoticed.</summary>
    [Fact]
    public async Task ReadAsync_TheFilesHaveRunOut_AsksTheHubForTheLastEventItself()
    {
        HubStandIn hub = HubWith(Held(2), Held(3), Held(4));
        SetClock clock = new();

        await JoinAsync(EntriesOf("1", "2 3"), hub, clock: clock, read: async reader =>
        {
            (reader.FileCount, reader.AlmostFitting).ShouldBe((2, 0));
            await ShouldGiveAsync(reader, ReadOrigin.Files, 1);
            await ShouldGiveAsync(reader, ReadOrigin.Files, 2, 3);
            // The program has the last event of the files, and hasn't asked for more. The one opening was the look before the first event.
            hub.Openings.ShouldHaveSingleItem().Place.ShouldBe(HubPlace.Beginning);
            // Nor does its limit go on.
            (hub.OpenReceivers, clock.Waiting).ShouldBe((0, 0));
            await ShouldSwitchAsync(reader, 3);
            await ShouldGiveAsync(reader, ReadOrigin.Live, 4);
        });

        hub.Openings.Count.ShouldBe(2);
        hub.Openings[1].Place.ShouldBe(HubPlace.At(3));
        foreach (ReceiverRequest asked in hub.Openings)
        {
            (asked.Namespace, asked.Hub, asked.ConsumerGroup, asked.Partition).ShouldBe(
                ("contoso.servicebus.windows.net", "orders", "$Default", "0")
            );
        }
    }

    /// <summary>The last file's clock was ahead. The merge time never goes back, so the live events have the files' one.</summary>
    [Fact]
    public async Task ReadAsync_TheLastFileHasALaterTime_TheMergeTimeGoesOnFromIt()
    {
        HubStandIn hub = HubWith(Held(2), Held(3));

        await JoinAsync(EntriesOf("1@60000 2"), hub, async reader =>
        {
            await ShouldGiveAsync(reader, ReadOrigin.Files, 1, 2);
            await ShouldSwitchAsync(reader, 2);
            await ShouldGiveAsync(reader, ReadOrigin.Live, 3);
            reader.Events[0].MergeTime.ShouldBe(FileSketch.Moment.AddSeconds(60));
        });
    }

    /// <summary>Such a read can also mean that the names have another format. The two counts are there before the first item.</summary>
    [Fact]
    public async Task ReadAsync_NoNameFits_BeginsAtTheHubsBeginningAndTheCountsSayWhy()
    {
        HubStandIn hub = HubWith(Held(5), Held(6));
        StoredEntry[] entries = [.. EntriesOf("1").Select(entry => entry with { Name = $"{entry.Name}.bak" })];

        await JoinAsync(entries, hub, async reader =>
        {
            (reader.FileCount, reader.AlmostFitting).ShouldBe((0, 1));
            await ShouldGiveAsync(reader, ReadOrigin.Live, 5, 6);
        });

        hub.Openings.ShouldHaveSingleItem().Place.ShouldBe(HubPlace.Beginning);
    }

    /// <summary>It was asked before the first event, and once more at the files' end. No receiver is open.</summary>
    private static void ShouldBeOverAtTheHub(HubStandIn hub) =>
        (hub.Openings.Count, hub.OpenReceivers, hub.OpenCalls).ShouldBe((2, 0, 0));

    /// <summary>It has forgotten all numbers from the last one of the files on. That is no check that has passed.</summary>
    [Fact]
    public async Task ReadAsync_TheHubRefusesThePlace_EndsWithAnErrorAndNoModeChange()
    {
        HubStandIn hub = HubWith(Held(1), Held(2));

        await JoinAsync(EntriesOf("1 2 3"), hub, async reader =>
        {
            await ShouldGiveAsync(reader, ReadOrigin.Files, 1, 2, 3);
            PartitionFailure failure = await ShouldFailAsync(reader);
            failure.Hub.ShouldNotBeNull().Ending.ShouldNotBeNull().Kind.ShouldBe(HubEndingKind.PlaceRefused);
            failure.LastSequenceNumber.ShouldBe(3);
        });

        ShouldBeOverAtTheHub(hub);
    }

    /// <summary>Behind a file that can't be had, nothing goes on at the hub: events would be missing without a sign. Without an event before it, no check would notice.</summary>
    [Theory]
    [InlineData(null)]
    [InlineData(1L)]
    public async Task ReadAsync_AFileCannotBeHad_DoesNotGoOnAtTheHub(long? last)
    {
        HubStandIn hub = HubWith(Held(1), Held(2), Held(3));
        StoredEntry[] entries = last is null ? EntriesOf("2", "3") : EntriesOf("1", "2", "3");
        int bad = entries.Length - 2;
        entries[bad] = entries[bad] with { State = EntryState.Gone };

        await JoinAsync(entries, hub, async reader =>
        {
            if (last is not null)
            {
                await ShouldGiveAsync(reader, ReadOrigin.Files, 1);
            }
            PartitionFailure failure = await ShouldFailAsync(reader);
            failure.Files.ShouldNotBeNull().Kind.ShouldBe(FileFailureKind.Gone);
            (failure.Hub, failure.LastSequenceNumber).ShouldBe((null, last));
        });

        // At most the look before the first event.
        (hub.Openings.Count, hub.OpenReceivers).ShouldBe((last is null ? 0 : 1, 0));
    }

    [Fact]
    public async Task ReadAsync_TheFirstFileIsDamaged_NeverAsksTheHub()
    {
        HubStandIn hub = HubWith(Held(1), Held(2));

        await JoinAsync(EntriesOf("!Damaged"), hub, async reader =>
            await ShouldThrowAsync<CaptureFormatException>(reader)
        );

        hub.Openings.ShouldBeEmpty();
    }

    /// <summary>A read of files alone would name event 2 as a new start (ITEM-22). For a read that also uses the hub, that is open, so nothing is said.</summary>
    [Fact]
    public async Task ReadAsync_TheFilesNumbersBeginAgain_TheErrorNamesNoNewStart()
    {
        await JoinAsync(EntriesOf("5", "2@6000"), HubWith(Held(5)), async reader =>
        {
            await ShouldGiveAsync(reader, ReadOrigin.Files, 5);
            CaptureFormatException error = await ShouldThrowAsync<CaptureFormatException>(reader);
            (error.SequenceNumber, error.LastSequenceNumber, error.NewStart).ShouldBe((2, 5, null));
        });
    }

    /// <summary>A cancellation in the files ends the whole read. It must not look like the files' end.</summary>
    [Fact]
    public async Task ReadAsync_CancelledInTheFiles_DoesNotGoOnAtTheHub()
    {
        HubStandIn hub = HubWith(Held(1), Held(2));
        using CancellationTokenSource program = CancellationTokenSource.CreateLinkedTokenSource(Cancel);

        await JoinAsync(
            EntriesOf("1", "2"),
            hub,
            async reader =>
            {
                await ShouldGiveAsync(reader, ReadOrigin.Files, 1);
                await program.CancelAsync();
                await ShouldThrowAsync<OperationCanceledException>(reader);
            },
            new PartitionRead { Stop = program.Token }
        );

        hub.Openings.ShouldHaveSingleItem().Place.ShouldBe(HubPlace.Beginning);
    }

    /// <summary>The hub has nothing to say yet: it no longer holds the event, and no later one has come. The program gives up. It isn't asked again.</summary>
    [Fact]
    public async Task ReadAsync_CancelledWhileTheHubSaysNothing_IsCancelledAndCloses()
    {
        HubStandIn hub = HubWith(Held(1), Held(2));
        using CancellationTokenSource program = CancellationTokenSource.CreateLinkedTokenSource(Cancel);

        await JoinAsync(
            EntriesOf("1 2"),
            hub,
            async reader =>
            {
                await ShouldGiveAsync(reader, ReadOrigin.Files, 1, 2);
                hub.Partition().AgeOut(2);
                Task<PartitionItem> waiting = reader.ReadAsync().AsTask();
                await SignInStage.UntilAsync(() => hub.OpenCalls == 1 || waiting.IsCompleted);
                waiting.IsCompleted.ShouldBeFalse();
                await program.CancelAsync();
                await Should.ThrowAsync<OperationCanceledException>(() => SignInStage.SoonAsync(waiting));
                await ShouldThrowAsync<OperationCanceledException>(reader);
            },
            new PartitionRead { Stop = program.Token }
        );

        ShouldBeOverAtTheHub(hub);
    }

    /// <summary>A receiver whose opening failed so must not be asked again: a closed one says that it has no answer.</summary>
    [Fact]
    public async Task ReadAsync_MemoryIsLackingAtTheOpening_EndsTheReadAndAsksOnce()
    {
#pragma warning disable CA2201, MA0012 // It stands in for the runtime's.
        OutOfMemoryException lack = new();
#pragma warning restore CA2201, MA0012
        Door door = new(HubWith(Held(1))) { Before = 1, Instead = () => Task.FromException<HubOpening>(lack) };

        await JoinAsync(EntriesOf("1"), door, async reader =>
        {
            await ShouldGiveAsync(reader, ReadOrigin.Files, 1);
            (await ShouldThrowAsync<OutOfMemoryException>(reader)).ShouldBeSameAs(lack);
        });

        door.Openings.ShouldBe(2);
    }

    /// <summary>
    /// Capture was switched on late, and the hub still has older events. They come, and nothing says that the files were left: no event had come from there. All that
    /// the first delivery holds comes once, and the same receiver goes on.
    /// </summary>
    [Theory]
    [InlineData(1)]
    [InlineData(100)]
    public async Task ReadAsync_TheHubHoldsAnOlderEvent_IsLiveFromThereOn(int most)
    {
        HubStandIn hub = HubWith(Held(2), Held(3), Held(5), Held(6));
        List<long> numbers = [];

        await StoredPartition.JoinAsync(
            EntriesOf("5 6"),
            new PartitionRead(),
            hub,
            most,
            new SetClock(),
            async (found, _) =>
            {
                PartitionReader reader = found.ShouldNotBeNull();
                while (numbers.Count < 4)
                {
                    (await reader.ReadAsync()).ShouldBe(PartitionItem.Events, $"{reader.Failure}");
                    reader.Origin.ShouldBe(ReadOrigin.Live);
                    numbers.AddRange(reader.Events.Select(one => one.SequenceNumber));
                }
                (hub.OpenReceivers, HoldsTheFiles(reader)).ShouldBe((1, false));
                reader.Close();
            }
        );

        numbers.ShouldBe([2, 3, 5, 6]);
        hub.Openings.ShouldHaveSingleItem().Place.ShouldBe(HubPlace.Beginning);
        hub.OpenReceivers.ShouldBe(0);
    }

    /// <summary>
    /// The hub begins with the files' first event, or behind it. What the look has found there is dropped, and comes after the switch, once. Another offset is no other
    /// event here (decision 0098, point 6).
    /// </summary>
    [Theory]
    [InlineData("1 2", 1L)]
    [InlineData("1 2", 2L)]
    [InlineData("1#7 2", 1L)]
    public async Task ReadAsync_TheHubHoldsNoOlderEvent_BeginsInTheFiles(string sketch, long oldest)
    {
        HubStandIn hub = HubWith(Held(1), Held(2), Held(3));
        hub.Partition().AgeOut(oldest - 1);

        await JoinAsync(EntriesOf(sketch), hub, async reader =>
        {
            await ShouldGiveAsync(reader, ReadOrigin.Files, 1, 2);
            hub.OpenReceivers.ShouldBe(0);
            await ShouldSwitchAsync(reader, 2);
            await ShouldGiveAsync(reader, ReadOrigin.Live, 3);
            hub.OpenReceivers.ShouldBe(1);
            reader.Close();
        });

        ShouldBeOverAtTheHub(hub);
    }

    /// <summary>
    /// The look has seen the hub's first event, and the read begins in the files. If they go past that event without it, or have another one under its number, the read
    /// ends before: nothing of that batch comes out.
    /// </summary>
    [Theory]
    [InlineData("1 2 | 4 6", new long[] { 6 })]
    [InlineData("1 2 | 4 5@1 6", new long[] { 5, 6 })]
    [InlineData("1 2 | 4 | 6", new long[] { 6 })]
    public async Task ReadAsync_TheFilesGoPastAnEventOfTheHub_SaysSoInFrontOfTheNextOne(string sketch, long[] behind)
    {
        HubStandIn hub = HubWith(Held(5), Held(6));

        await JoinAsync(EntriesOf(sketch), hub, async reader =>
        {
            await ShouldGiveAsync(reader, ReadOrigin.Files, 1, 2);
            await ShouldGiveAsync(reader, ReadOrigin.Files, 4);
            (await reader.ReadAsync()).ShouldBe(PartitionItem.Gap, $"{reader.Failure}");
            Gap told = reader.Gap;
            await ShouldGiveAsync(reader, ReadOrigin.Files, behind);
            EventHubsEvent next = reader.Events[0];
            told.ShouldBe(
                new Gap(
                    GapReason.KnownEventMissing,
                    Position(4),
                    new EventPosition(next.SequenceNumber, next.EnqueuedTime)
                )
            );
        });

        hub.Openings.Count.ShouldBe(1);
    }

    /// <summary>The ordinary case: the hub keeps events for a shorter time than the files. The read comes to the event that the look has seen, and goes on.</summary>
    [Fact]
    public async Task ReadAsync_TheFilesHaveTheHubsFirstEvent_GoesOn()
    {
        HubStandIn hub = HubWith(Held(4), Held(5), Held(7), Held(8));

        await JoinAsync(EntriesOf("1 2 | 3 4#9 5", "6 | 7"), hub, async reader =>
        {
            await ShouldGiveAsync(reader, ReadOrigin.Files, 1, 2);
            await ShouldGiveAsync(reader, ReadOrigin.Files, 3, 4, 5);
            await ShouldGiveAsync(reader, ReadOrigin.Files, 6);
            await ShouldGiveAsync(reader, ReadOrigin.Files, 7);
            await ShouldSwitchAsync(reader, 7);
            await ShouldGiveAsync(reader, ReadOrigin.Live, 8);
        });
    }

    /// <summary>Between two files, a gap item says already that events can be missing there.</summary>
    [Fact]
    public async Task ReadAsync_AGapItemCoversTheHubsFirstEvent_GoesOn()
    {
        HubStandIn hub = HubWith(Held(3), Held(4), Held(5));

        await JoinAsync(EntriesOf("1 2", "4"), hub, async reader =>
        {
            await ShouldGiveAsync(reader, ReadOrigin.Files, 1, 2);
            (await reader.ReadAsync()).ShouldBe(PartitionItem.Gap);
            reader.Gap.ShouldBe(new Gap(GapReason.KnownEventMissing, Position(2), Position(4)));
            await ShouldGiveAsync(reader, ReadOrigin.Files, 4);
            await ShouldSwitchAsync(reader, 4);
            await ShouldGiveAsync(reader, ReadOrigin.Live, 5);
        });
    }

    /// <summary>The gap item ends before that event, so it says nothing about it.</summary>
    [Fact]
    public async Task ReadAsync_AGapItemEndsBeforeTheHubsFirstEvent_StillNoticesThatItIsMissing()
    {
        HubStandIn hub = HubWith(Held(5), Held(6));

        await JoinAsync(EntriesOf("1 2", "4 6"), hub, async reader =>
        {
            await ShouldGiveAsync(reader, ReadOrigin.Files, 1, 2);
            (await reader.ReadAsync()).ShouldBe(PartitionItem.Gap);
            await ShouldGiveAsync(reader, ReadOrigin.Files, 4);
            await ShouldTellAsync(reader, ReadOrigin.Files, last: 4, 6);
        });
    }

    /// <summary>The other way round: the read is live, and the files' first event is the one that has been seen. An event that can't be read is there all the same.</summary>
    [Theory]
    [InlineData(false, false, true)]
    [InlineData(false, true, true)]
    [InlineData(true, false, false)]
    [InlineData(true, true, false)]
    public async Task ReadAsync_TheHubGoesPastTheFilesFirstEvent_SaysSoInFrontOfTheNextOne(
        bool hasIt,
        bool isUnreadable,
        bool isMissed
    )
    {
        // Either the event itself, or the one behind it.
        long number = hasIt ? 3 : 4;
        HubStandIn hub = HubWith(Held(1), isUnreadable ? Unreadable(number) : Held(number));

        await StoredPartition.JoinAsync(
            EntriesOf("3 4"),
            new PartitionRead(),
            hub,
            most: 1,
            new SetClock(),
            async (found, _) =>
            {
                PartitionReader reader = found.ShouldNotBeNull();
                await ShouldGiveAsync(reader, ReadOrigin.Live, 1);
                if (isMissed)
                {
                    (await reader.ReadAsync()).ShouldBe(PartitionItem.Gap, $"{reader.Failure}");
                    reader.Gap.ShouldBe(new Gap(GapReason.KnownEventMissing, Position(1), Position(4)));
                }
                (await reader.ReadAsync()).ShouldBe(isUnreadable ? PartitionItem.Gap : PartitionItem.Events);
                reader.Close();
            }
        );

        (hub.Openings.Count, hub.OpenReceivers).ShouldBe((1, 0));
    }

    private static ScriptedQuestion Saying(params RangeReply[] replies)
    {
        ScriptedQuestion question = new();
        foreach (RangeReply reply in replies)
        {
            question.Answer(reply);
        }
        return question;
    }

    private static RangeReply Goes(long oldest, long newest) =>
        new(QuestionWay.Https, new RangeAnswer(new PartitionRange(oldest, newest, "100", FileSketch.Moment)));

    /// <summary>The hub still has the files' last event when the read goes live, and removes the next ones before the reader has got them.</summary>
    [Theory]
    [InlineData(2, false)]
    [InlineData(3, true)]
    public async Task ReadAsync_AJumpRightBehindTheSwitch_IsAskedAbout(long oldest, bool isLost)
    {
        ScriptedQuestion question = Saying(Goes(oldest, newest: 5));

        await JoinAsync(
            EntriesOf("1 2"),
            HubWith(Held(2), Held(5)),
            async reader =>
            {
                await ShouldGiveAsync(reader, ReadOrigin.Files, 1, 2);
                await ShouldSwitchAsync(reader, 2);
                if (isLost)
                {
                    (await reader.ReadAsync()).ShouldBe(PartitionItem.Gap);
                    reader.Gap.ShouldBe(new Gap(GapReason.LivePositionMissing, Position(2), Position(5)));
                }
                await ShouldGiveAsync(reader, ReadOrigin.Live, 5);
                reader.Close();
            },
            new PartitionRead { HubQuestion = question }
        );

        question.Asked.ShouldBe(1);
        question.Last.ShouldBe(new RangeQuestion("contoso.servicebus.windows.net", "orders", "$Default", "0"));
    }

    /// <summary>The hub has so long to answer as the read waits for it elsewhere.</summary>
    [Fact]
    public async Task ReadAsync_NoAnswerAtAJump_ReportsItAfterTheAnswerTime()
    {
        SetClock clock = new();
        ScriptedQuestion question = Saying();

        await JoinAsync(
            EntriesOf("1 2"),
            HubWith(Held(2), Held(5)),
            async reader =>
            {
                await ShouldGiveAsync(reader, ReadOrigin.Files, 1, 2);
                await ShouldSwitchAsync(reader, 2);
                Task<PartitionItem> reading = reader.ReadAsync().AsTask();
                await SignInStage.UntilAsync(() => question.Asked == 1);
                clock.Advance(StoredPartition.AnswerTime - TimeSpan.FromTicks(1));
                question.Stop.IsCancellationRequested.ShouldBeFalse();
                clock.Advance(TimeSpan.FromTicks(1));

                (await SignInStage.SoonAsync(reading)).ShouldBe(PartitionItem.Gap);
                reader.Gap.ShouldBe(new Gap(GapReason.LiveContinuityUnproven, Position(2), Position(5)));
                await ShouldGiveAsync(reader, ReadOrigin.Live, 5);
                reader.Close();
            },
            new PartitionRead { HubQuestion = question },
            clock
        );
    }

    /// <summary>
    /// The files begin with event 3, and the live read goes past it. That ends the read, so the hub isn't asked: neither a gap item nor what comes of a question may stand
    /// before that error. If the hub has event 3 itself, the jump to it is one like any other.
    /// </summary>
    [Theory]
    [InlineData(4, 0, true)]
    [InlineData(3, 5, true)]
    [InlineData(3, 0, false)]
    public async Task ReadAsync_AJumpPastAnEventOfTheFiles_IsNotAskedAbout(long number, long later, bool isMissed)
    {
        RequestEnd token = new(
            RequestEndReason.StrategyThrew,
            TimeSpan.Zero,
            Tries: 1,
            LastFailure: null,
            new InvalidOperationException("the program's mistake")
        );
        ScriptedQuestion question = Saying(
            isMissed ? new RangeReply(QuestionWay.Https, QuestionFailure.NoToken) { Token = token } : Goes(1, newest: 4)
        );

        await JoinAsync(
            EntriesOf("3 4"),
            HubWith(Held(1), Held(number, later)),
            async reader =>
            {
                await ShouldGiveAsync(reader, ReadOrigin.Live, 1);
                if (isMissed)
                {
                    (await reader.ReadAsync()).ShouldBe(PartitionItem.Gap, $"{reader.Failure}");
                    reader.Gap.ShouldBe(new Gap(GapReason.KnownEventMissing, Position(1), Position(number, later)));
                    await ShouldGiveAsync(reader, ReadOrigin.Live, number);
                    return;
                }
                await ShouldGiveAsync(reader, ReadOrigin.Live, 3);
                reader.Close();
            },
            new PartitionRead { HubQuestion = question }
        );

        question.Asked.ShouldBe(isMissed ? 0 : 1);
    }

    /// <summary>One message can't be read, and says which event it is. It counts by its number: an older one begins the stream with its gap item.</summary>
    [Theory]
    [InlineData(4, true)]
    [InlineData(5, false)]
    public async Task ReadAsync_TheHubsFirstEventIsUnreadable_CountsByItsNumber(long number, bool isLive)
    {
        HubStandIn hub = HubWith(isLive ? [Unreadable(number), Held(5), Held(6)] : [Unreadable(number), Held(6)]);

        await JoinAsync(EntriesOf("5 6"), hub, async reader =>
        {
            if (!isLive)
            {
                await ShouldGiveAsync(reader, ReadOrigin.Files, 5, 6);
                return;
            }
            (await reader.ReadAsync()).ShouldBe(PartitionItem.Gap);
            EventPosition position = new(number, FileSketch.Moment.AddSeconds(number));
            reader.Gap.ShouldBe(new Gap(GapReason.EventUnreadable, null, null, UnreadableEvent: position));
            await ShouldGiveAsync(reader, ReadOrigin.Live, 5, 6);
        });
    }

    /// <summary>It has the annotations twice.</summary>
    internal static HeldEvent Unreadable(long number, long later = 0)
    {
        HeldEvent sound = Held(number, later);
        return sound with { Message = (byte[])[.. AnnotationsOf(number, later, sound.Offset), .. sound.Message.Span] };
    }

    /// <summary>Two events under one number, and nothing says which one is right. Neither comes.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReadAsync_BothBeginWithAnotherEventUnderOneNumber_GivesTheGapItemAndEndsWithAnError(
        bool isUnreadable
    )
    {
        HubStandIn hub = HubWith(isUnreadable ? Unreadable(5, later: 1) : Held(5, later: 1), Held(6));

        await JoinAsync(EntriesOf("5 6"), hub, async reader =>
        {
            (await reader.ReadAsync()).ShouldBe(PartitionItem.Gap);
            reader.Gap.ShouldBe(new Gap(GapReason.PositionMismatch, null, null));
            PartitionFailure failure = await ShouldFailAsync(reader);
            failure.ShouldBe(
                new PartitionFailure
                {
                    Beginnings = new BeginningsDiffer(InTheFiles(5), Position(5, later: 1), FileSketch.OffsetOf("5")),
                }
            );
        });

        (hub.Openings.Count, hub.OpenReceivers).ShouldBe((1, 0));
    }

    private static Reference InTheFiles(long number) => new(Position(number), FileSketch.OffsetOf($"{number}"));

    private static EventPosition Position(long number, long later = 0) =>
        new(number, FileSketch.Moment.AddSeconds(number).AddMilliseconds(later));

    /// <summary>
    /// A lower number and a much later time: the hub seems to have been made again under the same name, and its numbers have begun anew. Live from there on, all of the
    /// files would be passed over. Ten seconds are what decision 0097 allows for a clock that went back.
    /// </summary>
    [Theory]
    [InlineData(9_999, true)]
    [InlineData(10_000, true)]
    [InlineData(10_001, false)]
    public async Task ReadAsync_TheHubsOlderNumberHasALaterTime_EndsWithAnErrorFromTenSecondsOn(long later, bool isLive)
    {
        // Event 1 comes four seconds before event 5, but for what is added.
        HubStandIn hub = HubWith(Held(1, later: 4_000 + later));

        await JoinAsync(EntriesOf("5 6"), hub, async reader =>
        {
            if (isLive)
            {
                await ShouldGiveAsync(reader, ReadOrigin.Live, 1);
                reader.Close();
                return;
            }
            (await reader.ReadAsync()).ShouldBe(PartitionItem.Gap);
            reader.Gap.ShouldBe(new Gap(GapReason.PositionMismatch, null, null));
            PartitionFailure failure = await ShouldFailAsync(reader);
            failure.ShouldBe(
                new PartitionFailure
                {
                    Beginnings = new BeginningsDiffer(
                        InTheFiles(5),
                        Position(1, later: 4_000 + later),
                        FileSketch.OffsetOf("1")
                    ),
                }
            );
        });

        (hub.Openings.Count, hub.OpenReceivers).ShouldBe((1, 0));
    }

    /// <summary>
    /// The error has the offsets for a program that asks for them. Its text can end up in a log, and an offset can be any text. The times are whole: two events under one number can be a millisecond apart.
    /// </summary>
    [Fact]
    public void ToString_ErrorOfTwoBeginnings_HasNoOffset()
    {
        BeginningsDiffer both = new(new Reference(Position(5), "a secret"), Position(5, later: 1), "another secret");

        string said = $"{new PartitionFailure { Beginnings = both }}";

        said.ShouldContain(
            "5 of 2026-01-01T00:00:05.0000000+00:00 in the files and 5 of 2026-01-01T00:00:05.0010000+00:00 in the hub don't fit together"
        );
        said.ShouldNotContain("secret");
    }

    /// <summary>The hub has removed all its events, or is slow. That never counts as "nothing older", and the error is one of its own.</summary>
    [Fact]
    public async Task ReadAsync_TheHubGivesNoEventInTime_EndsWithAnErrorOfItsOwn()
    {
        HubStandIn hub = HubWith(Held(1), Held(2));
        hub.Partition().AgeOut(2);
        SetClock clock = new();

        await JoinAsync(
            EntriesOf("1 2"),
            hub,
            async reader =>
            {
                Task<PartitionItem> waiting = reader.ReadAsync().AsTask();
                await SignInStage.UntilAsync(() => hub.OpenCalls == 1 || waiting.IsCompleted);
                clock.Advance(StoredPartition.AnswerTime - TimeSpan.FromTicks(1));
                waiting.IsCompleted.ShouldBeFalse();
                clock.Advance(TimeSpan.FromTicks(1));
                (await SignInStage.SoonAsync(waiting)).ShouldBe(PartitionItem.Failed);
                (await ShouldFailAsync(reader)).ShouldBe(new PartitionFailure { IsHubSilent = true });
            },
            clock: clock
        );

        (hub.Openings.Count, hub.OpenReceivers, clock.Waiting).ShouldBe((1, 0, 0));
    }

    /// <summary>The program gives up during the look. That is its own word, and no silence of the hub. The next call doesn't begin in the files.</summary>
    [Fact]
    public async Task ReadAsync_CancelledDuringTheLook_IsCancelledForGood()
    {
        HubStandIn hub = HubWith(Held(1), Held(2));
        hub.Partition().AgeOut(2);
        using CancellationTokenSource program = CancellationTokenSource.CreateLinkedTokenSource(Cancel);

        await JoinAsync(
            EntriesOf("1 2"),
            hub,
            async reader =>
            {
                Task<PartitionItem> waiting = reader.ReadAsync().AsTask();
                await SignInStage.UntilAsync(() => hub.OpenCalls == 1 || waiting.IsCompleted);
                await program.CancelAsync();
                await Should.ThrowAsync<OperationCanceledException>(() => SignInStage.SoonAsync(waiting));
                await ShouldThrowAsync<OperationCanceledException>(reader);
                reader.Failure.ShouldBeNull();
            },
            new PartitionRead { Stop = program.Token }
        );

        (hub.Openings.Count, hub.OpenReceivers).ShouldBe((1, 0));
    }

    /// <summary>The hub can't be asked. That says nothing about older events, so no event of the files comes.</summary>
    [Fact]
    public async Task ReadAsync_TheLookFails_EndsWithTheHubsError()
    {
        HubEnding refused = new(HubEndingKind.RightRefused, HubStep.OpeningLink);
        Door door = new(new HubStandIn()) { Instead = () => Task.FromResult(new HubOpening(refused)) };

        await JoinAsync(EntriesOf("1 2"), door, async reader =>
        {
            PartitionFailure failure = await ShouldFailAsync(reader);
            failure.Hub.ShouldNotBeNull().Ending.ShouldBe(refused);
            (failure.IsHubSilent, failure.LastSequenceNumber).ShouldBe((false, null));
        });

        door.Openings.ShouldBe(1);
    }

    [Fact]
    public async Task ReadAsync_MemoryIsLackingInTheLook_EndsTheRead()
    {
#pragma warning disable CA2201, MA0012 // It stands in for the runtime's.
        OutOfMemoryException lack = new();
#pragma warning restore CA2201, MA0012
        Door door = new(new HubStandIn()) { Instead = () => Task.FromException<HubOpening>(lack) };

        await JoinAsync(EntriesOf("1 2"), door, async reader =>
            (await ShouldThrowAsync<OutOfMemoryException>(reader)).ShouldBeSameAs(lack)
        );

        door.Openings.ShouldBe(1);
    }

    /// <summary>The live read ends. The error says the last event that the program has had, also if that came from a file.</summary>
    [Theory]
    [InlineData(false, 2L)]
    [InlineData(true, 3L)]
    public async Task ReadAsync_TheReceiverEnds_SaysWhichEventWasTheLast(bool hasLiveEvent, long last)
    {
        HubStandIn hub = HubWith(hasLiveEvent ? [Held(2), Held(3)] : [Held(2)]);

        await JoinAsync(EntriesOf("1 2"), hub, async reader =>
        {
            await ShouldGiveAsync(reader, ReadOrigin.Files, 1, 2);
            await ShouldSwitchAsync(reader, 2);
            if (hasLiveEvent)
            {
                await ShouldGiveAsync(reader, ReadOrigin.Live, 3);
            }
            hub.Partition().EndReceivers(HubEndingKind.AnotherReader);
            PartitionFailure failure = await ShouldFailAsync(reader);
            failure.Hub.ShouldNotBeNull().Ending.ShouldNotBeNull().Kind.ShouldBe(HubEndingKind.AnotherReader);
            (failure.Files, failure.LastSequenceNumber).ShouldBe((null, last));
        });

        ShouldBeOverAtTheHub(hub);
    }

    /// <summary>The hub always has something ready. A read that the program has cancelled ends all the same.</summary>
    [Fact]
    public async Task ReadAsync_CancelledWhileLiveEventsAreReady_IsCancelled()
    {
        HubStandIn hub = HubWith(Held(1), Held(2), Held(3), Held(4));
        using CancellationTokenSource program = CancellationTokenSource.CreateLinkedTokenSource(Cancel);

        await StoredPartition.JoinAsync(
            EntriesOf("1"),
            new PartitionRead { Stop = program.Token },
            hub,
            most: 1,
            new SetClock(),
            async (found, _) =>
            {
                PartitionReader reader = found.ShouldNotBeNull();
                await ShouldGiveAsync(reader, ReadOrigin.Files, 1);
                await ShouldSwitchAsync(reader, 1);
                await ShouldGiveAsync(reader, ReadOrigin.Live, 2);
                await program.CancelAsync();
                await ShouldThrowAsync<OperationCanceledException>(reader);
            }
        );

        ShouldBeOverAtTheHub(hub);
    }

    /// <summary>Only the offset differs, and the hub has the next event ready. The gap item comes behind the mode change, and names no later event (decision 0169).</summary>
    [Fact]
    public async Task ReadAsync_OnlyTheOffsetDiffers_TheGapItemNamesNoNextEvent()
    {
        HubStandIn hub = HubWith(Held(1), Held(2), Held(3));

        await JoinAsync(EntriesOf("1 2#7"), hub, async reader =>
        {
            await ShouldGiveAsync(reader, ReadOrigin.Files, 1, 2);
            await ShouldSwitchAsync(reader, 2);
            (await reader.ReadAsync()).ShouldBe(PartitionItem.Gap);
            reader.Gap.ShouldBe(new Gap(GapReason.PositionUnproven, Position(2), NextFound: null));
            await ShouldGiveAsync(reader, ReadOrigin.Live, 3);
        });
    }

    /// <summary>The reader of the files has the bytes of one of them. The list can be long.</summary>
    private static bool HoldsTheFiles(PartitionReader reader) => Holds(reader, "_files") || Holds(reader, "_list");

    private static bool Holds(PartitionReader reader, string field) =>
        typeof(PartitionReader)
            .GetField(field, BindingFlags.Instance | BindingFlags.NonPublic)
            .ShouldNotBeNull()
            .GetValue(reader)
            is not null;

    /// <summary>A receiver that gives these messages, and then lacks memory.</summary>
    private sealed class LacksMemoryBehind(OutOfMemoryException lack, params HeldEvent[] events) : IHubReceiver
    {
        private bool _hasGiven;

        public bool IsClosed { get; private set; }

        public long Connection => 1;

        public async ValueTask<HubDelivery> ReceiveAsync(CancellationToken stop)
        {
            await Task.Yield();
            if (_hasGiven)
            {
#pragma warning disable MA0012 // It stands in for the runtime's.
                throw lack;
#pragma warning restore MA0012
            }
            _hasGiven = true;
            return new HubDelivery([.. events.Select(one => one.Message)]);
        }

        public void Close() => IsClosed = true;
    }

    /// <summary>
    /// After an exception, the hub's reader answers a further call with its end. A live read has no end of its own. So nobody asks it again, and the program gets the
    /// same exception.
    /// </summary>
    [Fact]
    public async Task ReadAsync_MemoryIsLackingInTheLiveRead_IsNeverTakenForTheEnd()
    {
#pragma warning disable CA2201, MA0012 // It stands in for the runtime's.
        OutOfMemoryException lack = new();
#pragma warning restore CA2201, MA0012
        LacksMemoryBehind receiver = new(lack, Held(1));
        Door door = new(HubWith(Held(1))) { Before = 1, Instead = () => Task.FromResult(new HubOpening(receiver)) };

        await JoinAsync(EntriesOf("1"), door, async reader =>
        {
            await ShouldGiveAsync(reader, ReadOrigin.Files, 1);
            await ShouldSwitchAsync(reader, 1);
            (await ShouldThrowAsync<OutOfMemoryException>(reader)).ShouldBeSameAs(lack);
            (receiver.IsClosed, reader.Failure).ShouldBe((true, null));
        });

        door.Openings.ShouldBe(2);
    }

    /// <summary>An event comes to the hub while it is asked, and then the question fails at once.</summary>
    private sealed class EventThenFailure(HubStandIn hub, HeldEvent comes, RangeReply reply) : IHubQuestion
    {
        public bool IsAsked { get; private set; }

        public Task<RangeReply> AskAsync(RangeQuestion question, CancellationToken stop)
        {
            IsAsked = true;
            hub.Partition().Arrive(comes);
            return Task.FromResult(reply);
        }
    }

    /// <summary>
    /// The question in a silence has failed, event 4 has come beside it, and the reader fails as 4 is to come out. The program hears of the question. It hasn't had 4, so the error doesn't name that one as the last, and
    /// a program that goes on behind the last one doesn't pass over it.
    /// </summary>
    [Fact]
    public async Task ReadAsync_TheEventDoesNotComeOut_IsNotNamedAsTheLastOne()
    {
        HubStandIn hub = HubWith(Held(1), Held(2), Held(3));
        RangeReply reply = SilenceTests.EndsTheRead("the strategy throws");
        EventThenFailure question = new(hub, Held(4), reply);
        SetClock clock = new();

        await StoredPartition.JoinAsync(
            EntriesOf("1 2"),
            new PartitionRead { HubQuestion = question },
            hub,
            most: 100,
            clock,
            async (found, _) =>
            {
                PartitionReader reader = found.ShouldNotBeNull();
                await ShouldGiveAsync(reader, ReadOrigin.Files, 1, 2);
                await ShouldSwitchAsync(reader, 2);
                await ShouldGiveAsync(reader, ReadOrigin.Live, 3);
                FirstFailureTests.FailsBehindTheNextEvents(reader);
                Task<PartitionItem> waiting = reader.ReadAsync().AsTask();
                for (int steps = 0; !question.IsAsked; steps++)
                {
                    steps.ShouldBeLessThan(20, "the hub is never asked");
                    TimeSpan? next = null;
                    await SignInStage.UntilAsync(() => question.IsAsked || (next = clock.Next) is not null);
                    if (!question.IsAsked)
                    {
                        clock.Advance(next.GetValueOrDefault());
                    }
                }

                (await SignInStage.SoonAsync(waiting)).ShouldBe(PartitionItem.Failed);
                PartitionFailure failure = await ShouldFailAsync(reader);
                (failure.Hub?.Tries, failure.Hub?.LastSequenceNumber, failure.LastSequenceNumber).ShouldBe(
                    (reply.Token, 3, 3)
                );
            }
        );
    }

    /// <summary>
    /// The hub gives 3, 4, and then a number that doesn't rise, and the reader fails as 3 and 4 are to come out. The number can show another history, so the program hears of that, and of 2 as the last event that it has had.
    /// </summary>
    [Fact]
    public async Task ReadAsync_TheEventsInFrontOfASignDoNotComeOut_EndsWithTheSign()
    {
        // The stand-in counts its events itself. What the reader sees is the number in the message.
        HubStandIn hub = HubWith(Held(1), Held(2), Held(3), Held(4), Held(4) with { Number = 5 });

        await StoredPartition.JoinAsync(
            EntriesOf("1 2"),
            new PartitionRead { HubQuestion = new NothingGone() },
            hub,
            most: 100,
            new SetClock(),
            async (found, _) =>
            {
                PartitionReader reader = found.ShouldNotBeNull();
                await ShouldGiveAsync(reader, ReadOrigin.Files, 1, 2);
                await ShouldSwitchAsync(reader, 2);
                FirstFailureTests.FailsBehindTheNextEvents(reader);

                PartitionFailure failure = await ShouldFailAsync(reader);
                (failure.Hub?.Error?.Fault, failure.Hub?.LastSequenceNumber, failure.LastSequenceNumber).ShouldBe(
                    (LiveFault.SequenceNumberNotRising, 2, 2)
                );
            }
        );
    }

    /// <summary>The program wants no more: in the files, and at the hub.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Close_InTheMiddle_LeavesNothingOpenAndGivesTheEnd(bool isLive)
    {
        HubStandIn hub = HubWith(Held(2), Held(3));

        await JoinAsync(EntriesOf("1 2"), hub, async reader =>
        {
            await ShouldGiveAsync(reader, ReadOrigin.Files, 1, 2);
            if (isLive)
            {
                await ShouldSwitchAsync(reader, 2);
                hub.OpenReceivers.ShouldBe(1);
            }
            HoldsTheFiles(reader).ShouldBe(!isLive);
            reader.Close();
            reader.Close();
            (await reader.ReadAsync()).ShouldBe(PartitionItem.End);
            (hub.OpenReceivers, HoldsTheFiles(reader)).ShouldBe((0, false));
        });

        hub.Openings.Count.ShouldBe(isLive ? 2 : 1);
    }

    /// <summary>Without a list there is no reader, and so no way to the hub.</summary>
    [Fact]
    public async Task OpenAsync_TheListingFails_SaysWhyAndAsksNoHub()
    {
        HubStandIn hub = HubWith(Held(1));

        await StoredPartition.JoinAsync(
            EntriesOf("1"),
            new PartitionRead
            {
                Answer = (_, request) =>
                    request.Query("comp") is "list" ? StoredPartition.Refusal(403, "AuthorizationFailure") : null,
            },
            hub,
            most: 100,
            new SetClock(),
            (reader, failure) =>
            {
                reader.ShouldBeNull();
                failure.ShouldNotBeNull().Kind.ShouldBe(ListingFailureKind.NoPage);
                return Task.CompletedTask;
            }
        );

        hub.Openings.ShouldBeEmpty();
    }
}
