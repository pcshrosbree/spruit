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
using static Spruit.EventHubs.Tests.Reading.PartitionReaderTests;

#pragma warning disable VSTHRD003 // One test starts the read, moves the clock, and waits for the read only then.

namespace Spruit.EventHubs.Tests.Reading;

/// <summary>A live read whose last event the hub has removed. It looks for that one in the files, and goes back to them or stays live (ITEM-12, ITEM-18, "A lost place").</summary>
public sealed class BackToFilesTests
{
    /// <summary>So finely a test moves the clock.</summary>
    private static readonly TimeSpan s_step = TimeSpan.FromSeconds(0.25);

    /// <summary>A read that has given 1 and 2 from the files and 3 from the hub.</summary>
    internal sealed class Stage
    {
        /// <summary>What the listing has. A test changes it only while the reader asks for nothing.</summary>
        public List<StoredEntry> Files { get; } = [.. EntriesOf("1 2")];

        public HubStandIn Hub { get; init; } = HubWith(Held(1), Held(2), Held(3));

        /// <summary>The hub opens a receiver only behind this.</summary>
        public Func<Task>? BeforeOpening { get; set; }

        /// <summary>From now on, the receivers open at this hub. Null for <see cref="Hub"/>.</summary>
        public HubStandIn? Then { get; set; }

        public SetClock Clock { get; } = new();

        public Start Start { get; init; } = new Start.Earliest();

        /// <summary>How long the read waits at the end of the files. Null for the times that all these tests have.</summary>
        public WaitTimes? Times { get; init; }

        /// <summary>So often the files have been listed.</summary>
        public int Listings { get; private set; }

        /// <summary>Comes in place of a listing. Null for the listing itself.</summary>
        public ServerAnswer? InsteadOfList { get; set; }

        /// <summary>The server's answer to the next request for bytes of a file. The one after that is answered as ever.</summary>
        public ServerAnswer? InsteadOfPart { get; set; }

        /// <summary>Comes before each answer about the files, with the request.</summary>
        public Func<ServerRequest, Task>? Before { get; set; }

        /// <summary>The program's, for the hub.</summary>
        public NotedStrategy Strategy { get; } = new();

        /// <summary>The program's, for the files. Null for one try each.</summary>
        public IRetryStrategy? OfFiles { get; init; }

        public CancellationToken? Stop { get; init; }

        /// <summary>Takes the place of the hub's own answers, if a test holds the reply back.</summary>
        public SilenceTests.HeldQuestion? Question { get; init; }

        /// <summary>Puts a layer around the requests for the files' parts.</summary>
        public Func<StorageWork<int>, IRequestWork<StorageAnswer<int>>>? Around { get; init; }

        private sealed class Door(Stage stage) : IHubConnector
        {
            public async Task<HubOpening> OpenAsync(ReceiverRequest request, CancellationToken stop)
            {
                if (stage.BeforeOpening is { } wait)
                {
                    await wait();
                }
                return await (stage.Then ?? stage.Hub).OpenAsync(request, stop);
            }
        }

        /// <summary>One more file is there, behind the others. In the archive tier or gone, it can't be opened, and its bytes don't say so.</summary>
        public void Comes(string sketch)
        {
            FileSketch file = FileSketch.Of(sketch);
            EntryState state = file.Failure switch
            {
                FailureKind.InArchiveTier => EntryState.Archived,
                FailureKind.ChangedOrGone => EntryState.Gone,
                _ => EntryState.Sound,
            };
            Files.Add(
                new StoredEntry(StoredPartition.NameAt(Files.Count), file.InAList(Files.Count).Bytes.ToArray(), state)
            );
        }

        /// <summary>The link breaks. Meanwhile these events come, and all up to this number go.</summary>
        public void Loses(long gone, params HeldEvent[] come) =>
            (Then ?? Hub).BreakAnd(() => (Then ?? Hub).Partition().ArriveAndAgeOut(gone, come));

        public async Task PlayAsync(Func<PartitionReader, Task> play)
        {
            PartitionRead how = new()
            {
                Start = Start,
                Wait = Times,
                HubStrategy = Strategy,
                Strategy = OfFiles,
                Stop = Stop,
                Around = Around,
                HubQuestion = Question ?? (IHubQuestion)Hub,
                Answer = (_, request) =>
                {
                    if (request.Query("comp") is "list" && request.Query("marker") is null)
                    {
                        Listings++;
                        if (InsteadOfList is { } other)
                        {
                            return other;
                        }
                    }
#pragma warning disable VSTHRD002 // The server's own thread waits here, as storage would let its client wait.
                    Before?.Invoke(request).GetAwaiter().GetResult();
#pragma warning restore VSTHRD002
                    if (request.Query("comp") is "list" || InsteadOfPart is not { } refusal)
                    {
                        return null;
                    }
                    InsteadOfPart = null;
                    return refusal;
                },
            };
            await StoredPartition.JoinAsync(Files, how, new Door(this), most: 100, Clock, async (opened, _) =>
            {
                PartitionReader reader = opened.ShouldNotBeNull();
                await play(reader);
                reader.Close();
            });
            Hub.OpenReceivers.ShouldBe(0);
        }

        /// <summary>
        /// While the read waits at the silent hub, these events come and go. After the silence, the hub names the last one as its newest event. It has none of them any more, so a new receiver brings nothing either.
        /// </summary>
        /// <param name="asked">What the read was asked for. It has come when this is over.</param>
        public async Task LosesAllAsync(Task asked, long newest, params HeldEvent[] come)
        {
            await SignInStage.UntilAsync(() => Hub.OpenCalls == 1 && Clock.Next is not null);
            Hub.Partition().ArriveAndAgeOut(newest, come);
            for (int steps = 0; ; steps++)
            {
                steps.ShouldBeLessThan(20, "the read never hears of it");
                // Each timer is looked at once: it can go just after that. Then the time goes by all the same.
                TimeSpan? next = null;
                await SignInStage.UntilAsync(() =>
                    asked.IsCompleted || (Hub.OpenCalls == 1 && (next = Clock.Next) is not null)
                );
                if (asked.IsCompleted)
                {
                    return;
                }
                Clock.Advance(next.GetValueOrDefault());
            }
        }

        /// <summary>The look has begun, and its time runs from this moment.</summary>
        public bool WaitsForStorage =>
            Clock.WaitsFor(TimeSpan.FromTicks(Clock.GetTimestamp()) + StoredPartition.AnswerTime);

        /// <summary>Lets time go by at the end of the files, until the read has its next item.</summary>
        /// <returns>How much.</returns>
        public async Task<TimeSpan> WaitForAsync(Task asked)
        {
            for (TimeSpan waited = TimeSpan.Zero; ; waited += s_step)
            {
                waited.ShouldBeLessThan(StoredPartition.Wait.Silence * 2);
                await SignInStage.UntilAsync(() => SwitchCaseTests.WaitsInTheFiles(Clock) || asked.IsCompleted);
                if (asked.IsCompleted)
                {
                    return waited;
                }
                Clock.Advance(s_step);
            }
        }

        /// <summary>The read is live, and 3 was its last event.</summary>
        public Task FromThreeOnAsync(Func<PartitionReader, Task> play) =>
            PlayAsync(async reader =>
            {
                await ShouldGiveAsync(reader, ReadOrigin.Files, 1, 2);
                await ShouldSwitchAsync(reader, 2);
                await ShouldGiveAsync(reader, ReadOrigin.Live, 3);
                await play(reader);
            });
    }

    /// <summary>
    /// The files hold the last event, 3, and go on with 6. The hub goes on with 5. By its number, that one comes first, and the read stays live. But if it is more than ten seconds later than the files' 6, the hub can have
    /// been made again. Then the read goes on in the files, and a gap item tells of the 5.
    /// </summary>
    [Theory]
    [InlineData(11_000, false)]
    [InlineData(11_001, true)]
    public async Task ReadAsync_TheFilesHoldTheLastEventAndTheHubsNextOneIsMuchLater_GoesOnInTheFiles(
        long later,
        bool goesBack
    )
    {
        Stage stage = new();
        await stage.FromThreeOnAsync(async reader =>
        {
            stage.Comes("3 6");
            stage.Loses(gone: 4, Held(4), Held(5, later));

            if (goesBack)
            {
                await ShouldGoBackAsync(reader, 3);
                await ShouldTellAsync(reader, ReadOrigin.Files, last: 3, 6);
                return;
            }
            (await reader.ReadAsync()).ShouldBe(PartitionItem.Gap, $"{reader.Failure}");
            reader.Gap.ShouldBe(
                new Gap(
                    GapReason.LivePositionMissing,
                    Position(3),
                    new EventPosition(5, FileSketch.Moment.AddMilliseconds(5_000 + later))
                )
            );
            await ShouldGiveAsync(reader, ReadOrigin.Live, 5);
        });
    }

    /// <summary>The same, and the time or the offset of the hub's 5 can't be used. So the hub can't carry the read on, and the files can. The 5 is known by its number. If the files have it, nothing is missing.</summary>
    [Theory]
    [InlineData(UnusableFirstEventTests.Lack.Time, "3 6", true)]
    [InlineData(UnusableFirstEventTests.Lack.Offset, "3 6", true)]
    [InlineData(UnusableFirstEventTests.Lack.Time, "3 5", false)]
    [InlineData(UnusableFirstEventTests.Lack.Offset, "3 5", false)]
    public async Task ReadAsync_TheFilesHoldTheLastEventAndTheHubsNextOneCannotBeUsed_GoesOnInTheFiles(
        UnusableFirstEventTests.Lack lack,
        string sketch,
        bool isMissed
    )
    {
        Stage stage = new();
        await stage.FromThreeOnAsync(async reader =>
        {
            stage.Comes(sketch);
            stage.Loses(gone: 4, Held(4), UnusableFirstEventTests.Lacking(lack, 5));

            await ShouldGoBackAsync(reader, 3);
            if (isMissed)
            {
                await ShouldTellAsync(reader, ReadOrigin.Files, last: 3, 6);
                return;
            }
            await ShouldGiveAsync(reader, ReadOrigin.Files, 5);
        });
    }

    /// <summary>
    /// The read has given a live event. The files hold it, and the next file begins behind a hole, with an event whose time or offset can't be used. So the files can't carry the read on, and it stays live. The hub's gap
    /// item covers that event if it lies in front of the hub's next one. Otherwise the read has to come to it.
    /// </summary>
    [Theory]
    [InlineData("6-t", false)]
    [InlineData("6-o", false)]
    [InlineData("9-t", true)]
    [InlineData("9-o", true)]
    public async Task ReadAsync_TheNextFileBeginsWithAnEventThatCannotBeUsed_StaysLive(string next, bool isMissed)
    {
        Stage stage = new();
        await stage.FromThreeOnAsync(async reader =>
        {
            stage.Comes("3");
            stage.Comes(next);
            stage.Loses(gone: 7, Held(4), Held(7), Held(8), Held(10));

            await ShouldSayAsync(reader, GapReason.LivePositionMissing, last: 3, next: 8);
            if (isMissed)
            {
                await ShouldGiveAsync(reader, ReadOrigin.Live, 8);
                await ShouldTellAsync(reader, ReadOrigin.Live, last: 8, 10);
                return;
            }
            await ShouldGiveAsync(reader, ReadOrigin.Live, 8);
            await ShouldGiveAsync(reader, ReadOrigin.Live, 10);
        });
    }

    /// <summary>The same, and the files hold nothing behind the last event, or a sound one in front of the hub's. Then the read goes back to them.</summary>
    [Theory]
    [InlineData(null)]
    [InlineData("6")]
    public async Task ReadAsync_TheFilesHoldTheLastEventAndCanCarryTheReadOn_GoesBack(string? next)
    {
        Stage stage = new();
        await stage.FromThreeOnAsync(async reader =>
        {
            stage.Comes("3");
            if (next is not null)
            {
                stage.Comes(next);
            }
            stage.Loses(gone: 7, Held(4), Held(7), Held(8), Held(10));

            await ShouldGoBackAsync(reader, 3);
            if (next is not null)
            {
                await ShouldSayAsync(reader, GapReason.FilesContinuityUnproven, last: 3, next: 6);
                await ShouldGiveAsync(reader, ReadOrigin.Files, 6);
            }
        });
    }

    /// <summary>The same, but the hub's event has no number that can be used. Nobody could remember that one, and the files could go past it without a sign. So nobody looks there, and it ends the read.</summary>
    [Fact]
    public async Task ReadAsync_TheHubsNextEventHasNoNumber_EndsWithoutALook()
    {
        byte[] annotations = AmqpBytes.Section(
            0x72,
            AmqpBytes.LongMap([AmqpBytes.Symbol("x-opt-offset"), AmqpBytes.Text("5")])
        );
        HeldEvent without = Held(5) with
        {
            Message = (byte[])[.. annotations, .. AmqpBytes.Section(0x75, AmqpBytes.Binary(1, 2, 3))],
        };
        Stage stage = new();
        await stage.FromThreeOnAsync(async reader =>
        {
            int listings = stage.Listings;
            stage.Comes("3 6");
            stage.Loses(gone: 4, Held(4), without);

            (await ShouldFailAsync(reader)).Hub?.Error?.Fault.ShouldBe(LiveFault.SequenceNumberUnusable);
            stage.Listings.ShouldBe(listings);
        });
    }

    internal static EventPosition Position(long number) => new(number, FileSketch.Moment.AddSeconds(number));

    internal static async Task ShouldGoBackAsync(PartitionReader reader, long reference)
    {
        (await reader.ReadAsync()).ShouldBe(PartitionItem.ModeChange, $"{reader.Failure}");
        reader.ModeChange.ShouldBe(
            new ModeChange(ReadOrigin.Live, ReadOrigin.Files, ModeChangeReason.LivePositionExpired, reference)
        );
    }

    internal static async Task ShouldSayAsync(PartitionReader reader, GapReason reason, long last, long? next)
    {
        (await reader.ReadAsync()).ShouldBe(PartitionItem.Gap, $"{reader.Failure}");
        reader.Gap.ShouldBe(new Gap(reason, Position(last), next is { } number ? Position(number) : null));
    }

    /// <summary>The files hold what the hub has removed, so no gap item comes. At their end, the read goes to the hub once more.</summary>
    [Fact]
    public async Task ReadAsync_TheFilesHoldTheLastEvent_GoesOnThereAndComesBack()
    {
        Stage stage = new();
        await stage.FromThreeOnAsync(async reader =>
        {
            stage.Comes("3 4 5 6");
            stage.Loses(gone: 5, Held(4), Held(5), Held(6), Held(7));

            await ShouldGoBackAsync(reader, 3);
            stage.Hub.OpenReceivers.ShouldBe(0);
            await ShouldGiveAsync(reader, ReadOrigin.Files, 4, 5, 6);
            await ShouldSwitchAsync(reader, 6);
            await ShouldGiveAsync(reader, ReadOrigin.Live, 7);
        });
    }

    /// <summary>The hub has shown 6, and the files go past it. If the read didn't remember 6, that event would be gone without a sign.</summary>
    [Theory]
    [InlineData("3 4 7")]
    [InlineData("4 7")]
    public async Task ReadAsync_TheFilesGoPastTheHubsNextEvent_SaysSoAndGoesOn(string sketch)
    {
        Stage stage = new();
        await stage.FromThreeOnAsync(async reader =>
        {
            stage.Comes(sketch);
            stage.Loses(gone: 5, Held(4), Held(5), Held(6), Held(7));

            await ShouldGoBackAsync(reader, 3);
            if (sketch[0] == '4')
            {
                await ShouldSayAsync(reader, GapReason.FilesPositionMissing, last: 3, next: 4);
            }
            await ShouldGiveAsync(reader, ReadOrigin.Files, 4);
            await ShouldTellAsync(reader, ReadOrigin.Files, last: 4, 7);
        });
    }

    /// <summary>The last event is the files' last one too, so the read waits there for the next file. The hub is ahead, and that is known.</summary>
    [Fact]
    public async Task ReadAsync_TheFilesEndWithTheLastEvent_WaitsForTheNextFile()
    {
        Stage stage = new();
        await stage.FromThreeOnAsync(async reader =>
        {
            stage.Comes("3");
            stage.Loses(gone: 5, Held(4), Held(5), Held(6));

            await ShouldGoBackAsync(reader, 3);
            stage.Comes("4 5 6");
            await ShouldGiveAsync(reader, ReadOrigin.Files, 4, 5, 6);
            await ShouldSwitchAsync(reader, 6);
        });
    }

    /// <summary>One gap item comes, and it names the files' next event, also if that one has the very next number.</summary>
    [Theory]
    [InlineData("5 6", 5)]
    [InlineData("4 5 6", 4)]
    public async Task ReadAsync_TheFilesHoldOnlyAnEarlierEventThanTheHub_GoesOnThereBehindAGapItem(
        string sketch,
        long first
    )
    {
        Stage stage = new();
        await stage.FromThreeOnAsync(async reader =>
        {
            stage.Comes(sketch);
            stage.Loses(gone: 6, Held(4), Held(5), Held(6), Held(7));

            await ShouldGoBackAsync(reader, 3);
            await ShouldSayAsync(reader, GapReason.FilesPositionMissing, last: 3, next: first);
            (await reader.ReadAsync()).ShouldBe(PartitionItem.Events);
            (reader.Origin, reader.Events[0].SequenceNumber).ShouldBe((ReadOrigin.Files, first));
        });
    }

    /// <summary>
    /// A file that could hold the last event can't be read, but the files' next event has the very next number. So nothing can lie between the two, and the read goes on there, behind the same gap item as without
    /// that file.
    /// </summary>
    [Theory]
    [InlineData("!Damaged")]
    [InlineData("!InArchiveTier")]
    public async Task ReadAsync_AFileCannotBeReadAndTheVeryNextNumberFollows_GoesOnThereBehindAGapItem(string inFront)
    {
        Stage stage = new();
        await stage.FromThreeOnAsync(async reader =>
        {
            stage.Comes(inFront);
            stage.Comes("4 5");
            stage.Loses(gone: 5, Held(4), Held(5), Held(6));

            await ShouldGoBackAsync(reader, 3);
            await ShouldSayAsync(reader, GapReason.FilesPositionMissing, last: 3, next: 4);
            await ShouldGiveAsync(reader, ReadOrigin.Files, 4, 5);
        });
    }

    /// <summary>
    /// The files have nothing that comes next: no later event, the hub's own next one, or one behind that. So the read stays live, and the
    /// receiver stays open.
    /// </summary>
    [Theory]
    [InlineData(null)]
    [InlineData("6")]
    [InlineData("7")]
    [InlineData("3 7")]
    // Its offset can't be used, and the hub's item tells of all in front of 6.
    [InlineData("5-o")]
    public async Task ReadAsync_TheFilesHaveNothingThatComesNext_StaysLiveBehindTheGapItem(string? sketch)
    {
        Stage stage = new();
        await stage.FromThreeOnAsync(async reader =>
        {
            if (sketch is not null)
            {
                stage.Comes(sketch);
            }
            stage.Loses(gone: 5, Held(4), Held(5), Held(6), Held(7));

            await ShouldSayAsync(reader, GapReason.LivePositionMissing, last: 3, next: 6);
            stage.Hub.OpenReceivers.ShouldBe(1);
            await ShouldGiveAsync(reader, ReadOrigin.Live, 6, 7);
        });
        // One at the start, one at the end of the files, and the look.
        stage.Listings.ShouldBe(3);
    }

    /// <summary>The files hold 7, and the hub goes past it. The look has seen that event, so it isn't passed over without a word, also if its offset can't be used.</summary>
    [Theory]
    [InlineData("7")]
    [InlineData("7-o")]
    public async Task ReadAsync_TheHubGoesPastTheFilesNextEvent_SaysSoAndGoesOn(string sketch)
    {
        Stage stage = new();
        await stage.FromThreeOnAsync(async reader =>
        {
            stage.Comes(sketch);
            stage.Loses(gone: 5, Held(4), Held(5), Held(6), Held(8));

            await ShouldSayAsync(reader, GapReason.LivePositionMissing, last: 3, next: 6);
            await ShouldGiveAsync(reader, ReadOrigin.Live, 6);
            await ShouldTellAsync(reader, ReadOrigin.Live, last: 6, 8);
        });
    }

    [Theory]
    [InlineData(null)]
    // A file in front of that event can't be read. The two events are there all the same.
    [InlineData("!Damaged")]
    [InlineData("!InArchiveTier")]
    public async Task ReadAsync_FilesAndHubHaveTwoEventsUnderOneNumber_EndsBehindAGapItem(string? inFront)
    {
        Stage stage = new();
        await stage.FromThreeOnAsync(async reader =>
        {
            if (inFront is not null)
            {
                stage.Comes(inFront);
            }
            stage.Comes("6@6001");
            stage.Loses(gone: 5, Held(4), Held(5), Held(6));

            await ShouldSayAsync(reader, GapReason.PositionMismatch, last: 3, next: null);
            HistoriesDiffer two = (await ShouldFailAsync(reader)).Histories.ShouldNotBeNull();
            (two.KnownIn, two.FoundIn).ShouldBe((ReadOrigin.Files, ReadOrigin.Live));
            two.Found.ShouldBe(new Reference(Position(6), FileSketch.OffsetOf("6")));
        });
    }

    /// <summary>The files' event under the hub's next number has another time, and no offset. So it is no mismatch, and the hub's event goes past it.</summary>
    [Fact]
    public async Task ReadAsync_TheFilesOtherEventUnderOneNumberHasNoOffset_EndsWithTheErrorForIt()
    {
        Stage stage = new();
        await stage.FromThreeOnAsync(async reader =>
        {
            stage.Comes("6@6001-o");
            stage.Loses(gone: 5, Held(4), Held(5), Held(6));

            CaptureFormatException error = await ShouldThrowAsync<CaptureFormatException>(reader);
            (error.SequenceNumber, error.LastSequenceNumber).ShouldBe((6, 3));
        });
    }

    /// <summary>The hub's next event has a lower number than the files' one, and is more than ten seconds later. So the two may be of two hubs, and the read ends with an error that names both (decision 0186).</summary>
    [Theory]
    [InlineData(1000, null, false)]
    [InlineData(11_001, null, true)]
    // A file that could hold the last event can't be read. The others still count.
    [InlineData(11_001, "!Damaged", true)]
    [InlineData(11_001, "!InArchiveTier", true)]
    public async Task ReadAsync_TheHubsNextEventIsLowerAndMuchLater_EndsAndNamesBoth(
        long later,
        string? inFront,
        bool ends
    )
    {
        Stage stage = new();
        await stage.FromThreeOnAsync(async reader =>
        {
            if (inFront is not null)
            {
                stage.Comes(inFront);
            }
            stage.Comes("7");
            stage.Loses(gone: 5, Held(4), Held(5), Held(6, later));

            if (!ends)
            {
                (await reader.ReadAsync()).ShouldBe(PartitionItem.Gap, $"{reader.Failure}");
                reader.Gap.Reason.ShouldBe(GapReason.LivePositionMissing);
                await ShouldGiveAsync(reader, ReadOrigin.Live, 6);
                return;
            }
            await ShouldSayAsync(reader, GapReason.PositionMismatch, last: 3, next: null);
            HistoriesDiffer two = (await ShouldFailAsync(reader)).Histories.ShouldNotBeNull();
            (two.Known.Position, two.KnownIn, two.FoundIn).ShouldBe((Position(7), ReadOrigin.Files, ReadOrigin.Live));
            two.Found.Position.ShouldBe(new EventPosition(6, FileSketch.Moment.AddMilliseconds(6000 + later)));
            stage.Hub.OpenReceivers.ShouldBe(0);
        });
    }

    /// <summary>
    /// The files lack the last event, and show one with a lower number that is more than ten seconds later. So the numbers have begun again, and the read ends with an error that names both (decision 0186).
    /// </summary>
    [Theory]
    [InlineData(null, false)]
    [InlineData("!Damaged", false)]
    [InlineData("!InArchiveTier", false)]
    // The hub refuses the place, and has nothing else to say. What the files show goes before that.
    [InlineData(null, true)]
    public async Task ReadAsync_TheNumbersHaveBegunAgainInTheFiles_EndsAndNamesBoth(string? inFront, bool isRefused)
    {
        Stage stage = new();
        await stage.FromThreeOnAsync(async reader =>
        {
            if (inFront is not null)
            {
                stage.Comes(inFront);
            }
            stage.Comes("0@14000 1@15000");
            if (isRefused)
            {
                // The new hub hasn't come to number 3.
                stage.Then = HubWith(Held(1), Held(2));
                stage.Hub.Current.Break();
            }
            else
            {
                stage.Loses(gone: 5, Held(4), Held(5), Held(6));
            }

            await ShouldSayAsync(reader, GapReason.PositionMismatch, last: 3, next: null);
            stage.Hub.OpenReceivers.ShouldBe(0);
            Mismatch two = (await ShouldFailAsync(reader))
                .Files.ShouldNotBeNull()
                .Files.ShouldNotBeNull()
                .Mismatch.ShouldNotBeNull();
            (two.Expected.Position, two.Found.Position.SequenceNumber).ShouldBe((Position(3), 0));
        });
    }

    [Fact]
    public async Task ReadAsync_TheFilesHaveAnotherEventUnderTheLastNumber_EndsBehindAGapItem()
    {
        Stage stage = new();
        await stage.FromThreeOnAsync(async reader =>
        {
            stage.Comes("3@3001 4");
            stage.Loses(gone: 5, Held(4), Held(5), Held(6));

            await ShouldSayAsync(reader, GapReason.PositionMismatch, last: 3, next: null);
            stage.Hub.OpenReceivers.ShouldBe(0);
            (await ShouldFailAsync(reader)).Files.ShouldNotBeNull();
        });
    }

    /// <summary>
    /// In the files, the last event has another offset. That counts, and an item says so.
    /// </summary>
    [Fact]
    public async Task ReadAsync_TheLastEventHasAnotherOffsetInTheFiles_CountsBehindAnItem()
    {
        Stage stage = new();
        await stage.FromThreeOnAsync(async reader =>
        {
            stage.Comes("3#99 4 5");
            stage.Loses(gone: 5, Held(4), Held(5), Held(6));

            await ShouldGoBackAsync(reader, 3);
            await ShouldSayAsync(reader, GapReason.PositionUnproven, last: 3, next: 4);
            await ShouldGiveAsync(reader, ReadOrigin.Files, 4, 5);
        });
    }

    /// <summary>Until now, the read has had nothing from the files. Once it is there, they alone say what comes next, as after any other start, and the hub isn't asked for their first event.</summary>
    [Theory]
    [InlineData("earliest")]
    [InlineData("offset")]
    [InlineData("time")]
    [InlineData("newest")]
    public async Task ReadAsync_TheReadHasBegunInTheHub_GoesOnInTheFiles(string start)
    {
        Stage stage = new()
        {
            Hub = HubWith(Held(3)),
            Start = start switch
            {
                "offset" => new Start.AtOffset(FileSketch.OffsetOf("3"), Number: null),
                "time" => new Start.AtTime(Position(3).EnqueuedTime),
                "newest" => new Start.Newest(),
                _ => new Start.Earliest(),
            },
        };
        stage.Files.Clear();
        await stage.PlayAsync(async reader =>
        {
            Task<PartitionItem> asked = reader.ReadAsync().AsTask();
            if (start is "newest")
            {
                await SignInStage.UntilAsync(() => stage.Hub.OpenCalls == 1);
                stage.Hub.Partition().Arrive(Held(4));
            }
            (await SignInStage.SoonAsync(asked)).ShouldBe(PartitionItem.Events, $"{reader.Failure}");
            long last = start is "newest" ? 4 : 3;
            reader.Events[^1].SequenceNumber.ShouldBe(last);
            stage.Comes($"{last}");
            stage.Loses(gone: 8, Held(9));

            await ShouldGoBackAsync(reader, last);
            int openings = stage.Hub.Openings.Count;
            stage.Comes($"{last + 1} {last + 2} | {last + 3}");
            await ShouldGiveAsync(reader, ReadOrigin.Files, last + 1, last + 2);
            await ShouldGiveAsync(reader, ReadOrigin.Files, last + 3);
            stage.Hub.Openings.Count.ShouldBe(openings);
        });
    }

    /// <summary>The files are those of an older hub: their next event is more than ten seconds earlier than the last one. It doesn't come out, and the hub may go past it, also if it has the greater number.</summary>
    [Theory]
    [InlineData("4 5 7")]
    [InlineData("7")]
    public async Task ReadAsync_TheFilesNextEventIsMuchOlder_StaysLiveAndForgetsIt(string sketch)
    {
        const long Minute = 60_000;
        Stage stage = new() { Hub = HubWith(Held(1), Held(2), Held(3, Minute)) };
        await stage.FromThreeOnAsync(async reader =>
        {
            stage.Comes(sketch);
            stage.Loses(gone: 5, Held(4, Minute), Held(5, Minute), Held(6, Minute), Held(8, Minute));

            (await reader.ReadAsync()).ShouldBe(PartitionItem.Gap);
            reader.Gap.Reason.ShouldBe(GapReason.LivePositionMissing);
            await ShouldGiveAsync(reader, ReadOrigin.Live, 6);
            await ShouldGiveAsync(reader, ReadOrigin.Live, 8);
        });
    }

    [Fact]
    public async Task ReadAsync_TheFilesCannotBeListed_StaysLiveBehindTheGapItem()
    {
        Stage stage = new();
        await stage.FromThreeOnAsync(async reader =>
        {
            stage.Comes("3 4 5 6");
            stage.InsteadOfList = StoredPartition.Refusal(403, "AuthorizationFailure");
            stage.Loses(gone: 5, Held(4), Held(5), Held(6));

            await ShouldSayAsync(reader, GapReason.LivePositionMissing, last: 3, next: 6);
            await ShouldGiveAsync(reader, ReadOrigin.Live, 6);
        });
        stage.Listings.ShouldBe(3);
    }

    /// <summary>The file could hold the last event. The later file has 5, and nobody knows whether that one comes next.</summary>
    [Theory]
    [InlineData("! Damaged")]
    [InlineData("! InArchiveTier")]
    [InlineData("! ChangedOrGone")]
    public async Task ReadAsync_AFileThatCouldHoldTheLastEventCannotBeRead_StaysLiveBehindTheGapItem(string sketch)
    {
        Stage stage = new();
        await stage.FromThreeOnAsync(async reader =>
        {
            stage.Comes(sketch);
            stage.Comes("5");
            stage.Loses(gone: 5, Held(4), Held(5), Held(6));

            await ShouldSayAsync(reader, GapReason.LivePositionMissing, last: 3, next: 6);
            await ShouldGiveAsync(reader, ReadOrigin.Live, 6);
        });
    }

    /// <summary>The files hold the last event, and can't be read right behind it. The hub works, so the read stays there.</summary>
    [Theory]
    [InlineData("! Damaged")]
    [InlineData("! InArchiveTier")]
    public async Task ReadAsync_TheFilesCannotBeReadRightBehindTheLastEvent_StaysLiveBehindTheGapItem(string sketch)
    {
        Stage stage = new();
        await stage.FromThreeOnAsync(async reader =>
        {
            stage.Comes("3");
            stage.Comes(sketch);
            stage.Loses(gone: 5, Held(4), Held(5), Held(6));

            await ShouldSayAsync(reader, GapReason.LivePositionMissing, last: 3, next: 6);
            await ShouldGiveAsync(reader, ReadOrigin.Live, 6);
        });
    }

    /// <summary>The damage is behind an event that can still be read. The read goes back for that one, and then ends as at any damaged file.</summary>
    [Fact]
    public async Task ReadAsync_AFileIsDamagedBehindTheWayBack_EndsWithItsError()
    {
        Stage stage = new();
        await stage.FromThreeOnAsync(async reader =>
        {
            stage.Comes("3 4 ! Damaged");
            stage.Loses(gone: 5, Held(4), Held(5), Held(6));

            await ShouldGoBackAsync(reader, 3);
            await ShouldGiveAsync(reader, ReadOrigin.Files, 4);
            await ShouldThrowAsync<CaptureFormatException>(reader);
        });
    }

    /// <summary>
    /// The files hold the last event, and the one right behind it can't be used. The read stays live, and has seen that one. In front of the hub's 6, the gap item covers it. Behind 6, the hub mustn't go past it.
    /// </summary>
    [Theory]
    [InlineData("3 5-t", false)]
    [InlineData("3 5-o", false)]
    [InlineData("3 7-t", true)]
    [InlineData("3 7-o", true)]
    public async Task ReadAsync_TheEventRightBehindTheLastOneCannotBeUsed_IsRemembered(string sketch, bool isMissed)
    {
        Stage stage = new();
        await stage.FromThreeOnAsync(async reader =>
        {
            stage.Comes(sketch);
            stage.Loses(gone: 5, Held(4), Held(5), Held(6), Held(8));

            await ShouldSayAsync(reader, GapReason.LivePositionMissing, last: 3, next: 6);
            await ShouldGiveAsync(reader, ReadOrigin.Live, 6);
            if (!isMissed)
            {
                await ShouldGiveAsync(reader, ReadOrigin.Live, 8);
                return;
            }
            await ShouldTellAsync(reader, ReadOrigin.Live, last: 6, 8);
        });
    }

    /// <summary>The offset of that event can't be used, and its time can. So another event of the hub under its number is not that one.</summary>
    [Theory]
    [InlineData("3 6-o", false)]
    [InlineData("3 6@6001-o", true)]
    public async Task ReadAsync_TheEventRightBehindTheLastOneHasNoOffset_IsComparedByItsTime(
        string sketch,
        bool isAnother
    )
    {
        Stage stage = new();
        await stage.FromThreeOnAsync(async reader =>
        {
            stage.Comes(sketch);
            stage.Loses(gone: 5, Held(4), Held(5), Held(6));

            await ShouldSayAsync(reader, GapReason.LivePositionMissing, last: 3, next: 6);
            if (isAnother)
            {
                await ShouldSayAsync(reader, GapReason.KnownEventMissing, last: 3, next: 6);
            }
            await ShouldGiveAsync(reader, ReadOrigin.Live, 6);
        });
    }

    /// <summary>
    /// The files bring nothing more, so the read goes to the hub again. The same loss shows there, and the files have just been looked at. Another look would find the last event once more, and
    /// the read would go round in a circle.
    /// </summary>
    [Fact]
    public async Task ReadAsync_TheFilesStallBehindTheWayBack_GoesLiveAndLooksNoMore()
    {
        Stage stage = new();
        await stage.FromThreeOnAsync(async reader =>
        {
            stage.Comes("3");
            stage.Loses(gone: 5, Held(4), Held(5), Held(6));
            await ShouldGoBackAsync(reader, 3);

            Task<PartitionItem> asked = reader.ReadAsync().AsTask();
            TimeSpan waited = await stage.WaitForAsync(asked);
            (await asked).ShouldBe(PartitionItem.ModeChange, $"{reader.Failure}");
            // The time without a new file has begun anew.
            waited.ShouldBeGreaterThanOrEqualTo(StoredPartition.Wait.Silence);
            reader.ModeChange.Reason.ShouldBe(ModeChangeReason.FilesStalled);
            int listed = stage.Listings;
            await ShouldSayAsync(reader, GapReason.LivePositionMissing, last: 3, next: 6);
            await ShouldGiveAsync(reader, ReadOrigin.Live, 6);
            stage.Listings.ShouldBe(listed);
        });
    }

    /// <summary>
    /// The hub has had another event under the number of the files' last one, and then the last event of the next file. So the disagreement is over once the read is live, and what the hub shows at the
    /// way back is remembered: the files lack 6.
    /// </summary>
    [Fact]
    public async Task ReadAsync_TheHubHadDisagreedBeforeTheReadWentLive_RemembersItsNextEvent()
    {
        Stage stage = new() { Hub = HubWith(Held(1), Held(2, later: 5), Held(3), Held(4)) };
        await stage.PlayAsync(async reader =>
        {
            await ShouldGiveAsync(reader, ReadOrigin.Files, 1, 2);
            await ShouldSayAsync(reader, GapReason.PositionMismatch, last: 2, next: null);
            stage.Comes("3");
            Task<PartitionItem> asked = reader.ReadAsync().AsTask();
            await stage.WaitForAsync(asked);
            (await asked).ShouldBe(PartitionItem.Events);
            asked = reader.ReadAsync().AsTask();
            await stage.WaitForAsync(asked);
            (await asked).ShouldBe(PartitionItem.ModeChange, $"{reader.Failure}");
            await ShouldGiveAsync(reader, ReadOrigin.Live, 4);

            stage.Comes("4 5 7");
            stage.Loses(gone: 5, Held(5), Held(6), Held(7));
            await ShouldGoBackAsync(reader, 4);
            await ShouldGiveAsync(reader, ReadOrigin.Files, 5);
            await ShouldTellAsync(reader, ReadOrigin.Files, last: 5, 7);
        });
    }

    /// <summary>
    /// The read has gone live since the files had stalled, and the hub had the last event again by then, so no gap item came. When the read comes back, the files get their whole time once more.
    /// </summary>
    [Fact]
    public async Task ReadAsync_TheFilesHadStalledBefore_GetTheirWholeTimeAgain()
    {
        Stage stage = new() { Hub = HubWith(Held(1), Held(2)) };
        await stage.PlayAsync(async reader =>
        {
            await ShouldGiveAsync(reader, ReadOrigin.Files, 1, 2);
            stage.Hub.Partition().ArriveAndAgeOut(2, Held(3));
            Task<PartitionItem> asked = reader.ReadAsync().AsTask();
            await SignInStage.UntilAsync(() =>
                stage.Hub.Openings.Count == 2 && SwitchCaseTests.WaitsInTheFiles(stage.Clock)
            );
            stage.Then = HubWith(Held(2), Held(3));
            await stage.WaitForAsync(asked);
            (await asked).ShouldBe(PartitionItem.ModeChange, $"{reader.Failure}");
            reader.ModeChange.Reason.ShouldBe(ModeChangeReason.FilesStalled);
            await ShouldGiveAsync(reader, ReadOrigin.Live, 3);

            stage.Comes("3");
            stage.Loses(gone: 5, Held(4), Held(5), Held(6));
            await ShouldGoBackAsync(reader, 3);
            asked = reader.ReadAsync().AsTask();
            (await stage.WaitForAsync(asked)).ShouldBeGreaterThanOrEqualTo(StoredPartition.Wait.Silence);
            (await asked).ShouldBe(PartitionItem.ModeChange, $"{reader.Failure}");
        });
        stage.Then.ShouldNotBeNull().OpenReceivers.ShouldBe(0);
    }

    /// <summary>
    /// In the files, the last event has another offset, and they give nothing behind it. When the read opens the hub again, the hub has that event once more. It is held against the last event as the hub had
    /// given it, so it fits exactly, and no second item comes.
    /// </summary>
    [Fact]
    public async Task ReadAsync_TheHubHasTheLastEventAgain_IsComparedWithTheHubsOwnOffset()
    {
        Stage stage = new();
        await stage.FromThreeOnAsync(async reader =>
        {
            stage.Comes("3#99");
            stage.Loses(gone: 5, Held(4), Held(5), Held(6));
            await ShouldGoBackAsync(reader, 3);
            await ShouldSayAsync(reader, GapReason.PositionUnproven, last: 3, next: null);

            stage.Then = HubWith(Held(3), Held(4), Held(5), Held(6));
            Task<PartitionItem> asked = reader.ReadAsync().AsTask();
            await stage.WaitForAsync(asked);
            (await asked).ShouldBe(PartitionItem.ModeChange, $"{reader.Failure}");
            await ShouldGiveAsync(reader, ReadOrigin.Live, 4, 5, 6);
        });
        stage.Then.ShouldNotBeNull().OpenReceivers.ShouldBe(0);
    }

    /// <summary>The clock was ahead at event 3. The merge time never goes back, so the files' next event has that one's.</summary>
    [Fact]
    public async Task ReadAsync_TheLastLiveEventHasALaterTime_TheMergeTimeGoesOnFromIt()
    {
        Stage stage = new() { Hub = HubWith(Held(1), Held(2), Held(3, later: 60_000)) };
        await stage.FromThreeOnAsync(async reader =>
        {
            stage.Comes("3@63000 4");
            stage.Loses(gone: 5, Held(4), Held(5), Held(6));

            await ShouldGoBackAsync(reader, 3);
            await ShouldGiveAsync(reader, ReadOrigin.Files, 4);
            reader.Events[0].MergeTime.ShouldBe(FileSketch.Moment.AddSeconds(63));
        });
    }

    /// <summary>The files hold the last event, and the next file is gone. That is a look that has failed, and no reason to end the read.</summary>
    [Fact]
    public async Task ReadAsync_TheFileBehindTheLastEventIsGone_StaysLiveBehindTheGapItem()
    {
        Stage stage = new();
        await stage.FromThreeOnAsync(async reader =>
        {
            stage.Comes("3");
            stage.Comes("4 5");
            stage.Files[^1] = stage.Files[^1] with { State = EntryState.Gone };
            stage.Loses(gone: 5, Held(4), Held(5), Held(6));

            await ShouldSayAsync(reader, GapReason.LivePositionMissing, last: 3, next: 6);
            await ShouldGiveAsync(reader, ReadOrigin.Live, 6);
        });
    }

    /// <summary>The read has gone back to the files, and then the next file is gone. From the mode change on, the files' own rules hold, so that ends the read.</summary>
    [Fact]
    public async Task ReadAsync_AFileIsGoneBehindTheWayBack_EndsTheRead()
    {
        Stage stage = new();
        await stage.FromThreeOnAsync(async reader =>
        {
            stage.Comes("3 4");
            stage.Comes("5");
            stage.Files[^1] = stage.Files[^1] with { State = EntryState.Gone };
            stage.Loses(gone: 5, Held(4), Held(5), Held(6));

            await ShouldGoBackAsync(reader, 3);
            await ShouldGiveAsync(reader, ReadOrigin.Files, 4);
            (await ShouldFailAsync(reader)).Files.ShouldNotBeNull();
        });
    }

    /// <summary>
    /// The read knows of an event of the files from its start, and the look fails. If the hub has gone past that event, this ends the read, and no gap item stands before it. If the hub has it itself, or hasn't
    /// come to it, the gap item comes.
    /// </summary>
    [Theory]
    // The hub's gap item covers it.
    [InlineData("7", false)]
    // Another event under the number of the hub's next one. That item doesn't tell of it.
    [InlineData("8@8001", true)]
    [InlineData("8", false)]
    [InlineData("9", false)]
    public async Task ReadAsync_TheLookFailsAndAnEventOfTheFilesIsKnown_IsPassedOnlyWithAnItem(
        string known,
        bool isAnother
    )
    {
        Stage stage = new() { Hub = HubWith(Held(3)) };
        stage.Files.Clear();
        stage.Comes(known);
        await stage.PlayAsync(async reader =>
        {
            await ShouldGiveAsync(reader, ReadOrigin.Live, 3);
            stage.InsteadOfList = StoredPartition.Refusal(403, "AuthorizationFailure");
            stage.Loses(gone: 7, Held(8));
            await ShouldSayAsync(reader, GapReason.LivePositionMissing, last: 3, next: 8);
            if (isAnother)
            {
                await ShouldSayAsync(reader, GapReason.KnownEventMissing, last: 3, next: 8);
            }
            await ShouldGiveAsync(reader, ReadOrigin.Live, 8);
        });
    }

    /// <summary>
    /// The hub's next event has no time that can be used, so only its number is known, and its error would end the read. The files go on. If they have that event, all is well. If they go past it, a gap item
    /// tells of it.
    /// </summary>
    [Theory]
    [InlineData("3 4 | 6 7", true)]
    [InlineData("3 4 | 7", false)]
    public async Task ReadAsync_TheHubsNextEventHasNoTime_IsRememberedByItsNumber(string sketch, bool hasIt)
    {
        Stage stage = new();
        await stage.FromThreeOnAsync(async reader =>
        {
            stage.Comes(sketch);
            stage.Loses(
                gone: 5,
                Held(4),
                Held(5),
                UnusableFirstEventTests.Lacking(UnusableFirstEventTests.Lack.Time, 6)
            );

            await ShouldGoBackAsync(reader, 3);
            await ShouldGiveAsync(reader, ReadOrigin.Files, 4);
            if (hasIt)
            {
                await ShouldGiveAsync(reader, ReadOrigin.Files, 6, 7);
                return;
            }
            await ShouldTellAsync(reader, ReadOrigin.Files, last: 4, 7);
        });
    }

    /// <summary>As above, but the files have nothing in front of that event. The gap item comes, and then its error, as without a look.</summary>
    [Theory]
    [InlineData(null)]
    [InlineData("6")]
    public async Task ReadAsync_TheHubsNextEventHasNoTimeAndTheFilesHaveNoEarlierOne_EndsWithItsError(string? sketch)
    {
        Stage stage = new();
        await stage.FromThreeOnAsync(async reader =>
        {
            if (sketch is not null)
            {
                stage.Comes(sketch);
            }
            stage.Loses(
                gone: 5,
                Held(4),
                Held(5),
                UnusableFirstEventTests.Lacking(UnusableFirstEventTests.Lack.Time, 6)
            );

            await ShouldSayAsync(reader, GapReason.LivePositionMissing, last: 3, next: null);
            (await ShouldFailAsync(reader))
                .Hub.ShouldNotBeNull()
                .Error.ShouldBe(new LiveError(LiveFault.EnqueuedTimeUnusable, 6, EnqueuedTime: null));
        });
    }

    /// <summary>The hub refuses the place of the last event, so no receiver is open. If the files go on, so does the read. If they don't, it ends with the refusal.</summary>
    [Theory]
    [InlineData("3 4")]
    [InlineData("4")]
    [InlineData("3")]
    [InlineData(null)]
    public async Task ReadAsync_TheHubRefusesThePlace_GoesOnInTheFilesIfTheyDo(string? sketch)
    {
        Stage stage = new();
        await stage.FromThreeOnAsync(async reader =>
        {
            if (sketch is not null)
            {
                stage.Comes(sketch);
            }
            // It has only had numbers below 3, by its own account.
            stage.Then = HubWith(Held(1), Held(2));
            stage.Hub.Current.Break();
            if (sketch is null)
            {
                LiveFailure failure = (await ShouldFailAsync(reader)).Hub.ShouldNotBeNull();
                failure.PlaceLost.ShouldNotBeNull().Found.ShouldBeNull();
                return;
            }
            await ShouldGoBackAsync(reader, 3);
            if (sketch is "4")
            {
                await ShouldSayAsync(reader, GapReason.FilesPositionMissing, last: 3, next: 4);
            }
            if (sketch is not "3")
            {
                await ShouldGiveAsync(reader, ReadOrigin.Files, 4);
            }
        });
    }

    /// <summary>
    /// The hub has named 8 as its newest event, in its answer at the start or at a jump, and 8 never comes. Then it refuses the place. The files go on, and lack 8. So they don't go past it without a word.
    /// </summary>
    [Theory]
    [InlineData(true, "3 5 | 9", false)]
    [InlineData(false, "3 5 | 9", false)]
    [InlineData(false, "3 5 | 8 9", true)]
    public async Task ReadAsync_TheHubHasNamedAnEventAndRefusesThePlace_IsRemembered(
        bool isAtTheStart,
        string sketch,
        bool hasIt
    )
    {
        SilenceTests.HeldQuestion question = new();
        question.Reply(
            new RangeReply(QuestionWay.Https, new RangeAnswer(new PartitionRange(1, 8, Held(8).Offset, Held(8).Time)))
        );
        Stage stage = new()
        {
            Question = question,
            Hub = HubWith(Held(3)),
            Start = isAtTheStart ? new Start.AtNumber(3) : new Start.Earliest(),
        };
        stage.Files.Clear();
        await stage.PlayAsync(async reader =>
        {
            await ShouldGiveAsync(reader, ReadOrigin.Live, 3);
            long last = 3;
            if (!isAtTheStart)
            {
                // A hole, by the hub's answer.
                stage.Hub.Partition().Arrive(Held(5));
                await ShouldGiveAsync(reader, ReadOrigin.Live, 5);
                last = 5;
            }
            question.Asked.ShouldBe(1);
            stage.Comes(sketch);
            // It has only had numbers below 3, by its own account.
            stage.Then = HubWith(Held(1), Held(2));
            stage.Hub.Current.Break();

            await ShouldGoBackAsync(reader, last);
            if (isAtTheStart)
            {
                await ShouldGiveAsync(reader, ReadOrigin.Files, 5);
            }
            if (hasIt)
            {
                await ShouldGiveAsync(reader, ReadOrigin.Files, 8, 9);
                return;
            }
            await ShouldTellAsync(reader, ReadOrigin.Files, last: 5, 9);
        });
    }

    /// <summary>
    /// The hub names an event at the start, and then 8 at a jump from 3 to 5. Of those that are still ahead, the read remembers the lower one. An event that the program has had already is none of them, and neither
    /// is one in the jump.
    /// </summary>
    [Theory]
    [InlineData(6, "5 | 8 9", 8)]
    [InlineData(5, "5 | 9", 9)]
    [InlineData(4, "5 | 9", 9)]
    [InlineData(3, "5 | 9", 9)]
    public async Task ReadAsync_TheHubHasNamedTwoEvents_RemembersTheLowerOneThatIsAhead(
        long first,
        string sketch,
        long next
    )
    {
        SilenceTests.HeldQuestion question = new(Names(8));
        question.Reply(Names(first));
        Stage stage = new()
        {
            Question = question,
            Hub = HubWith(Held(3)),
            Start = new Start.AtNumber(3),
        };
        stage.Files.Clear();
        await stage.PlayAsync(async reader =>
        {
            await ShouldGiveAsync(reader, ReadOrigin.Live, 3);
            stage.Hub.Partition().Arrive(Held(5));
            if (first is 4)
            {
                await ShouldSayAsync(reader, GapReason.LivePositionMissing, 3, 5);
            }
            await ShouldGiveAsync(reader, ReadOrigin.Live, 5);
            question.Asked.ShouldBe(2);
            stage.Comes(sketch);
            stage.Then = HubWith(Held(1), Held(2));
            stage.Hub.Current.Break();

            await ShouldGoBackAsync(reader, 5);
            await ShouldTellAsync(reader, ReadOrigin.Files, last: 5, next == 8 ? [8, 9] : [9]);
        });
    }

    /// <summary>The hub holds events from 1 on, by its answer, and this is the newest one.</summary>
    internal static RangeReply Names(long newest) =>
        new(QuestionWay.Https, new RangeAnswer(new PartitionRange(1, newest, Held(newest).Offset, Held(newest).Time)));

    /// <summary>
    /// The hub names 6 for a start at 3, and brings 7 first. So 6 has gone, and the gap item for the start covers it. Asked about that, the hub names 9. This one is ahead now, and the files lack it.
    /// </summary>
    [Theory]
    [InlineData(false, 3)]
    // No event from before the time is known, so events can be missing from the hub's oldest number on.
    [InlineData(true, 1)]
    public async Task ReadAsync_TheHubHasRemovedTheNamedEventBeforeTheFirstOne_RemembersTheNextNamedOne(
        bool isAtATime,
        long requested
    )
    {
        SilenceTests.HeldQuestion question = new(Names(9));
        question.Reply(Names(6));
        Stage stage = new()
        {
            Question = question,
            Hub = HubWith(Held(7)),
            Start = isAtATime ? new Start.AtTime(Position(3).EnqueuedTime) : new Start.AtNumber(3),
        };
        stage.Files.Clear();
        await stage.PlayAsync(async reader =>
        {
            await JoinedStartTests.ShouldGiveGapAsync(
                reader,
                new Gap(GapReason.StartUnavailable, LastKnown: null, Position(7), requested)
            );
            await ShouldGiveAsync(reader, ReadOrigin.Live, 7);
            question.Asked.ShouldBe(2);
            stage.Comes("7 | 10");
            stage.Then = HubWith(Held(1), Held(2));
            stage.Hub.Current.Break();

            await ShouldGoBackAsync(reader, 7);
            await ShouldTellAsync(reader, ReadOrigin.Files, last: 7, 10);
        });
    }

    /// <summary>The hub names 4, and 4 comes, but can't be read. The program has heard of it, so the files may lack it.</summary>
    [Fact]
    public async Task ReadAsync_TheNamedEventHasComeUnreadable_IsNotRemembered()
    {
        SilenceTests.HeldQuestion question = new();
        question.Reply(Names(4));
        Stage stage = new()
        {
            Question = question,
            Hub = HubWith(Held(3), PartitionReaderTests.Unreadable(4)),
            Start = new Start.AtNumber(3),
        };
        stage.Files.Clear();
        await stage.PlayAsync(async reader =>
        {
            await ShouldGiveAsync(reader, ReadOrigin.Live, 3);
            (await reader.ReadAsync()).ShouldBe(PartitionItem.Gap);
            reader.Gap.UnreadableEvent.ShouldBe(Position(4));
            stage.Comes("3 5");
            stage.Then = HubWith(Held(1), Held(2));
            stage.Hub.Current.Break();

            await ShouldGoBackAsync(reader, 3);
            await ShouldGiveAsync(reader, ReadOrigin.Files, 5);
        });
    }

    /// <summary>
    /// The hub is silent, names 5 as its newest event, and has nothing any more. The files go past 5, though they hold the last event. What the hub has named is remembered, so that doesn't happen without a word.
    /// </summary>
    [Theory]
    [InlineData("3 | 4 5 6", true)]
    [InlineData("3 | 4 6", false)]
    [InlineData(null, false)]
    public async Task ReadAsync_TheHubHasLostAllThatItNamed_GoesOnInTheFilesIfTheyDo(string? sketch, bool hasIt)
    {
        Stage stage = new();
        await stage.FromThreeOnAsync(async reader =>
        {
            if (sketch is not null)
            {
                stage.Comes(sketch);
            }
            Task<PartitionItem> asked = reader.ReadAsync().AsTask();
            await stage.LosesAllAsync(asked, 5, Held(4), Held(5));
            PartitionItem item = await SignInStage.SoonAsync(asked);
            if (sketch is null)
            {
                item.ShouldBe(PartitionItem.Gap, $"{reader.Failure}");
                reader.Gap.ShouldBe(new Gap(GapReason.LivePositionMissing, Position(3), NextFound: null));
                return;
            }
            item.ShouldBe(PartitionItem.ModeChange, $"{reader.Failure}");
            reader.ModeChange.Reason.ShouldBe(ModeChangeReason.LivePositionExpired);
            if (hasIt)
            {
                await ShouldGiveAsync(reader, ReadOrigin.Files, 4, 5, 6);
                return;
            }
            await ShouldGiveAsync(reader, ReadOrigin.Files, 4);
            await ShouldTellAsync(reader, ReadOrigin.Files, last: 4, 6);
        });
    }

    /// <summary>The hub names 3 at the start, and 3 comes. After a silence it names 5, and has nothing any more. Now 5 is the one ahead, and the files lack it.</summary>
    [Fact]
    public async Task ReadAsync_TheNamedEventHasCome_TheNextAnswerNamesTheOneToRemember()
    {
        Stage stage = new() { Hub = HubWith(Held(3)), Start = new Start.AtNumber(3) };
        stage.Files.Clear();
        await stage.PlayAsync(async reader =>
        {
            await ShouldGiveAsync(reader, ReadOrigin.Live, 3);
            stage.Comes("3 | 4 6");
            Task<PartitionItem> asked = reader.ReadAsync().AsTask();
            await stage.LosesAllAsync(asked, 5, Held(4), Held(5));

            (await asked).ShouldBe(PartitionItem.ModeChange, $"{reader.Failure}");
            await ShouldGiveAsync(reader, ReadOrigin.Files, 4);
            await ShouldTellAsync(reader, ReadOrigin.Files, last: 4, 6);
        });
    }

    /// <summary>The hub had disagreed once. That is over since the read went live, so a stall behind the way back leads to the hub again, and doesn't end the read.</summary>
    [Fact]
    public async Task ReadAsync_TheFilesStallAndTheHubHadDisagreedLongBefore_GoesLive()
    {
        Stage stage = new() { Hub = HubWith(Held(1), Held(2, later: 5), Held(3), Held(4)) };
        await stage.PlayAsync(async reader =>
        {
            await ShouldGiveAsync(reader, ReadOrigin.Files, 1, 2);
            await ShouldSayAsync(reader, GapReason.PositionMismatch, last: 2, next: null);
            stage.Comes("3");
            Task<PartitionItem> asked = reader.ReadAsync().AsTask();
            await stage.WaitForAsync(asked);
            asked = reader.ReadAsync().AsTask();
            await stage.WaitForAsync(asked);
            (await asked).ShouldBe(PartitionItem.ModeChange, $"{reader.Failure}");
            await ShouldGiveAsync(reader, ReadOrigin.Live, 4);

            stage.Comes("4");
            stage.Loses(gone: 5, Held(5), Held(6));
            await ShouldGoBackAsync(reader, 4);
            asked = reader.ReadAsync().AsTask();
            await stage.WaitForAsync(asked);
            (await asked).ShouldBe(PartitionItem.ModeChange, $"{reader.Failure}");
            await ShouldSayAsync(reader, GapReason.LivePositionMissing, last: 4, next: 6);
        });
    }

    /// <summary>The gap item without a next event has told of all that is missing. When the hub then refuses the place too, that is no reason to look into the files once more.</summary>
    [Fact]
    public async Task ReadAsync_TheLossHasBeenToldAlready_LooksNoMore()
    {
        Stage stage = new();
        await stage.FromThreeOnAsync(async reader =>
        {
            Task<PartitionItem> asked = reader.ReadAsync().AsTask();
            await stage.LosesAllAsync(asked, 5, Held(4), Held(5));
            (await SignInStage.SoonAsync(asked)).ShouldBe(PartitionItem.Gap, $"{reader.Failure}");
            int listed = stage.Listings;
            stage.Comes("3 4");
            stage.Then = HubWith(Held(1), Held(2));
            stage.Hub.Current.Break();
            (await ShouldFailAsync(reader)).Hub.ShouldNotBeNull();
            stage.Listings.ShouldBe(listed);
        });
    }

    /// <summary>The hub has lost the place once, and named 6. That says nothing about the next loss, for which it shows no event.</summary>
    [Fact]
    public async Task ReadAsync_AnotherLossWithoutANextEvent_IsNotHeldAgainstTheOldNumber()
    {
        Stage stage = new();
        await stage.FromThreeOnAsync(async reader =>
        {
            stage.Loses(gone: 5, Held(4), Held(5), Held(6));
            await ShouldSayAsync(reader, GapReason.LivePositionMissing, last: 3, next: 6);
            await ShouldGiveAsync(reader, ReadOrigin.Live, 6);

            stage.Comes("6 7 8");
            Task<PartitionItem> asked = reader.ReadAsync().AsTask();
            await stage.LosesAllAsync(asked, 8, Held(7), Held(8));
            (await SignInStage.SoonAsync(asked)).ShouldBe(PartitionItem.ModeChange, $"{reader.Failure}");
            await ShouldGiveAsync(reader, ReadOrigin.Files, 7, 8);
        });
    }

    /// <summary>
    /// The strategy throws as it hears that the hub has refused the place. Something has failed for good, so the read ends without a look. The program hears of the refusal: a later read can begin in the files and
    /// never ask the hub there (decision 0200).
    /// </summary>
    [Fact]
    public async Task ReadAsync_TheStrategyThrowsAtTheRefusal_EndsWithTheRefusalAndLooksNowhere()
    {
        Stage stage = new();
        await stage.FromThreeOnAsync(async reader =>
        {
            stage.Comes("3 4");
            int listed = stage.Listings;
            stage.Then = HubWith(Held(1), Held(2));
            stage.Strategy.ThrowsIn = "Ended";
            stage.Hub.Current.Break();
            LiveFailure failure = (await ShouldFailAsync(reader)).Hub.ShouldNotBeNull();
            failure.PlaceLost.ShouldNotBeNull().Found.ShouldBeNull();
            failure.Tries.ShouldBeNull();
            stage.Listings.ShouldBe(listed);
        });
    }

    /// <summary>Storage doesn't answer, in the listing or for a file. The look ends once it has made no progress for the answer time, and the hub's next event has been in hand all the while.</summary>
    [Theory]
    [InlineData("list")]
    [InlineData("01.avro")]
    public async Task ReadAsync_TheLookMakesNoProgress_StaysLiveOnceItsTimeIsUp(string hangs)
    {
        TaskCompletionSource never = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Stage stage = new();
        await stage.FromThreeOnAsync(async reader =>
        {
            stage.Comes("3 4 5 6");
            TaskCompletionSource hasCome = new(TaskCreationOptions.RunContinuationsAsynchronously);
            stage.Before = request =>
            {
                if (!request.Target.Contains(hangs, StringComparison.Ordinal))
                {
                    return Task.CompletedTask;
                }
                hasCome.TrySetResult();
                return never.Task;
            };
            stage.Loses(gone: 5, Held(4), Held(5), Held(6));

            try
            {
                Task<PartitionItem> asked = reader.ReadAsync().AsTask();
                // What came before it was progress. Only this one is left to wait for.
                await Task.WhenAny(hasCome.Task, asked);
                asked.IsCompleted.ShouldBeFalse("the read has asked nobody");
                long began = TimeProvider.System.GetTimestamp();
                stage.WaitsForStorage.ShouldBeTrue();
                stage.Clock.Advance(StoredPartition.AnswerTime - TimeSpan.FromMilliseconds(1));
                asked.IsCompleted.ShouldBeFalse();
                stage.Clock.Advance(TimeSpan.FromMilliseconds(1));
                (await SignInStage.SoonAsync(asked)).ShouldBe(PartitionItem.Gap, $"{reader.Failure}");
                reader.Gap.ShouldBe(new Gap(GapReason.LivePositionMissing, Position(3), Position(6)));
                // A request ends by itself after a silence, on the machine's own clock. That is not what is meant here.
                TimeProvider.System.GetElapsedTime(began).ShouldBeLessThan(RequestWait.LongestSilence / 2);
                await ShouldGiveAsync(reader, ReadOrigin.Live, 6);
            }
            finally
            {
                // The server waits for it, also if this test has failed.
                never.SetResult();
            }
        });
    }

    /// <summary>Each answer takes nearly the whole time. Together they take much longer, and the look goes on: only a time without progress ends it.</summary>
    [Fact]
    public async Task ReadAsync_TheLookIsSlowButMakesProgress_GoesOnInTheFiles()
    {
        Stage stage = new();
        await stage.FromThreeOnAsync(async reader =>
        {
            stage.Comes("3 4");
            stage.Comes("5");
            stage.Comes("6");
            int answers = 0;
            stage.Before = _ =>
            {
                answers++;
                stage.Clock.Advance(StoredPartition.AnswerTime - TimeSpan.FromMilliseconds(1));
                return Task.CompletedTask;
            };
            stage.Loses(gone: 5, Held(4), Held(5), Held(6));

            await ShouldGoBackAsync(reader, 3);
            // Two pages, and a part of each file that has been looked at.
            answers.ShouldBeGreaterThan(3);
            stage.Before = null;
            // The look is over, and its time with it.
            stage.Clock.Advance(StoredPartition.AnswerTime * 3);
            await ShouldGiveAsync(reader, ReadOrigin.Files, 4);
            await ShouldGiveAsync(reader, ReadOrigin.Files, 5);
            await ShouldGiveAsync(reader, ReadOrigin.Files, 6);
        });
    }

    /// <summary>The time is up just as the last answer comes. Whichever counts, the read goes on, and with one of the two alone: here it stays live.</summary>
    [Fact]
    public async Task ReadAsync_TheTimeIsUpWithTheLastAnswer_StaysLive()
    {
        SetClock? late = null;
        Stage stage = new() { Around = work => new LateWork(work, () => late?.Advance(StoredPartition.AnswerTime)) };
        await stage.FromThreeOnAsync(async reader =>
        {
            stage.Comes("3 4 5 6");
            stage.Loses(gone: 5, Held(4), Held(5), Held(6));
            late = stage.Clock;

            await ShouldSayAsync(reader, GapReason.LivePositionMissing, last: 3, next: 6);
            await ShouldGiveAsync(reader, ReadOrigin.Live, 6);
        });
    }

    /// <summary>Does something once an answer is there, and before anybody hears of it.</summary>
    private sealed class LateWork(IRequestWork<StorageAnswer<int>> inner, Action then)
        : IRequestWork<StorageAnswer<int>>
    {
        public bool HasToken => inner.HasToken;

        public RequestEnd? NotPrepared => inner.NotPrepared;

        public Task<bool> PrepareAsync(TimeSpan? left, CancellationToken stop) => inner.PrepareAsync(left, stop);

        public Task<bool> PrepareAfterWaitAsync(TimeSpan? left, CancellationToken stop) =>
            inner.PrepareAfterWaitAsync(left, stop);

        public async Task<TryAnswer<StorageAnswer<int>>> SendAsync(ITryReport report, CancellationToken stop)
        {
            TryAnswer<StorageAnswer<int>> answer = await inner.SendAsync(report, stop);
            then();
            return answer;
        }

        public void TryIsOver(bool counts) => inner.TryIsOver(counts);
    }

    /// <summary>The program's strategy for storage throws during the look. That ends the read, and is no look that has failed, also if what it throws looks like a time that is up.</summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    // The look's time is up while the strategy runs, and then it throws. That is still the program's own.
    [InlineData(true, true)]
    public async Task ReadAsync_TheStrategyForTheFilesThrowsInTheLook_EndsWithThat(bool isCancellation, bool isLate)
    {
        Exception mistake = isCancellation
            ? new OperationCanceledException("the program's mistake")
            : new InvalidOperationException("the program's mistake");
        bool throws = false;
        SetClock? clock = null;
        Stage stage = new()
        {
            OfFiles = new CountedTries
            {
                InEnded = _ =>
                {
                    if (throws && isLate)
                    {
                        clock.ShouldNotBeNull().Advance(StoredPartition.AnswerTime);
                    }
                    ThrowIf(throws, mistake);
                },
            },
        };
        clock = stage.Clock;
        await stage.FromThreeOnAsync(async reader =>
        {
            stage.Comes("3 4");
            stage.Loses(gone: 5, Held(4), Held(5), Held(6));
            throws = true;

            if (isCancellation)
            {
                await ShouldThrowAsync<OperationCanceledException>(reader);
            }
            else
            {
                (await ShouldThrowAsync<InvalidOperationException>(reader)).ShouldBeSameAs(mistake);
            }
            stage.Hub.OpenReceivers.ShouldBe(0);
        });
    }

    /// <summary>
    /// The question in a silence fails for good while the hub is opened anew, and then the hub refuses the place. Something has failed for good, so nobody looks into the files, although they could carry the read on.
    /// The program hears of the refusal (decision 0200).
    /// </summary>
    [Fact]
    public async Task ReadAsync_AQuestionHasFailedBeforeTheRefusal_EndsWithTheRefusalAndLooksNowhere()
    {
        SilenceTests.HeldQuestion question = new();
        Stage stage = new() { Question = question };
        await stage.FromThreeOnAsync(async reader =>
        {
            await FallSilentAndGiveFourAsync(stage, question, reader);
            stage.Comes("4 5");
            int listed = stage.Listings;
            stage.Then = HubWith(Held(1), Held(2));
            stage.BeforeOpening = () =>
            {
                question.Reply(SilenceTests.EndsTheRead("the strategy throws"));
                return Task.CompletedTask;
            };
            stage.Hub.Current.Break();

            LiveFailure failure = (await ShouldFailAsync(reader)).Hub.ShouldNotBeNull();

            failure.PlaceLost.ShouldNotBeNull().Found.ShouldBeNull();
            failure.Question.ShouldBeNull();
            stage.Listings.ShouldBe(listed);
        });
    }

    /// <summary>
    /// The link breaks, and the hub no longer has the last event. The strategy throws as it hears that the next receiver has worked. So nobody looks into the files, and whether anything is missing stays open. The
    /// item for that doesn't come (decision 0200, point 6).
    /// </summary>
    [Fact]
    public async Task ReadAsync_TheStrategyThrowsAtALostPlace_EndsWithThatAloneAndLooksNowhere()
    {
        Stage stage = new();
        await stage.FromThreeOnAsync(async reader =>
        {
            stage.Comes("3 4");
            int listed = stage.Listings;
            stage.Strategy.ThrowsIn = "Ended";
            stage.Loses(gone: 5, Held(4), Held(5), Held(6));

            (await ShouldFailAsync(reader))
                .Hub.ShouldNotBeNull()
                .Tries.ShouldNotBeNull()
                .Exception.ShouldBeSameAs(stage.Strategy.Mistake);
            stage.Listings.ShouldBe(listed);
        });
    }

    /// <summary>
    /// The hub has refused the place, and the look into the files fails for good: the strategy for storage throws, or there is no memory. The program hears of the refusal, since a later read may never meet it again
    /// (decision 0200).
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReadAsync_TheLookBehindARefusalFailsForGood_EndsWithTheRefusal(bool hasNoMemory)
    {
#pragma warning disable CA2201, MA0012 // It stands for the runtime's own one.
        Exception mistake = hasNoMemory
            ? new OutOfMemoryException()
            : new InvalidOperationException("the program's mistake");
#pragma warning restore CA2201, MA0012
        bool throws = false;
        int thrown = 0;
        Stage stage = new()
        {
            OfFiles = new CountedTries
            {
                InEnded = _ =>
                {
                    thrown += throws ? 1 : 0;
                    ThrowIf(throws, mistake);
                },
            },
        };
        await stage.FromThreeOnAsync(async reader =>
        {
            stage.Comes("3 4");
            stage.Then = HubWith(Held(1), Held(2));
            throws = true;
            stage.Hub.Current.Break();

            PartitionFailure failure = await ShouldFailAsync(reader);

            failure.Hub.ShouldNotBeNull().PlaceLost.ShouldNotBeNull().Found.ShouldBeNull();
            failure.LastSequenceNumber.ShouldBe(3);
        });
        thrown.ShouldBe(1);
    }

    /// <summary>
    /// A question to the hub fails for good during the look, and then there is no memory for the files. The strategy's failure goes first. The other way round, the files' one does, which is then the strategy's.
    /// If both were the strategy's, either of the two could come.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReadAsync_MemoryRunsOutInTheLookBehindAFailedQuestion_EndsWithTheQuestion(bool isTheOtherWayRound)
    {
        RangeReply reply = SilenceTests.EndsTheRead(isTheOtherWayRound ? "no memory" : "the strategy throws");
        SilenceTests.HeldQuestion question = new();
        bool isLate = false;
#pragma warning disable CA2201, MA0012 // It stands for the runtime's own one.
        Exception lack = isTheOtherWayRound
            ? new InvalidOperationException("the program's mistake")
            : new OutOfMemoryException();
#pragma warning restore CA2201, MA0012
        Stage stage = new()
        {
            Question = question,
            OfFiles = new CountedTries { InEnded = _ => ThrowIf(isLate, lack) },
        };
        await stage.FromThreeOnAsync(async reader =>
        {
            await FallSilentAndGiveFourAsync(stage, question, reader);
            stage.Comes("7");
            stage.Loses(gone: 6, Held(5), Held(6), Held(7));
            stage.Before = _ =>
            {
                if (!isLate)
                {
                    isLate = true;
                    question.Reply(reply);
                }
                return Task.CompletedTask;
            };

            if (isTheOtherWayRound)
            {
                (await ShouldThrowAsync<InvalidOperationException>(reader)).ShouldBeSameAs(lack);
                return;
            }
            (await ShouldFailAsync(reader)).Hub.ShouldBe(LiveFailure.Of(reply) with { LastSequenceNumber = 4 });
        });
    }

    /// <summary>
    /// The question in a silence fails once the hub is open anew, which no longer has the last event, and its next one can't be used, so the read ends there. Nobody looks into the files for that, and whether anything is missing stays open
    /// (decision 0200, points 1 and 6).
    /// </summary>
    [Theory]
    [InlineData("the strategy throws")]
    [InlineData("no memory")]
    public async Task ReadAsync_AQuestionHasFailedAndTheNextEventCannotBeUsed_EndsWithThatAloneAndLooksNowhere(
        string what
    )
    {
        RangeReply reply = SilenceTests.EndsTheRead(what);
        SilenceTests.HeldQuestion question = new();
        Stage stage = new() { Question = question };
        await stage.FromThreeOnAsync(async reader =>
        {
            await FallSilentAndGiveFourAsync(stage, question, reader);
            stage.Comes("4 5");
            int listed = stage.Listings;
            // The hub loses event 4 with the link, so the new receiver has to wait.
            stage.Loses(gone: 4);
            Task<PartitionItem> waiting = reader.ReadAsync().AsTask();
            await SignInStage.UntilAsync(() => stage.Hub.OpenCalls == 1 || waiting.IsCompleted);
            waiting.IsCompleted.ShouldBeFalse($"{reader.Failure}");
            question.Reply(reply);
            stage
                .Hub.Partition()
                .ArriveAndAgeOut(
                    6,
                    Held(5),
                    Held(6),
                    UnusableFirstEventTests.Lacking(UnusableFirstEventTests.Lack.Time, 7)
                );

            (await SignInStage.SoonAsync(waiting)).ShouldBe(PartitionItem.Failed, $"{reader.Gap}");
            (await ShouldFailAsync(reader)).Hub.ShouldBe(LiveFailure.Of(reply) with { LastSequenceNumber = 4 });
            stage.Listings.ShouldBe(listed);
        });
    }

    /// <summary>The look has no token, since the program's strategy has thrown while one was fetched. What stands around the look's requests passes that on, so the read ends with the program's own exception.</summary>
    [Fact]
    public async Task ReadAsync_TheStrategyThrowsWhileTheLookWaitsForItsToken_EndsWithThat()
    {
        InvalidOperationException mistake = new("the program's mistake");
        RequestEnd? why = null;
        Stage stage = new() { Around = work => new PreparedWork(work, () => why, static () => { }) };
        await stage.FromThreeOnAsync(async reader =>
        {
            stage.Comes("3 4");
            stage.Loses(gone: 5, Held(4), Held(5), Held(6));
            why = new RequestEnd(
                RequestEndReason.StrategyThrew,
                TimeSpan.Zero,
                Tries: 0,
                LastFailure: null,
                Exception: mistake
            );

            (await ShouldThrowAsync<InvalidOperationException>(reader)).ShouldBeSameAs(mistake);
            stage.Hub.OpenReceivers.ShouldBe(0);
        });
    }

    /// <summary>
    /// Storage refuses the look's first request for bytes, and the program's strategy lets it try again. By the end of its wait the token is too old, so the request is prepared once more, as one that has waited.
    /// </summary>
    [Fact]
    public async Task ReadAsync_TheLookTriesAgainAfterAWait_IsPreparedForThatAndGoesBack()
    {
        int afterWaits = 0;
        Stage stage = new()
        {
            OfFiles = new CountedTries(most: 2) { Wait = TimeSpan.FromMilliseconds(1) },
            Around = work => new PreparedWork(work, static () => null, () => Interlocked.Increment(ref afterWaits))
            {
                LosesToken = true,
            },
        };
        await stage.FromThreeOnAsync(async reader =>
        {
            stage.Comes("3 4 5 6");
            stage.Loses(gone: 5, Held(4), Held(5), Held(6));
            afterWaits.ShouldBe(0);
            stage.InsteadOfPart = StoredPartition.Refusal(503, "ServerBusy");

            await ShouldGoBackAsync(reader, 3);
            afterWaits.ShouldBe(1);
            await ShouldGiveAsync(reader, ReadOrigin.Files, 4, 5, 6);
        });
    }

    /// <summary>Can say that a request isn't prepared, and hears of each that is prepared behind a wait.</summary>
    private sealed class PreparedWork(
        IRequestWork<StorageAnswer<int>> inner,
        Func<RequestEnd?> whyNot,
        Action afterWait
    ) : IRequestWork<StorageAnswer<int>>
    {
        private bool _hasLost;

        /// <summary>Behind each try, the token is too old.</summary>
        public bool LosesToken { get; init; }

        public bool HasToken => whyNot() is null && !_hasLost && inner.HasToken;

        public RequestEnd? NotPrepared => whyNot() ?? inner.NotPrepared;

        public Task<bool> PrepareAsync(TimeSpan? left, CancellationToken stop) =>
            whyNot() is null ? inner.PrepareAsync(left, stop) : Task.FromResult(false);

        public Task<bool> PrepareAfterWaitAsync(TimeSpan? left, CancellationToken stop)
        {
            afterWait();
            _hasLost = false;
            return inner.PrepareAfterWaitAsync(left, stop);
        }

        public Task<TryAnswer<StorageAnswer<int>>> SendAsync(ITryReport report, CancellationToken stop)
        {
            _hasLost = LosesToken;
            return inner.SendAsync(report, stop);
        }

        public void TryIsOver(bool counts) => inner.TryIsOver(counts);
    }

    private static void ThrowIf(bool throws, Exception mistake)
    {
        if (throws)
        {
            throw mistake;
        }
    }

    /// <summary>
    /// The program cancels during the look, or later in the files that the look has opened. That ends the read, whatever the look has found, and the exception has the program's own token.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ReadAsync_TheProgramCancelsInTheLookOrBehindIt_IsCancelledWithItsOwnToken(bool isInTheLook)
    {
        using CancellationTokenSource program = CancellationTokenSource.CreateLinkedTokenSource(
            TestContext.Current.CancellationToken
        );
        Stage stage = new() { Stop = program.Token };
        await stage.FromThreeOnAsync(async reader =>
        {
            stage.Comes("3 4");
            stage.Comes("5");
            stage.Loses(gone: 5, Held(4), Held(5), Held(6));
            if (!isInTheLook)
            {
                await ShouldGoBackAsync(reader, 3);
                await ShouldGiveAsync(reader, ReadOrigin.Files, 4);
            }
            stage.Before = _ => program.CancelAsync();

            (await ShouldThrowAsync<OperationCanceledException>(reader)).CancellationToken.ShouldBe(program.Token);
            // Each further call says the same.
            (await ShouldThrowAsync<OperationCanceledException>(reader)).CancellationToken.ShouldBe(program.Token);
            stage.Hub.OpenReceivers.ShouldBe(0);
        });
    }

    /// <summary>
    /// The files' next event has no time that can be used, so the files can't go on. The hub's gap item tells of all in front of 6, and the read goes on behind it. An event behind 6 stays known, and the files'
    /// error comes if the hub goes past it.
    /// </summary>
    [Theory]
    [InlineData("4-t", false)]
    [InlineData("5-t", false)]
    [InlineData("7-t", true)]
    [InlineData("7-t 8", true)]
    public async Task ReadAsync_TheFilesNextEventHasNoTime_IsMissedOnlyIfItIsBehindTheHubsNextOne(
        string sketch,
        bool isMissed
    )
    {
        Stage stage = new();
        await stage.FromThreeOnAsync(async reader =>
        {
            stage.Comes(sketch);
            stage.Loses(gone: 5, Held(4), Held(5), Held(6), Held(8));

            await ShouldSayAsync(reader, GapReason.LivePositionMissing, last: 3, next: 6);
            if (!isMissed)
            {
                await ShouldGiveAsync(reader, ReadOrigin.Live, 6);
                await ShouldGiveAsync(reader, ReadOrigin.Live, 8);
                return;
            }
            await ShouldGiveAsync(reader, ReadOrigin.Live, 6);
            await ShouldTellAsync(reader, ReadOrigin.Live, last: 6, 8);
        });
    }

    [Fact]
    public async Task ReadAsync_TheHubHasTheFilesNextEventWithoutATime_StaysLive()
    {
        Stage stage = new();
        await stage.FromThreeOnAsync(async reader =>
        {
            stage.Comes("7-t");
            stage.Loses(gone: 5, Held(4), Held(5), Held(6), Held(7), Held(8));

            await ShouldSayAsync(reader, GapReason.LivePositionMissing, last: 3, next: 6);
            await ShouldGiveAsync(reader, ReadOrigin.Live, 6, 7, 8);
        });
    }

    /// <summary>Two looks each find an event of the files without a time, since the files have changed in between. The one with the lower number is due first, whichever look it was.</summary>
    [Theory]
    [InlineData("9-t", "10-t")]
    [InlineData("10-t", "9-t")]
    public async Task ReadAsync_TwoLooksFindEventsWithoutATime_OneItemTellsOfBoth(string first, string second)
    {
        Stage stage = new();
        await stage.FromThreeOnAsync(async reader =>
        {
            stage.Comes(first);
            stage.Loses(gone: 5, Held(4), Held(5), Held(6));
            await ShouldSayAsync(reader, GapReason.LivePositionMissing, last: 3, next: 6);
            await ShouldGiveAsync(reader, ReadOrigin.Live, 6);

            stage.Files.RemoveAt(stage.Files.Count - 1);
            stage.Comes(second);
            stage.Loses(gone: 7, Held(7), Held(8), Held(11));

            await ShouldSayAsync(reader, GapReason.LivePositionMissing, last: 6, next: 8);
            await ShouldGiveAsync(reader, ReadOrigin.Live, 8);
            await ShouldTellAsync(reader, ReadOrigin.Live, last: 8, 11);
        });
    }

    /// <summary>The same for two sound events of the files behind the hub's next one.</summary>
    [Theory]
    [InlineData("9", "10", false)]
    [InlineData("9", "10", true)]
    [InlineData("10", "9", false)]
    [InlineData("10", "9", true)]
    public async Task ReadAsync_TwoLooksFindEventsBehindTheHubsNextOne_RemembersBoth(
        string first,
        string second,
        bool isLowerThere
    )
    {
        Stage stage = new();
        await stage.FromThreeOnAsync(async reader =>
        {
            stage.Comes(first);
            stage.Loses(gone: 5, Held(4), Held(5), Held(6));
            await ShouldSayAsync(reader, GapReason.LivePositionMissing, last: 3, next: 6);
            await ShouldGiveAsync(reader, ReadOrigin.Live, 6);

            stage.Files.RemoveAt(stage.Files.Count - 1);
            stage.Comes(second);
            stage.Loses(gone: 7, Held(7), Held(8), isLowerThere ? Held(9) : Held(10), Held(11));

            await ShouldSayAsync(reader, GapReason.LivePositionMissing, last: 6, next: 8);
            await ShouldGiveAsync(reader, ReadOrigin.Live, isLowerThere ? [8, 9] : [8]);
            if (isLowerThere)
            {
                await ShouldTellAsync(reader, ReadOrigin.Live, last: 9, 11);
                return;
            }
            await ShouldTellAsync(reader, ReadOrigin.Live, last: 8, 10, 11);
        });
    }

    /// <summary>The read remembers the files' event 9, which has no time, and the hub's sound 8. The files go past both in one step. The error is for the first of the two.</summary>
    [Fact]
    public async Task ReadAsync_TheFilesPassASoundEventAndOneWithoutATime_OneItemTellsOfBoth()
    {
        Stage stage = new();
        await stage.FromThreeOnAsync(async reader =>
        {
            stage.Comes("9-t");
            stage.Loses(gone: 5, Held(4), Held(5), Held(6));
            await ShouldSayAsync(reader, GapReason.LivePositionMissing, last: 3, next: 6);
            await ShouldGiveAsync(reader, ReadOrigin.Live, 6);

            stage.Files.RemoveAt(stage.Files.Count - 1);
            stage.Comes("6 7 10");
            stage.Loses(gone: 7, Held(7), Held(8));

            await ShouldGoBackAsync(reader, 6);
            await ShouldGiveAsync(reader, ReadOrigin.Files, 7);
            await ShouldTellAsync(reader, ReadOrigin.Files, last: 7, 10);
        });
    }

    /// <summary>The read remembers the files' event 8. Then the hub loses 6, and the files lack 6 to 8. Their gap item goes from 6 to 9, so it covers 8.</summary>
    [Theory]
    [InlineData("8")]
    [InlineData("8-t")]
    public async Task ReadAsync_TheGapItemOfTheWayBackCoversARememberedEvent_GoesOn(string known)
    {
        Stage stage = new();
        await stage.FromThreeOnAsync(async reader =>
        {
            stage.Comes(known);
            stage.Loses(gone: 5, Held(4), Held(5), Held(6));
            await ShouldSayAsync(reader, GapReason.LivePositionMissing, last: 3, next: 6);
            await ShouldGiveAsync(reader, ReadOrigin.Live, 6);

            stage.Files.RemoveAt(stage.Files.Count - 1);
            stage.Comes("9 10");
            stage.Loses(gone: 9, Held(7), Held(9), Held(10));

            await ShouldGoBackAsync(reader, 6);
            await ShouldSayAsync(reader, GapReason.FilesPositionMissing, last: 6, next: 9);
            await ShouldGiveAsync(reader, ReadOrigin.Files, 9, 10);
        });
    }

    /// <summary>
    /// The hub has lost all that it had, and shows no next event. The files' 7 is known, but they can't go on with it. The hub's gap item names no next event, so it covers all up to the one that comes. A 7 behind
    /// that stays known.
    /// </summary>
    [Theory]
    [InlineData("!Damaged", "7", 6)]
    [InlineData("!InArchiveTier", "7", 6)]
    [InlineData(null, "7-o", 6)]
    [InlineData(null, "7-t", 6)]
    [InlineData("!Damaged", "7", 8)]
    [InlineData(null, "7-t", 8)]
    public async Task ReadAsync_TheHubHasShownNoNextEvent_TheFilesEventIsRemembered(
        string? inFront,
        string sketch,
        long firstOfHub
    )
    {
        Stage stage = new();
        await stage.FromThreeOnAsync(async reader =>
        {
            if (inFront is not null)
            {
                stage.Comes(inFront);
            }
            stage.Comes(sketch);
            Task<PartitionItem> asked = reader.ReadAsync().AsTask();
            await stage.LosesAllAsync(asked, 5, Held(4), Held(5));
            (await SignInStage.SoonAsync(asked)).ShouldBe(PartitionItem.Gap, $"{reader.Failure}");
            reader.Gap.ShouldBe(new Gap(GapReason.LivePositionMissing, Position(3), NextFound: null));

            stage.Hub.Partition().Arrive(Held(firstOfHub));
            await ShouldGiveAsync(reader, ReadOrigin.Live, firstOfHub);
            stage.Hub.Partition().Arrive(Held(9));
            if (firstOfHub > 7)
            {
                await ShouldGiveAsync(reader, ReadOrigin.Live, 9);
                return;
            }
            await ShouldTellAsync(reader, ReadOrigin.Live, last: 6, 9);
        });
    }

    /// <summary>
    /// The link is open, and the hub's next event is behind a jump, so the hub says that the last one is gone. The files have another event under that next number. The error names the event behind the jump,
    /// whether another one has come with it or not.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReadAsync_AJumpShowsTheLossAndTheFilesHaveAnotherEvent_NamesTheOneBehindTheJump(bool hasMore)
    {
        Stage stage = new();
        await stage.FromThreeOnAsync(async reader =>
        {
            stage.Comes("6@6001");
            HeldEvent[] come = hasMore ? [Held(4), Held(5), Held(6), Held(7)] : [Held(4), Held(5), Held(6)];
            stage.Hub.Partition().ArriveAndAgeOut(5, come);

            await ShouldSayAsync(reader, GapReason.PositionMismatch, last: 3, next: null);
            HistoriesDiffer two = (await ShouldFailAsync(reader)).Histories.ShouldNotBeNull();
            two.Found.ShouldBe(new Reference(Position(6), FileSketch.OffsetOf("6")));
        });
    }

    /// <summary>A file can't be read, and behind it is an event without a time. The hub's gap item tells of all in front of 6, so an event there ends nothing. One behind 6 does.</summary>
    [Theory]
    [InlineData("!Damaged", "5-t", false)]
    [InlineData("!Damaged", "7-t", true)]
    [InlineData("!InArchiveTier", "7-t", true)]
    public async Task ReadAsync_AFileInFrontOfTheEventWithoutATimeCannotBeRead_OnlyOneBehindTheHubsCounts(
        string inFront,
        string sketch,
        bool isMissed
    )
    {
        Stage stage = new();
        await stage.FromThreeOnAsync(async reader =>
        {
            stage.Comes(inFront);
            stage.Comes(sketch);
            stage.Loses(gone: 5, Held(4), Held(5), Held(6), Held(8));

            await ShouldSayAsync(reader, GapReason.LivePositionMissing, last: 3, next: 6);
            await ShouldGiveAsync(reader, ReadOrigin.Live, 6);
            if (isMissed)
            {
                await ShouldTellAsync(reader, ReadOrigin.Live, last: 6, 8);
                return;
            }
            await ShouldGiveAsync(reader, ReadOrigin.Live, 8);
        });
    }

    /// <summary>
    /// The same with a sound event behind the file. One behind 6 is remembered, and settled if the hub has it.
    /// </summary>
    [Theory]
    [InlineData("!Damaged", "5", false)]
    [InlineData("!Damaged", "7", true)]
    [InlineData("!Damaged", "7-o", true)]
    [InlineData("!Damaged", "8", false)]
    [InlineData("!InArchiveTier", "5", false)]
    [InlineData("!InArchiveTier", "7", true)]
    [InlineData("!InArchiveTier", "7-o", true)]
    public async Task ReadAsync_AFileInFrontOfTheNextEventCannotBeRead_OnlyOneBehindTheHubsCounts(
        string inFront,
        string sketch,
        bool isMissed
    )
    {
        Stage stage = new();
        await stage.FromThreeOnAsync(async reader =>
        {
            stage.Comes(inFront);
            stage.Comes(sketch);
            stage.Loses(gone: 5, Held(4), Held(5), Held(6), Held(8));

            await ShouldSayAsync(reader, GapReason.LivePositionMissing, last: 3, next: 6);
            await ShouldGiveAsync(reader, ReadOrigin.Live, 6);
            if (isMissed)
            {
                await ShouldTellAsync(reader, ReadOrigin.Live, last: 6, 8);
                return;
            }
            await ShouldGiveAsync(reader, ReadOrigin.Live, 8);
        });
    }

    /// <summary>
    /// The read has gone on live, and remembers the files' event 8, which has no time. Then the hub loses 6, and the files hold it. By now, the file with 8 is gone. If another one has that number, all is well.
    /// If not, the files go past it, and the read ends with their error from before.
    /// </summary>
    [Theory]
    [InlineData("6 7 8 9", false)]
    [InlineData("6 7 9", true)]
    public async Task ReadAsync_TheReadGoesBackWithAnEventOfTheFilesInMind_StillRemembersIt(string sketch, bool isGone)
    {
        Stage stage = new();
        await stage.FromThreeOnAsync(async reader =>
        {
            stage.Comes("8-t");
            stage.Loses(gone: 5, Held(4), Held(5), Held(6));
            await ShouldSayAsync(reader, GapReason.LivePositionMissing, last: 3, next: 6);
            await ShouldGiveAsync(reader, ReadOrigin.Live, 6);

            stage.Files.RemoveAt(stage.Files.Count - 1);
            stage.Comes(sketch);
            stage.Loses(gone: 8, Held(7), Held(9), Held(10));

            await ShouldGoBackAsync(reader, 6);
            if (isGone)
            {
                await ShouldGiveAsync(reader, ReadOrigin.Files, 7);
                await ShouldTellAsync(reader, ReadOrigin.Files, last: 7, 9);
                return;
            }
            await ShouldGiveAsync(reader, ReadOrigin.Files, 7, 8, 9);
            await ShouldSwitchAsync(reader, 9);
            await ShouldGiveAsync(reader, ReadOrigin.Live, 10);
        });
    }

    /// <summary>Hub and files have each shown an event without a time. The read remembers both, and ends at the first one that it goes past.</summary>
    [Theory]
    [InlineData("8-t", 9, "6 7 9 10", 9)]
    [InlineData("8-t", 9, "6 7 8 10", 10)]
    [InlineData("9-t", 8, "6 7 9 10", 9)]
    [InlineData("9-t", 8, "6 7 8 10", 10)]
    public async Task ReadAsync_BothOriginsHaveShownAnEventWithoutATime_TellsOfTheOneThatIsMissing(
        string inFiles,
        long inHub,
        string sketch,
        long next
    )
    {
        Stage stage = new();
        await stage.FromThreeOnAsync(async reader =>
        {
            stage.Comes(inFiles);
            stage.Loses(gone: 5, Held(4), Held(5), Held(6));
            await ShouldSayAsync(reader, GapReason.LivePositionMissing, last: 3, next: 6);
            await ShouldGiveAsync(reader, ReadOrigin.Live, 6);

            stage.Files.RemoveAt(stage.Files.Count - 1);
            stage.Comes(sketch);
            stage.Loses(gone: 7, Held(7), UnusableFirstEventTests.Lacking(UnusableFirstEventTests.Lack.Time, inHub));

            await ShouldGoBackAsync(reader, 6);
            await ShouldGiveAsync(reader, ReadOrigin.Files, next == 9 ? [7] : [7, 8]);
            await ShouldTellAsync(reader, ReadOrigin.Files, last: next == 9 ? 7 : 8, next == 9 ? [9, 10] : [10]);
        });
    }

    /// <summary>
    /// The files hold the last event at the end of one file, and the next file begins behind a hole. The gap item between the two is no word about the last event. It covers what the reader remembers in front of
    /// 9. If the hub's next event comes before 9, the read stays there.
    /// </summary>
    [Theory]
    [InlineData("8", 10, true)]
    [InlineData("8-t", 10, true)]
    [InlineData("8", 7, false)]
    public async Task ReadAsync_AHoleIsBehindTheLastEventInTheFiles_IsComparedByWhatFollows(
        string known,
        long inHub,
        bool goesBack
    )
    {
        Stage stage = new();
        await stage.FromThreeOnAsync(async reader =>
        {
            stage.Comes(known);
            stage.Loses(gone: 5, Held(4), Held(5), Held(6));
            await ShouldSayAsync(reader, GapReason.LivePositionMissing, last: 3, next: 6);
            await ShouldGiveAsync(reader, ReadOrigin.Live, 6);

            stage.Files.RemoveAt(stage.Files.Count - 1);
            stage.Comes("6");
            stage.Comes("9 10");
            stage.Loses(gone: 6, Held(inHub));

            if (!goesBack)
            {
                await ShouldSayAsync(reader, GapReason.LivePositionMissing, last: 6, next: 7);
                await ShouldGiveAsync(reader, ReadOrigin.Live, 7);
                return;
            }
            await ShouldGoBackAsync(reader, 6);
            (await reader.ReadAsync()).ShouldBe(PartitionItem.Gap, $"{reader.Failure}");
            (reader.Gap.LastKnown, reader.Gap.NextFound).ShouldBe((Position(6), Position(9)));
            await ShouldGiveAsync(reader, ReadOrigin.Files, 9, 10);
        });
    }

    /// <summary>
    /// The files have another event under the hub's next number. If the hub's one can't be read, but says which event it is, that is a mismatch too. Without a usable offset it is none, and its own error comes.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ReadAsync_TheHubsOtherEventUnderOneNumberIsBroken_IsAMismatchOnlyWithAllThreeFields(
        bool hasOffset
    )
    {
        Stage stage = new();
        await stage.FromThreeOnAsync(async reader =>
        {
            stage.Comes("6@6001");
            stage.Loses(
                gone: 5,
                Held(4),
                Held(5),
                hasOffset
                    ? PartitionReaderTests.Unreadable(6)
                    : UnusableFirstEventTests.Lacking(UnusableFirstEventTests.Lack.Offset, 6)
            );

            if (hasOffset)
            {
                await ShouldSayAsync(reader, GapReason.PositionMismatch, last: 3, next: null);
                HistoriesDiffer two = (await ShouldFailAsync(reader)).Histories.ShouldNotBeNull();
                two.Found.ShouldBe(new Reference(Position(6), FileSketch.OffsetOf("6")));
                return;
            }
            await ShouldSayAsync(reader, GapReason.LivePositionMissing, last: 3, next: 6);
            (await ShouldFailAsync(reader)).Hub.ShouldNotBeNull().Error.ShouldNotBeNull();
        });
    }

    /// <summary>
    /// The hub was asked in a silence, and event 4 came before its answer. Then the hub loses that event, and the question fails after all while the read looks into the files. That goes before the way to the
    /// files, and takes the place of the error behind a mismatch. The item for that comes first (decision 0183).
    /// </summary>
    [Theory]
    [InlineData("4 5", false, true)]
    // The hub's next event has an error of its own, which would only be remembered on the way to the files.
    [InlineData("4 5", false, false)]
    [InlineData("4@4001", true, true)]
    [InlineData("7@7001", true, true)]
    // The files have another event under the number of the hub's next one, without an offset that can be used. Their error would end the read.
    [InlineData("7@7001-o", false, true)]
    public async Task ReadAsync_AQuestionFailsDuringTheLook_EndsWithThatInsteadOfLeavingTheHub(
        string sketch,
        bool isMismatch,
        bool hasTime
    )
    {
        RangeReply reply = SilenceTests.EndsTheRead("the strategy throws");
        await FailInTheLookAsync(sketch, hasTime, reply, async reader =>
        {
            if (isMismatch)
            {
                await ShouldSayAsync(reader, GapReason.PositionMismatch, last: 4, next: null);
            }
            (await ShouldFailAsync(reader)).ShouldBe(
                new PartitionFailure
                {
                    Hub = LiveFailure.Of(reply) with { LastSequenceNumber = 4 },
                    LastSequenceNumber = 4,
                }
            );
        });
    }

    /// <summary>The same, but the files have nothing that comes next. So the read stays live, and the hub's reader says it in its turn, behind the gap item and the good event.</summary>
    [Fact]
    public async Task ReadAsync_AQuestionFailsDuringTheLookAndTheReadStaysLive_EndsBehindTheNextEvent()
    {
        RangeReply reply = SilenceTests.EndsTheRead("the strategy throws");
        await FailInTheLookAsync("7", hasTime: true, reply, async reader =>
        {
            await ShouldSayAsync(reader, GapReason.LivePositionMissing, last: 4, next: 7);
            await ShouldGiveAsync(reader, ReadOrigin.Live, 7);
            (await ShouldFailAsync(reader)).Hub.ShouldBe(LiveFailure.Of(reply) with { LastSequenceNumber = 7 });
        });
    }

    private static async Task FailInTheLookAsync(
        string sketch,
        bool hasTime,
        RangeReply reply,
        Func<PartitionReader, Task> play
    )
    {
        SilenceTests.HeldQuestion question = new();
        Stage stage = new() { Question = question };
        bool hasFailed = false;
        await stage.FromThreeOnAsync(async reader =>
        {
            await FallSilentAndGiveFourAsync(stage, question, reader);
            stage.Comes(sketch);
            HeldEvent next = hasTime ? Held(7) : UnusableFirstEventTests.Lacking(UnusableFirstEventTests.Lack.Time, 7);
            stage.Loses(gone: 6, Held(5), Held(6), next);
            stage.Before = _ =>
            {
                if (!hasFailed)
                {
                    hasFailed = true;
                    question.Reply(reply);
                }
                return Task.CompletedTask;
            };
            await play(reader);
        });
        hasFailed.ShouldBeTrue("the files were never looked at");
    }

    /// <summary>The read asks in a silence. Event 4 comes, and the reply doesn't.</summary>
    private static async Task FallSilentAndGiveFourAsync(
        Stage stage,
        SilenceTests.HeldQuestion question,
        PartitionReader reader
    )
    {
        Task<PartitionItem> asked = reader.ReadAsync().AsTask();
        for (int steps = 0; question.Asked == 0; steps++)
        {
            steps.ShouldBeLessThan(20, "the hub is never asked");
            TimeSpan? next = null;
            await SignInStage.UntilAsync(() => question.Asked > 0 || (next = stage.Clock.Next) is not null);
            if (question.Asked == 0)
            {
                stage.Clock.Advance(next.GetValueOrDefault());
            }
        }
        stage.Hub.Partition().Arrive(Held(4));
        (await SignInStage.SoonAsync(asked)).ShouldBe(PartitionItem.Events, $"{reader.Failure}");
        reader.Events.ShouldHaveSingleItem().SequenceNumber.ShouldBe(4);
    }
}
