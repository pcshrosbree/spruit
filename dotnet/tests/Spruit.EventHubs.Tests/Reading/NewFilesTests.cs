using System.Globalization;
using Shouldly;
using Spruit.EventHubs.Capture;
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

#pragma warning disable VSTHRD003 // The tests start the read, do something else meanwhile, and wait for it only then.

namespace Spruit.EventHubs.Tests.Reading;

/// <summary>What a read from files and hub does once the files have run out: it lists them again, asks the hub, and waits (ITEM-12, ITEM-18).</summary>
public sealed class NewFilesTests
{
    /// <summary>So finely a test moves the clock. Each time of <see cref="StoredPartition.Wait"/> is a multiple of it.</summary>
    private static readonly TimeSpan s_step = TimeSpan.FromSeconds(0.25);

    private static WaitTimes Wait => StoredPartition.Wait;

    /// <summary>Several hubs, one after the other: each opening goes to the next one, and all others to the last.</summary>
    private sealed class HubsInTurn(params HubStandIn[] hubs) : IHubConnector
    {
        public int Openings { get; private set; }

        /// <summary>Comes in place of what the hub does. Null for that.</summary>
        public Func<CancellationToken, Task<HubOpening>>? Instead { get; set; }

        public Task<HubOpening> OpenAsync(ReceiverRequest request, CancellationToken stop)
        {
            HubStandIn hub = hubs[Math.Min(Openings++, hubs.Length - 1)];
            return Instead is { } other ? other(stop) : hub.OpenAsync(request, stop);
        }

        public int OpenCalls => hubs.Sum(hub => hub.OpenCalls);

        public int OpenReceivers => hubs.Sum(hub => hub.OpenReceivers);
    }

    /// <summary>A read, its files, its hub and its clock.</summary>
    private sealed class Stage : IDisposable
    {
        private readonly CancellationTokenSource _program = CancellationTokenSource.CreateLinkedTokenSource(
            TestContext.Current.CancellationToken
        );
        private readonly HubsInTurn _hubs;
        private PartitionReader? _reader;
        private StoredEntry? _breaking;
        private bool _hasBroken;

        public Stage(string[] files, params HubStandIn[] hubs)
        {
            Files = [.. EntriesOf(files)];
            _hubs = new HubsInTurn(hubs);
        }

        /// <summary>What the listing has. A test changes it only while the reader asks for nothing.</summary>
        public List<StoredEntry> Files { get; }

        public SetClock Clock { get; } = new();

        /// <summary>So often the files have been listed.</summary>
        public int Listings { get; private set; }

        /// <summary>Comes before the server's answer to a listing. What it gives takes its place.</summary>
        public Func<ServerAnswer?>? AtListing { get; set; }

        /// <summary>A live read has lost its place, and looks for it in the files. Its receiver stays open meanwhile.</summary>
        public bool MayLook { get; set; }

        public WaitTimes? Times { get; init; }

        public Start Start { get; init; } = new Start.Earliest();

        /// <summary>The program's, for the hub. Null for one try.</summary>
        public IRetryStrategy? ForTheHub { get; init; }

        /// <summary>So long the hub is tried. Null for no limit.</summary>
        public TimeSpan? HubTimeout { get; init; }

        /// <summary>
        /// The answer with a file that <see cref="Comes"/> breaks off behind its last block, and the program's strategy for storage throws this as it hears of that. Null if the answer is whole.
        /// </summary>
        public Exception? Mistake { get; init; }

        /// <summary>Comes in place of an opening of the hub.</summary>
        public Func<CancellationToken, Task<HubOpening>>? InsteadOfOpening
        {
            set => _hubs.Instead = value;
        }

        /// <summary>Says how far the hub's partition goes. A test that lets the numbers jump gives the answers.</summary>
        public ScriptedQuestion Question { get; } = new();

        /// <summary>Takes the place of <see cref="Question"/>, if a test holds the reply back.</summary>
        public SilenceTests.HeldQuestion? Held { get; init; }

        private int Asked => Held?.Asked ?? Question.Asked;

        public PartitionReader Reader => _reader.ShouldNotBeNull();

        /// <summary>So often the hub has been asked, the look before the first event included.</summary>
        public int Openings => _hubs.Openings;

        public void Dispose() => _program.Dispose();

        public void Cancel() => _program.Cancel();

        public Task CancelAsync() => _program.CancelAsync();

        public async Task PlayAsync(Func<Task> play)
        {
            PartitionRead how = new()
            {
                Stop = _program.Token,
                Wait = Times,
                Start = Start,
                HubQuestion = Held ?? (IHubQuestion)Question,
                HubStrategy = ForTheHub,
                HubTimeout = HubTimeout,
                Strategy = new CountedTries { InEnded = _ => ThrowIfBroken() },
                Answer = (name, request) =>
                {
                    if (_breaking is { } file && file.IsNamed(name))
                    {
                        _hasBroken = true;
                        return StrategyInTheFilesTests.BreakOff(file.Bytes, request);
                    }
                    if (request.Query("comp") is not "list" || request.Query("marker") is not null)
                    {
                        return null;
                    }
                    Listings++;
                    // Otherwise one origin is open at a time.
                    return _hubs.OpenReceivers > 0 && !MayLook
                        ? throw new InvalidOperationException("A receiver is open.")
                        : AtListing?.Invoke();
                },
            };
            await StoredPartition.JoinAsync(Files, how, _hubs, most: 100, Clock, async (reader, _) =>
            {
                _reader = reader;
                try
                {
                    await play();
                }
                finally
                {
                    // Nothing goes on behind a test that has failed.
                    await CancelAsync();
                    Reader.Close();
                }
            });
            _hubs.OpenReceivers.ShouldBe(0);
        }

        private void ThrowIfBroken()
        {
            if (_hasBroken && Mistake is { } mistake)
            {
                _hasBroken = false;
                throw mistake;
            }
        }

        /// <summary>One more file is there, at this place among all.</summary>
        public void Comes(int place, string sketch)
        {
            byte[] bytes = FileSketch.Of(sketch).InAList(place).Bytes.ToArray();
            string name = StoredPartition.NameAt(place);
            StoredEntry file = new(name, Mistake is null ? bytes : StrategyInTheFilesTests.WithMore(bytes));
            _breaking = Mistake is null ? null : file;
            Files.Add(file);
        }

        /// <summary>Asks for the next item, and waits until the read has it or can't go on without the clock.</summary>
        public async Task<Task<PartitionItem>> AskAsync()
        {
            Task<PartitionItem> asked = Reader.ReadAsync().AsTask();
            await RestAsync(asked);
            return asked;
        }

        public Task RestAsync(Task asked) =>
            SignInStage.UntilAsync(() =>
                SwitchCaseTests.WaitsInTheFiles(Clock) || _hubs.OpenCalls == 1 || asked.IsCompleted
            );

        /// <summary>Lets time go by in small steps. After each, the read has done what was due.</summary>
        public async Task PassAsync(Task asked, TimeSpan time)
        {
            for (TimeSpan gone = TimeSpan.Zero; gone < time; gone += s_step)
            {
                asked.IsCompleted.ShouldBeFalse($"after {gone}");
                Clock.Advance(s_step);
                await RestAsync(asked);
            }
        }

        /// <summary>The next listing. The item that it brings has to be of this kind.</summary>
        public async Task ShouldBringAsync(Task<PartitionItem> asked, PartitionItem item)
        {
            // Part of the time to the next listing can be over.
            for (TimeSpan gone = TimeSpan.Zero; gone < Wait.BetweenLists && !asked.IsCompleted; gone += s_step)
            {
                await PassAsync(asked, s_step);
            }
            (await SignInStage.SoonAsync(asked)).ShouldBe(item, $"{Reader.Failure}");
        }

        public void ShouldHave(ReadOrigin origin, params long[] numbers) =>
            (Reader.Origin, string.Join(' ', Reader.Events.Select(one => one.SequenceNumber))).ShouldBe(
                (origin, string.Join(' ', numbers))
            );

        /// <summary>The live read hears nothing for the silence time, and asks.</summary>
        public async Task LiveFallsSilentAsync(Task asked)
        {
            // The clock goes in steps until the silence is over. Then it stands still: the question has a limit of its own, which begins just before the hub is asked. That limit is known by
            // its end, so no step ends at a moment from which another timer has just as long to go.
            bool HasLimitFrom(TimeSpan ahead) =>
                Clock.WaitsFor(TimeSpan.FromTicks(Clock.GetTimestamp()) + ahead + StoredPartition.AnswerTime);
            bool IsQuestionUnderWay() => HasLimitFrom(TimeSpan.Zero);
            for (int steps = 0; Asked == 0 && !asked.IsCompleted; steps++)
            {
                steps.ShouldBeLessThan(200, "the hub is never asked");
                await SignInStage.UntilAsync(() =>
                    Asked == 1 || asked.IsCompleted || (Clock.Waiting > 0 && !IsQuestionUnderWay())
                );
                if (Asked == 0 && !IsQuestionUnderWay())
                {
                    TimeSpan step = TimeSpan.FromSeconds(1.5);
                    while (HasLimitFrom(step))
                    {
                        step += TimeSpan.FromTicks(1);
                    }
                    Clock.Advance(step);
                }
            }
        }

        /// <summary>The same, and the hub names a newest event that it no longer has, so a new receiver brings nothing either.</summary>
        public async Task LiveIsSilentAsync(Task asked, long newest)
        {
            await LiveFallsSilentAsync(asked);
            int opened = Openings;
            HubNames(oldest: newest, newest);
            // The opening itself has a limit too. The clock stands still until the receiver is there, and waits for its first event.
            await SignInStage.UntilAsync(() =>
                (
                    Openings > opened
                    && _hubs.OpenReceivers == 1
                    && Clock.WaitsFor(TimeSpan.FromTicks(Clock.GetTimestamp()) + StoredPartition.AnswerTime)
                ) || asked.IsCompleted
            );
            Clock.Advance(StoredPartition.AnswerTime);
        }

        public void HubNames(long oldest, long newest, int times = 1)
        {
            PartitionRange range = new(oldest, newest, FileSketch.OffsetOf($"{newest}"), Position(newest).EnqueuedTime);
            for (int i = 0; i < times; i++)
            {
                Question.Answer(new RangeReply(QuestionWay.Https, new RangeAnswer(range)));
            }
        }

        public async Task ShouldGiveGapAsync(GapReason reason, long last, long next)
        {
            (await Reader.ReadAsync()).ShouldBe(PartitionItem.Gap);
            Reader.Gap.ShouldBe(new Gap(reason, Position(last), Position(next)));
        }

        /// <summary>The read goes live although it has waited in vain.</summary>
        public void ShouldBeStalledAt(long last) =>
            Reader.ModeChange.ShouldBe(
                new ModeChange(ReadOrigin.Files, ReadOrigin.Live, ModeChangeReason.FilesStalled, last)
            );
    }

    private static EventPosition Position(long number, long later = 0) => JoinedStartTests.Position(number, later);

    /// <summary>It has had these events, and has none of them any more.</summary>
    private static HubStandIn EmptyHub(params HeldEvent[] had)
    {
        HubStandIn hub = HubWith(had);
        hub.Partition().AgeOut(had[^1].Number);
        return hub;
    }

    [Fact]
    public async Task ReadAsync_AFileCameDuringTheRead_IsReadBeforeTheHubIsAsked()
    {
        using Stage stage = new(["1 2"], HubWith(Held(2), Held(3), Held(4)));

        await stage.PlayAsync(async () =>
        {
            await ShouldGiveAsync(stage.Reader, ReadOrigin.Files, 1, 2);
            stage.Comes(1, "3");
            await ShouldGiveAsync(stage.Reader, ReadOrigin.Files, 3);
            // The look before the first event was the only one.
            stage.Openings.ShouldBe(1);
            await ShouldSwitchAsync(stage.Reader, 3);
            await ShouldGiveAsync(stage.Reader, ReadOrigin.Live, 4);
        });

        stage.Listings.ShouldBe(3);
    }

    /// <summary>The hub has removed the last event, and nothing has come since. The check has a limit, and the read goes on with the next file.</summary>
    [Fact]
    public async Task ReadAsync_TheHubSaysNothing_GoesBackToTheFiles()
    {
        HubStandIn hub = HubWith(Held(1), Held(2));
        using Stage stage = new(["1 2"], hub);
        stage.HubNames(2, 2);

        await stage.PlayAsync(async () =>
        {
            await ShouldGiveAsync(stage.Reader, ReadOrigin.Files, 1, 2);
            hub.Partition().AgeOut(2);
            Task<PartitionItem> asked = await stage.AskAsync();
            stage.Clock.Advance(StoredPartition.AnswerTime - TimeSpan.FromTicks(1));
            hub.OpenCalls.ShouldBe(1);
            stage.Clock.Advance(TimeSpan.FromTicks(1));
            await SignInStage.UntilAsync(() => SwitchCaseTests.WaitsInTheFiles(stage.Clock) || asked.IsCompleted);
            (asked.IsCompleted, hub.OpenReceivers).ShouldBe((false, 0));
            stage.Comes(1, "3");
            await stage.ShouldBringAsync(asked, PartitionItem.Events);
            stage.ShouldHave(ReadOrigin.Files, 3);
        });
    }

    /// <summary>The hub's answers name these numbers as the newest, one after the other. Its oldest number stays at 4.</summary>
    private static void HubNames(Stage stage, params long[] newest)
    {
        foreach (HeldEvent last in newest.Select(static number => Held(number)))
        {
            PartitionRange range = new(4, last.Number, last.Offset, last.Time);
            stage.Question.Answer(new RangeReply(QuestionWay.Https, new RangeAnswer(range)));
        }
    }

    /// <summary>
    /// Before the first event, the hub has named 8. The first check finds nothing, and its receiver is closed. By the second one, 8 has gone, and the hub's oldest number still lags. What
    /// the hub said before the first check still counts, although that one found nothing.
    /// </summary>
    [Fact]
    public async Task ReadAsync_ACheckInVainLiesBetween_StillKnowsWhatTheHubHasNamed()
    {
        using Stage stage = new(
            ["3 7"],
            HubWith(Held(4), Held(7)),
            EmptyHub(Held(4), Held(7)),
            HubWith(Held(4), Held(7), Held(9))
        )
        {
            Start = new Start.AtNumber(5),
        };
        HubNames(stage, 8, 8, 9);

        await stage.PlayAsync(async () =>
        {
            await ShouldGiveAsync(stage.Reader, ReadOrigin.Files, 7);
            Task<PartitionItem> asked = await stage.AskAsync();
            await stage.PassAsync(asked, StoredPartition.AnswerTime);
            stage.Openings.ShouldBe(2);
            await stage.PassAsync(asked, Wait.BetweenChecks);
            (await SignInStage.SoonAsync(asked)).ShouldBe(PartitionItem.ModeChange, $"{stage.Reader.Failure}");
            stage.Openings.ShouldBe(3);
            await stage.ShouldGiveGapAsync(GapReason.KnownEventMissing, last: 7, next: 9);
            await ShouldGiveAsync(stage.Reader, ReadOrigin.Live, 9);
        });
    }

    /// <summary>The interval runs from the end of the check. The hub answers the question behind that at once.</summary>
    [Fact]
    public async Task ReadAsync_TheCheckIntervalIsNotOver_DoesNotAskTheHub()
    {
        using Stage stage = new(["1 2"], HubWith(Held(1), Held(2)), EmptyHub(Held(1), Held(2)));
        stage.HubNames(2, 2);

        await stage.PlayAsync(async () =>
        {
            await ShouldGiveAsync(stage.Reader, ReadOrigin.Files, 1, 2);
            Task<PartitionItem> asked = await stage.AskAsync();
            await stage.PassAsync(asked, StoredPartition.AnswerTime);
            await stage.PassAsync(asked, Wait.BetweenChecks - s_step);
            stage.Openings.ShouldBe(2);
            await stage.PassAsync(asked, s_step);
            stage.Openings.ShouldBe(3);
        });
    }

    /// <summary>
    /// The hub disagrees, so one gap item comes, and the read stays in the files. A second check that finds the same says nothing more. Once a file has an event that the
    /// hub has too, the read goes live.
    /// </summary>
    [Fact]
    public async Task ReadAsync_TheHubHasAnotherEvent_GivesOneGapItemAndStaysInTheFiles()
    {
        using Stage stage = new(["1 2"], HubWith(Held(1), Held(2, later: 5), Held(3), Held(4)));
        stage.HubNames(1, 4, times: 2);

        await stage.PlayAsync(async () =>
        {
            await ShouldGiveAsync(stage.Reader, ReadOrigin.Files, 1, 2);
            (await stage.Reader.ReadAsync()).ShouldBe(PartitionItem.Gap);
            stage.Reader.Gap.ShouldBe(new Gap(GapReason.PositionMismatch, Position(2), NextFound: null));
            Task<PartitionItem> asked = await stage.AskAsync();
            stage.Openings.ShouldBe(2);
            await stage.PassAsync(asked, Wait.BetweenChecks);
            stage.Openings.ShouldBe(3);
            stage.Comes(1, "3");
            await stage.ShouldBringAsync(asked, PartitionItem.Events);
            stage.ShouldHave(ReadOrigin.Files, 3);
            // The interval still runs. The listing had to rest behind the check, and so much of the interval is over.
            asked = await stage.AskAsync();
            await stage.PassAsync(asked, Wait.BetweenChecks - Wait.BetweenLists);
            (await SignInStage.SoonAsync(asked)).ShouldBe(PartitionItem.ModeChange);
            stage.Reader.ModeChange.Reason.ShouldBe(ModeChangeReason.CaughtUp);
            await ShouldGiveAsync(stage.Reader, ReadOrigin.Live, 4);
        });
    }

    [Fact]
    public async Task ReadAsync_AFileBringsTheRememberedEvent_ChecksAgainAndGoesLive()
    {
        using Stage stage = new(["1 2 3"], HubWith(Held(5), Held(6)));

        await stage.PlayAsync(async () =>
        {
            await ShouldGiveAsync(stage.Reader, ReadOrigin.Files, 1, 2, 3);
            Task<PartitionItem> asked = await stage.AskAsync();
            stage.Comes(1, "4 5");
            await stage.ShouldBringAsync(asked, PartitionItem.Events);
            stage.ShouldHave(ReadOrigin.Files, 4, 5);
            await ShouldSwitchAsync(stage.Reader, 5);
            await ShouldGiveAsync(stage.Reader, ReadOrigin.Live, 6);
        });
    }

    /// <summary>One gap item for the break, with the reason that says more. The break is told with it, so the event is remembered no longer.</summary>
    [Fact]
    public async Task ReadAsync_AFileBeginsBehindTheRememberedEvent_GivesOneGapItem()
    {
        using Stage stage = new(["1 2 3"], HubWith(Held(5), Held(6), Held(7)));

        await stage.PlayAsync(async () =>
        {
            await ShouldGiveAsync(stage.Reader, ReadOrigin.Files, 1, 2, 3);
            Task<PartitionItem> asked = await stage.AskAsync();
            stage.Comes(1, "6");
            await stage.ShouldBringAsync(asked, PartitionItem.Gap);
            stage.Reader.Gap.ShouldBe(new Gap(GapReason.KnownEventMissing, Position(3), Position(6)));
            await ShouldGiveAsync(stage.Reader, ReadOrigin.Files, 6);
            await ShouldSwitchAsync(stage.Reader, 6);
            await ShouldGiveAsync(stage.Reader, ReadOrigin.Live, 7);
        });
    }

    /// <summary>Nothing of the batch that lacks it comes out. The hub had it only at the check, so nothing but the check can have said so.</summary>
    [Theory]
    [InlineData("4 6")]
    [InlineData("4 | 6")]
    public async Task ReadAsync_TheRememberedEventIsMissingInAFile_SaysSoInFrontOfTheNextOne(string sketch)
    {
        using Stage stage = new(["1 2 3"], HubWith(Held(1), Held(2)), HubWith(Held(5), Held(6)));

        await stage.PlayAsync(async () =>
        {
            await ShouldGiveAsync(stage.Reader, ReadOrigin.Files, 1, 2, 3);
            Task<PartitionItem> asked = await stage.AskAsync();
            stage.Comes(1, sketch);
            await stage.ShouldBringAsync(asked, PartitionItem.Events);
            stage.Reader.Events.ShouldHaveSingleItem().SequenceNumber.ShouldBe(4);
            await ShouldTellAsync(stage.Reader, ReadOrigin.Files, last: 4, 6);
        });
    }

    /// <summary>The look saw event 5. By the check, the hub had removed it, and began with 6. Each of the two is still due. If both are missing, the error names the first.</summary>
    [Theory]
    [InlineData("4 6", 6)]
    [InlineData("4 7", 7)]
    public async Task ReadAsync_TheHubHasRemovedWhatTheLookSaw_SaysSo(string sketch, long next)
    {
        HubStandIn hub = HubWith(Held(5), Held(6));
        using Stage stage = new(["1 2 3"], hub);

        await stage.PlayAsync(async () =>
        {
            await ShouldGiveAsync(stage.Reader, ReadOrigin.Files, 1, 2, 3);
            hub.Partition().AgeOut(5);
            Task<PartitionItem> asked = await stage.AskAsync();
            stage.Comes(1, sketch);
            await stage.ShouldBringAsync(asked, PartitionItem.Events);
            await ShouldTellAsync(stage.Reader, ReadOrigin.Files, last: 4, next);
        });
    }

    /// <summary>A hub that has had events 2 and 3, and has these now.</summary>
    private static HubStandIn HubFrom(params HeldEvent[] held)
    {
        HubStandIn hub = HubWith([Held(2), Held(3), .. held]);
        hub.Partition().AgeOut(3);
        return hub;
    }

    /// <summary>A read from the offset of event 2. The files have events 2 and 3. For the offset, the first hub gives its own first event, and each check finds that of the next hub.</summary>
    private static Stage FromAnOffset(params HubStandIn[] hubs) =>
        new(["1 2 3"], hubs) { Start = new Start.AtOffset(FileSketch.OffsetOf("2")) };

    /// <summary>
    /// The search met event 5 in the hub, and the check found another one: 6 if the hub had removed 5 by then, or 4. Each of the two is still due (decision 0172). The numbers in the
    /// file jump there, and nothing else would say so. If both are missing, the error names the first.
    /// </summary>
    [Theory]
    [InlineData(6, "4 6 7", 1)]
    [InlineData(6, "4 5 7", 2)]
    [InlineData(6, "4 7", 1)]
    [InlineData(4, "3 5", 1)]
    [InlineData(4, "3 6", 1)]
    public async Task ReadAsync_AFileLacksWhatTheSearchOrTheCheckFound_SaysSoInFrontOfTheNextOne(
        long found,
        string sketch,
        int inFront
    )
    {
        // For event 4, the files go to 2 only, so that the file with event 3 brings the jump inside it.
        bool isLower = found == 4;
        HubStandIn check = isLower ? HubFrom(Held(4), Held(5), Held(6)) : HubFrom(Held(6), Held(7));
        using Stage stage = new([isLower ? "1 2" : "1 2 3"], HubFrom(Held(5), Held(6)), check)
        {
            Start = new Start.AtOffset(FileSketch.OffsetOf("2")),
        };

        await stage.PlayAsync(async () =>
        {
            await ShouldGiveAsync(stage.Reader, ReadOrigin.Files, isLower ? [2] : [2, 3]);
            Task<PartitionItem> asked = await stage.AskAsync();
            stage.Openings.ShouldBe(2);
            stage.Comes(1, sketch);
            await stage.ShouldBringAsync(asked, PartitionItem.Events);
            long[] numbers = [.. sketch.Split(' ').Select(static one => long.Parse(one, CultureInfo.InvariantCulture))];
            stage.Reader.Events.Select(static one => one.SequenceNumber).ShouldBe(numbers[..inFront]);
            await ShouldTellAsync(stage.Reader, ReadOrigin.Files, numbers[inFront - 1], numbers[inFront..]);
        });
    }

    /// <summary>A new file begins behind what the search and the check found, also if that was the same event. One gap item covers all, and there is no second one.</summary>
    [Theory]
    [InlineData(5)]
    [InlineData(6)]
    public async Task ReadAsync_AFileBeginsBehindWhatSearchAndCheckFound_GivesOneGapItem(long found)
    {
        HeldEvent[] atTheCheck = found == 5 ? [Held(5), Held(6), Held(7)] : [Held(6), Held(7)];
        using Stage stage = FromAnOffset(HubFrom(Held(5), Held(6)), HubFrom(atTheCheck));

        await stage.PlayAsync(async () =>
        {
            await ShouldGiveAsync(stage.Reader, ReadOrigin.Files, 2, 3);
            Task<PartitionItem> asked = await stage.AskAsync();
            stage.Comes(1, "7");
            await stage.ShouldBringAsync(asked, PartitionItem.Gap);
            stage.Reader.Gap.ShouldBe(new Gap(GapReason.KnownEventMissing, Position(3), Position(7)));
            await ShouldGiveAsync(stage.Reader, ReadOrigin.Files, 7);
            await ShouldSwitchAsync(stage.Reader, 7);
        });
    }

    /// <summary>
    /// The search met event 5, and the check found 4. The file gives that one, and the next check finds 6. Event 5 is still due, so the gap item in front of 6 says that a known event is
    /// missing.
    /// </summary>
    [Fact]
    public async Task ReadAsync_ASecondCheckFindsALaterEvent_TheOneOfTheSearchStaysDue()
    {
        HubStandIn then = HubFrom(Held(4), Held(5), Held(6), Held(7));
        then.Partition().AgeOut(5);
        using Stage stage = FromAnOffset(HubFrom(Held(5), Held(6)), HubFrom(Held(4), Held(5)), then);

        await stage.PlayAsync(async () =>
        {
            await ShouldGiveAsync(stage.Reader, ReadOrigin.Files, 2, 3);
            Task<PartitionItem> asked = await stage.AskAsync();
            stage.Comes(1, "4");
            await stage.ShouldBringAsync(asked, PartitionItem.Events);
            asked = await stage.AskAsync();
            stage.Openings.ShouldBe(3);
            stage.Comes(2, "6 7");
            await stage.ShouldBringAsync(asked, PartitionItem.Gap);
            stage.Reader.Gap.ShouldBe(new Gap(GapReason.KnownEventMissing, Position(4), Position(6)));
            await ShouldGiveAsync(stage.Reader, ReadOrigin.Files, 6, 7);
        });
    }

    /// <summary>
    /// No file comes, so the read goes live with both still ahead: 5 of the search, and 4 or 6 of the check. The live read has to know of each in turn. It ends where the hub's events go
    /// past the first one that they lack.
    /// </summary>
    [Theory]
    [InlineData(6, "7", 3, 7)]
    [InlineData(6, "4 5 7", 5, 7)]
    [InlineData(4, "5", 3, 5)]
    [InlineData(4, "4 6", 4, 6)]
    public async Task ReadAsync_GoesLiveWithBothAhead_TellsOfTheOneThatTheHubLacks(
        long found,
        string live,
        long last,
        long next
    )
    {
        // The hub still has event 3, so nothing but what is remembered says that an event is missing.
        HubStandIn then = HubWith([
            Held(3),
            .. live.Split(' ').Select(static one => Held(long.Parse(one, CultureInfo.InvariantCulture))),
        ]);
        using Stage stage = FromAnOffset(
            HubFrom(Held(5), Held(6)),
            found == 4 ? HubFrom(Held(4), Held(5)) : HubFrom(Held(6), Held(7)),
            then
        );

        await stage.PlayAsync(async () =>
        {
            await ShouldGiveAsync(stage.Reader, ReadOrigin.Files, 2, 3);
            Task<PartitionItem> asked = await stage.AskAsync();
            await stage.PassAsync(asked, Wait.Silence);
            (await SignInStage.SoonAsync(asked)).ShouldBe(PartitionItem.ModeChange, $"{stage.Reader.Failure}");
            stage.ShouldBeStalledAt(3);
            if (last > 3)
            {
                await ShouldGiveAsync(stage.Reader, ReadOrigin.Live, last == 4 ? [4] : [4, 5]);
            }
            await ShouldTellAsync(stage.Reader, ReadOrigin.Live, last: last, next);
        });
    }

    /// <summary>
    /// The search met event 5, and the check found 7. The live read begins with 6. Its gap item covers event 5 alone, so 7 is still due, and the read ends in front of 8.
    /// </summary>
    [Fact]
    public async Task ReadAsync_AGapItemOfTheHubCoversOneOfTheTwo_TheOtherStaysDue()
    {
        HubStandIn then = HubFrom(Held(6), Held(8));
        using Stage stage = FromAnOffset(HubFrom(Held(5), Held(6)), HubFrom(Held(7), Held(8)), then);

        await stage.PlayAsync(async () =>
        {
            await ShouldGiveAsync(stage.Reader, ReadOrigin.Files, 2, 3);
            Task<PartitionItem> asked = await stage.AskAsync();
            await stage.PassAsync(asked, Wait.Silence);
            (await SignInStage.SoonAsync(asked)).ShouldBe(PartitionItem.ModeChange, $"{stage.Reader.Failure}");
            await stage.ShouldGiveGapAsync(GapReason.LivePositionMissing, 3, 6);
            await ShouldGiveAsync(stage.Reader, ReadOrigin.Live, 6);
            await ShouldTellAsync(stage.Reader, ReadOrigin.Live, last: 6, 8);
        });
    }

    /// <summary>
    /// The files end with event 3. No new one comes, so the read goes live behind that one. There the hub is silent, says that there were events up to 8, and has none of them any more.
    /// The gap item for that names no next event. It covers all in front of the one that comes (ITEM-18).
    /// </summary>
    private static async Task GoLiveAndLoseAllAsync(Stage stage, HubStandIn then, params HeldEvent[] next)
    {
        Task<PartitionItem> asked = await stage.AskAsync();
        await stage.PassAsync(asked, Wait.Silence);
        (await SignInStage.SoonAsync(asked)).ShouldBe(PartitionItem.ModeChange, $"{stage.Reader.Failure}");

        // The place is lost behind the switch. So the files are looked at again, and they have nothing new.
        stage.MayLook = true;
        then.Partition().AgeOut(3);
        asked = stage.Reader.ReadAsync().AsTask();
        await stage.LiveIsSilentAsync(asked, newest: 8);
        (await SignInStage.SoonAsync(asked)).ShouldBe(PartitionItem.Gap, $"{stage.Reader.Failure}");
        stage.Reader.Gap.ShouldBe(new Gap(GapReason.LivePositionMissing, Position(3), NextFound: null));
        then.Partition().Arrive(next);
    }

    /// <summary>
    /// The look before the first event saw event 5, with or without a time that can be used. Live, the hub is asked in a silence, and then gives 4 and 6. If the question fails after all, that goes before
    /// event 5, which the read would pass over. Event 4 comes first, and 6 not at all. A question that is still under way doesn't count.
    /// </summary>
    [Theory]
    [InlineData(true, "the strategy throws")]
    [InlineData(true, "no memory")]
    [InlineData(true, null)]
    [InlineData(false, "the strategy throws")]
    [InlineData(false, "no memory")]
    [InlineData(false, null)]
    public async Task ReadAsync_AQuestionHasFailedBeforeAKnownEventIsPassedOver_TellsOfTheEventFirst(
        bool hasTime,
        string? fails
    )
    {
        HeldEvent known = hasTime ? Held(5) : UnusableFirstEventTests.Lacking(UnusableFirstEventTests.Lack.Time, 5);
        HubStandIn then = HubWith(Held(3));
        // With a time or without one: an item is due at the jump from 4 to 6, so nobody asks about that.
        using Stage stage = new(["1 2 3"], HubWith(known, Held(6)), HubFrom(Held(12), Held(13)), then)
        {
            Held = HeldThenNames(oldest: 3, newest: 6),
        };

        await stage.PlayAsync(async () =>
        {
            RangeReply? reply = fails is null ? null : SilenceTests.EndsTheRead(fails);
            await GoLiveAndFailBehindFourAsync(stage, then, reply);

            await ShouldTellAsync(stage.Reader, ReadOrigin.Live, last: 4, 6);
            if (reply is not null)
            {
                (await ShouldFailAsync(stage.Reader)).ShouldBe(FailedBehind(6, reply));
            }
        });
    }

    /// <summary>
    /// The same without a time, but the hub has removed all in front of 6. The gap item for that covers event 5 too. So 6 doesn't end the read and comes out, and only then comes the failure.
    /// </summary>
    [Fact]
    public async Task ReadAsync_AQuestionHasFailedAndAGapItemCoversTheKnownEvent_EndsBehindTheNextOne()
    {
        HeldEvent known = UnusableFirstEventTests.Lacking(UnusableFirstEventTests.Lack.Time, 5);
        HubStandIn then = HubWith(Held(3));
        using Stage stage = new(["1 2 3"], HubWith(known, Held(6)), HubFrom(Held(12), Held(13)), then)
        {
            Held = HeldThenNames(oldest: 6, newest: 6),
            MayLook = true,
        };

        await stage.PlayAsync(async () =>
        {
            RangeReply reply = SilenceTests.EndsTheRead("the strategy throws");
            await GoLiveAndFailBehindFourAsync(stage, then, reply);

            await stage.ShouldGiveGapAsync(GapReason.KnownEventMissing, last: 4, next: 6);
            await ShouldGiveAsync(stage.Reader, ReadOrigin.Live, 6);
            (await ShouldFailAsync(stage.Reader)).ShouldBe(FailedBehind(6, reply));
        });
    }

    /// <summary>The files begin with event 5, which has no time that can be used. A failed question goes before the files' error for it too.</summary>
    [Fact]
    public async Task ReadAsync_AQuestionHasFailedBeforeTheFilesEventIsPassedOver_TellsOfTheEventFirst()
    {
        HubStandIn then = HubWith(Held(3));
        using Stage stage = new(["5-t"], then)
        {
            Start = JoinedCheckpointTests.Resume(3),
            Held = HeldThenNames(oldest: 3, newest: 6),
        };

        await stage.PlayAsync(async () =>
        {
            RangeReply reply = SilenceTests.EndsTheRead("the strategy throws");
            await FailBehindFourAsync(stage, then, reply);
            await ShouldTellAsync(stage.Reader, ReadOrigin.Live, last: 4, 6);
            (await ShouldFailAsync(stage.Reader)).ShouldBe(FailedBehind(6, reply));
        });
    }

    /// <summary>The first question is held back, and the hub answers the next one with these numbers.</summary>
    private static SilenceTests.HeldQuestion HeldThenNames(long oldest, long newest) =>
        new(
            new RangeReply(
                QuestionWay.Https,
                new RangeAnswer(new PartitionRange(oldest, newest, Held(newest).Offset, Held(newest).Time))
            )
        );

    /// <summary>The files end with event 3, and the read goes live. Then the same as in <see cref="FailBehindFourAsync"/>.</summary>
    private static async Task GoLiveAndFailBehindFourAsync(Stage stage, HubStandIn then, RangeReply? reply)
    {
        await ShouldGiveAsync(stage.Reader, ReadOrigin.Files, 1, 2, 3);
        Task<PartitionItem> asked = await stage.AskAsync();
        await stage.PassAsync(asked, Wait.Silence);
        (await SignInStage.SoonAsync(asked)).ShouldBe(PartitionItem.ModeChange, $"{stage.Reader.Failure}");
        await FailBehindFourAsync(stage, then, reply);
    }

    /// <summary>The hub is asked in a silence, and gives 4 and 6 before it has answered. Once 4 is out, the question fails, or with null no reply comes.</summary>
    private static async Task FailBehindFourAsync(Stage stage, HubStandIn then, RangeReply? reply)
    {
        Task<PartitionItem> asked = stage.Reader.ReadAsync().AsTask();
        await stage.LiveFallsSilentAsync(asked);
        then.Partition().Arrive(Held(4), Held(6));
        (await SignInStage.SoonAsync(asked)).ShouldBe(PartitionItem.Events, $"{stage.Reader.Failure}");
        stage.ShouldHave(ReadOrigin.Live, 4);
        if (reply is not null)
        {
            await Task.Run(() => stage.Held.ShouldNotBeNull().Reply(reply), TestContext.Current.CancellationToken);
        }
    }

    private static PartitionFailure FailedBehind(long last, RangeReply reply) =>
        new() { Hub = LiveFailure.Of(reply) with { LastSequenceNumber = last }, LastSequenceNumber = last };

    /// <summary>The search met event 5, and the check found 6. Neither comes, and the gap item stands for both.</summary>
    [Fact]
    public async Task ReadAsync_AGapItemOfTheHubNamesNoNextEvent_CoversWhatSearchAndCheckFound()
    {
        HubStandIn then = HubWith(Held(3));
        using Stage stage = FromAnOffset(HubFrom(Held(5), Held(6)), HubFrom(Held(6), Held(7)), then);

        await stage.PlayAsync(async () =>
        {
            await ShouldGiveAsync(stage.Reader, ReadOrigin.Files, 2, 3);
            await GoLiveAndLoseAllAsync(stage, then, Held(9));
            await ShouldGiveAsync(stage.Reader, ReadOrigin.Live, 9);
        });
    }

    /// <summary>
    /// The look before the first event saw event 5, and the check found 12. The gap item stands for 5, since 9 comes next. Event 12 has a higher number and stays due. The reader knows of it,
    /// so it ends the read at 13 without asking the hub about the jump.
    /// </summary>
    [Fact]
    public async Task ReadAsync_AGapItemOfTheHubNamesNoNextEvent_CoversOnlyWhatLiesInFrontOfTheOneThatComes()
    {
        HubStandIn then = HubWith(Held(3));
        using Stage stage = new(["1 2 3"], HubWith(Held(5), Held(6)), HubFrom(Held(12), Held(13)), then);

        await stage.PlayAsync(async () =>
        {
            await ShouldGiveAsync(stage.Reader, ReadOrigin.Files, 1, 2, 3);
            await GoLiveAndLoseAllAsync(stage, then, Held(9), Held(13));
            await ShouldGiveAsync(stage.Reader, ReadOrigin.Live, 9);
            Task<PartitionItem> asked = stage.Reader.ReadAsync().AsTask();
            await SignInStage.UntilAsync(() => stage.Question.Asked > 1 || asked.IsCompleted);
            stage.Question.Asked.ShouldBe(1, "only the silence has a question");
            (await asked).ShouldBe(PartitionItem.Gap, $"{stage.Reader.Failure}");
            stage.Reader.Gap.ShouldBe(new Gap(GapReason.KnownEventMissing, Position(9), Position(13)));
            await ShouldGiveAsync(stage.Reader, ReadOrigin.Live, 13);
        });
    }

    /// <summary>The look before the first event saw event 5 without a time. The gap item stands for it too, since 9 comes next.</summary>
    [Fact]
    public async Task ReadAsync_AGapItemOfTheHubNamesNoNextEvent_CoversAnEventWithoutATime()
    {
        HubStandIn then = HubWith(Held(3));
        HubStandIn look = HubWith(UnusableFirstEventTests.Lacking(UnusableFirstEventTests.Lack.Time, 5), Held(6));
        using Stage stage = new(["1 2 3"], look, HubFrom(Held(12), Held(13)), then);

        await stage.PlayAsync(async () =>
        {
            await ShouldGiveAsync(stage.Reader, ReadOrigin.Files, 1, 2, 3);
            await GoLiveAndLoseAllAsync(stage, then, Held(9));
            await ShouldGiveAsync(stage.Reader, ReadOrigin.Live, 9);
        });
    }

    /// <summary>The look before the first event saw event 5 without a time. The live read goes from 3 to 7, and the hub says that nothing has gone there. So the error for event 5 ends the read.</summary>
    [Fact]
    public async Task ReadAsync_TheLiveReadGoesPastAnEventWithoutATime_SaysSo()
    {
        HubStandIn then = HubWith(Held(3), Held(7));
        HubStandIn look = HubWith(UnusableFirstEventTests.Lacking(UnusableFirstEventTests.Lack.Time, 5), Held(6));
        using Stage stage = new(["1 2 3"], look, HubFrom(Held(12), Held(13)), then);

        await stage.PlayAsync(async () =>
        {
            await ShouldGiveAsync(stage.Reader, ReadOrigin.Files, 1, 2, 3);
            Task<PartitionItem> asked = await stage.AskAsync();
            await stage.PassAsync(asked, Wait.Silence);
            (await SignInStage.SoonAsync(asked)).ShouldBe(PartitionItem.ModeChange, $"{stage.Reader.Failure}");
            stage.HubNames(oldest: 3, newest: 7);
            await ShouldTellAsync(stage.Reader, ReadOrigin.Live, last: 3, 7);
        });
    }

    /// <summary>
    /// Events 9 and 11 come in one delivery behind the gap item. It stands for what the reader remembered, so nothing of that is left at the jump behind event 9, and the hub is asked
    /// whether it still has that one. It doesn't, so an event 10 can have gone too.
    /// </summary>
    [Fact]
    public async Task ReadAsync_TheNumbersJumpBehindAGapItemWithoutANextOne_AsksTheHub()
    {
        HubStandIn then = HubWith(Held(3));
        using Stage stage = FromAnOffset(HubFrom(Held(5), Held(6)), HubFrom(Held(6), Held(7)), then);

        await stage.PlayAsync(async () =>
        {
            await ShouldGiveAsync(stage.Reader, ReadOrigin.Files, 2, 3);
            await GoLiveAndLoseAllAsync(stage, then, Held(9), Held(11));
            await ShouldGiveAsync(stage.Reader, ReadOrigin.Live, 9);
            then.Partition().AgeOut(9);
            Task<PartitionItem> asked = stage.Reader.ReadAsync().AsTask();
            await SignInStage.UntilAsync(() => stage.Question.Asked == 2 || asked.IsCompleted);
            stage.Question.Asked.ShouldBe(2);
            stage.MayLook = true;
            stage.HubNames(oldest: 11, newest: 11);
            (await SignInStage.SoonAsync(asked)).ShouldBe(PartitionItem.Gap, $"{stage.Reader.Failure}");
            stage.Reader.Gap.ShouldBe(new Gap(GapReason.LivePositionMissing, Position(9), Position(11)));
            await ShouldGiveAsync(stage.Reader, ReadOrigin.Live, 11);
        });
    }

    /// <summary>The next event has the number of the remembered one, and another time. So it isn't that one, and the gap item in front of it doesn't stand for it.</summary>
    [Fact]
    public async Task ReadAsync_AnotherEventComesBehindAGapItemWithoutANextOne_SaysSoFirst()
    {
        HubStandIn then = HubWith(Held(3));
        using Stage stage = FromAnOffset(HubFrom(Held(5), Held(6)), HubFrom(Held(9), Held(10)), then);

        await stage.PlayAsync(async () =>
        {
            await ShouldGiveAsync(stage.Reader, ReadOrigin.Files, 2, 3);
            await GoLiveAndLoseAllAsync(stage, then, Held(9, later: 5));
            (await stage.Reader.ReadAsync()).ShouldBe(PartitionItem.Gap, $"{stage.Reader.Failure}");
            stage.Reader.Gap.ShouldBe(new Gap(GapReason.KnownEventMissing, Position(3), Position(9, later: 5)));
            await ShouldGiveAsync(stage.Reader, ReadOrigin.Live, 9);
        });
    }

    /// <summary>As above, but it is the look before the first event that saw event 9.</summary>
    [Fact]
    public async Task ReadAsync_AnotherEventThanTheLookSawComesBehindAGapItem_SaysSoFirst()
    {
        HubStandIn then = HubWith(Held(3));
        using Stage stage = new(["1 2 3"], HubWith(Held(9), Held(10)), HubFrom(Held(12), Held(13)), then);

        await stage.PlayAsync(async () =>
        {
            await ShouldGiveAsync(stage.Reader, ReadOrigin.Files, 1, 2, 3);
            await GoLiveAndLoseAllAsync(stage, then, Held(9, later: 5));
            (await stage.Reader.ReadAsync()).ShouldBe(PartitionItem.Gap, $"{stage.Reader.Failure}");
            stage.Reader.Gap.ShouldBe(new Gap(GapReason.KnownEventMissing, Position(3), Position(9, later: 5)));
            await ShouldGiveAsync(stage.Reader, ReadOrigin.Live, 9);
        });
    }

    /// <summary>The next event can't be read. It is reported by its number, so the gap item covers all in front of it too.</summary>
    [Fact]
    public async Task ReadAsync_AnUnreadableEventComesBehindAGapItemWithoutANextOne_IsReportedAlone()
    {
        HubStandIn then = HubWith(Held(3));
        using Stage stage = FromAnOffset(HubFrom(Held(5), Held(6)), HubFrom(Held(6), Held(7)), then);
        HeldEvent sound = Held(9);
        HeldEvent unreadable = sound with { Message = (byte[])[.. sound.Message.Span, .. sound.Message.Span] };

        await stage.PlayAsync(async () =>
        {
            await ShouldGiveAsync(stage.Reader, ReadOrigin.Files, 2, 3);
            await GoLiveAndLoseAllAsync(stage, then, unreadable, Held(10));
            (await stage.Reader.ReadAsync()).ShouldBe(PartitionItem.Gap, $"{stage.Reader.Failure}");
            (stage.Reader.Gap.Reason, stage.Reader.Gap.UnreadableEvent).ShouldBe(
                (GapReason.EventUnreadable, Position(9))
            );
            await ShouldGiveAsync(stage.Reader, ReadOrigin.Live, 10);
        });
    }

    /// <summary>
    /// In the hub, only the offset of event 3 differs. The gap item for that names no next event either, but it speaks of event 3 alone. Event 5 stays due, and the hub doesn't have it.
    /// </summary>
    [Fact]
    public async Task ReadAsync_TheGapItemForAProbableMatchNamesNoNextEvent_CoversNothing()
    {
        HubStandIn then = HubWith(Held(3, offset: "another"), Held(7));
        using Stage stage = FromAnOffset(HubFrom(Held(5), Held(6)), HubFrom(Held(6), Held(7)), then);

        await stage.PlayAsync(async () =>
        {
            await ShouldGiveAsync(stage.Reader, ReadOrigin.Files, 2, 3);
            Task<PartitionItem> asked = await stage.AskAsync();
            await stage.PassAsync(asked, Wait.Silence);
            (await SignInStage.SoonAsync(asked)).ShouldBe(PartitionItem.ModeChange, $"{stage.Reader.Failure}");
            (await stage.Reader.ReadAsync()).ShouldBe(PartitionItem.Gap, $"{stage.Reader.Failure}");
            stage.Reader.Gap.ShouldBe(new Gap(GapReason.PositionUnproven, Position(3), NextFound: null));
            await ShouldTellAsync(stage.Reader, ReadOrigin.Live, last: 3, 7);
        });
    }

    /// <summary>The check finds another event under the number of the last one. From then on the hub's numbers order nothing here, so a file without event 5 is sound.</summary>
    [Fact]
    public async Task ReadAsync_TheHubDisagreesAfterTheSearch_ForgetsWhatTheSearchMet()
    {
        using Stage stage = FromAnOffset(HubFrom(Held(5), Held(6)), HubWith(Held(3, later: 5), Held(4)));

        await stage.PlayAsync(async () =>
        {
            await ShouldGiveAsync(stage.Reader, ReadOrigin.Files, 2, 3);
            stage.HubNames(1, 4);
            (await stage.Reader.ReadAsync()).ShouldBe(PartitionItem.Gap);
            stage.Reader.Gap.ShouldBe(new Gap(GapReason.PositionMismatch, Position(3), NextFound: null));
            Task<PartitionItem> asked = await stage.AskAsync();
            stage.Comes(1, "4 6 7");
            await stage.ShouldBringAsync(asked, PartitionItem.Events);
            stage.ShouldHave(ReadOrigin.Files, 4, 6, 7);
        });
    }

    /// <summary>The files are ahead of what the hub has said, or have not come to it yet.</summary>
    [Fact]
    public async Task ReadAsync_ANewFileBeginsHigher_GivesOneGapItem()
    {
        using Stage stage = new(["1 2"], HubWith(Held(1), Held(5), Held(6)));

        await stage.PlayAsync(async () =>
        {
            await ShouldGiveAsync(stage.Reader, ReadOrigin.Files, 1, 2);
            stage.Comes(1, "5");
            await stage.ShouldGiveGapAsync(GapReason.FilesContinuityUnproven, 2, 5);
            await ShouldGiveAsync(stage.Reader, ReadOrigin.Files, 5);
            await ShouldSwitchAsync(stage.Reader, 5);
        });
    }

    /// <summary>The hub is asked again only when the files have come to event 7. The gap item before that file ends with it, and so has the ordinary reason.</summary>
    [Fact]
    public async Task ReadAsync_TheRememberedEventIsStillAhead_DoesNotAskTheHub()
    {
        using Stage stage = new(["1 2 3"], HubWith(Held(7), Held(8)));

        await stage.PlayAsync(async () =>
        {
            await ShouldGiveAsync(stage.Reader, ReadOrigin.Files, 1, 2, 3);
            Task<PartitionItem> asked = await stage.AskAsync();
            stage.Comes(1, "4 5");
            await stage.ShouldBringAsync(asked, PartitionItem.Events);
            asked = await stage.AskAsync();
            await stage.PassAsync(asked, Wait.BetweenChecks + Wait.BetweenLists);
            stage.Openings.ShouldBe(2);
            stage.Comes(2, "7");
            await stage.ShouldBringAsync(asked, PartitionItem.Gap);
            stage.Reader.Gap.ShouldBe(new Gap(GapReason.FilesContinuityUnproven, Position(5), Position(7)));
            await ShouldGiveAsync(stage.Reader, ReadOrigin.Files, 7);
            await ShouldSwitchAsync(stage.Reader, 7);
        });
    }

    [Fact]
    public async Task ReadAsync_ANewFileDoesNotRise_EndsWithAnError()
    {
        using Stage stage = new(["1 2"], HubWith(Held(1), Held(2)));

        await stage.PlayAsync(async () =>
        {
            await ShouldGiveAsync(stage.Reader, ReadOrigin.Files, 1, 2);
            stage.Comes(1, "2@9000");
            CaptureFormatException error = await ShouldThrowAsync<CaptureFormatException>(stage.Reader);
            (error.SequenceNumber, error.LastSequenceNumber, error.NewStart).ShouldBe((2, 2, null));
        });
    }

    /// <summary>The last event of the first file came late, so it had a greater merge time than its own time. A file of a later listing goes on from there.</summary>
    [Fact]
    public async Task ReadAsync_ANewFileComes_TheMergeTimeGoesOn()
    {
        using Stage stage = new(["1@60000 2"], HubWith(Held(2), Held(3)));

        await stage.PlayAsync(async () =>
        {
            (await stage.Reader.ReadAsync()).ShouldBe(PartitionItem.Events);
            stage.Comes(1, "3");
            await ShouldGiveAsync(stage.Reader, ReadOrigin.Files, 3);
            stage.Reader.Events[0].MergeTime.ShouldBe(FileSketch.Moment.AddSeconds(60));
        });
    }

    /// <summary>Such an entry has no event, so the silence of the files goes on.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReadAsync_AnEmptyFileComes_ChangesNothing(bool isAFolder)
    {
        using Stage stage = new(["1 2 3"], HubWith(Held(5), Held(6)));

        await stage.PlayAsync(async () =>
        {
            await ShouldGiveAsync(stage.Reader, ReadOrigin.Files, 1, 2, 3);
            Task<PartitionItem> asked = await stage.AskAsync();
            await stage.PassAsync(asked, Wait.BetweenLists * 10);
            if (isAFolder)
            {
                stage.Files.Add(new StoredEntry(StoredPartition.NameAt(1), [], EntryState.Folder));
            }
            else
            {
                stage.Comes(1, "");
            }
            await stage.PassAsync(asked, Wait.Silence - (Wait.BetweenLists * 10));
            (await SignInStage.SoonAsync(asked)).ShouldBe(PartitionItem.ModeChange);
            stage.ShouldBeStalledAt(3);
        });
    }

    /// <summary>
    /// Each listing gives an empty file another version, so each time it is read again. The read still waits between two listings, and notices the silence of the files.
    /// </summary>
    [Fact]
    public async Task ReadAsync_AnEmptyFileChangesAtEveryListing_TheReadStillWaits()
    {
        using Stage stage = new(["1 2 3", ""], HubWith(Held(5), Held(6)));

        await stage.PlayAsync(async () =>
        {
            await ShouldGiveAsync(stage.Reader, ReadOrigin.Files, 1, 2, 3);
            stage.AtListing = () =>
            {
                // A read that lists without a wait would never come to an end here.
                stage.Listings.ShouldBeLessThan(100);
                stage.Files[1] = stage.Files[1] with { Tag = $"0x9A{stage.Listings}" };
                return null;
            };
            Task<PartitionItem> asked = await stage.AskAsync();
            await stage.PassAsync(asked, Wait.Silence);
            (await SignInStage.SoonAsync(asked)).ShouldBe(PartitionItem.ModeChange, $"{stage.Reader.Failure}");
            stage.ShouldBeStalledAt(3);
        });

        stage.Listings.ShouldBe(33);
    }

    /// <summary>The hub has shown event 5, and the read hasn't come to it. The file's own error comes out all the same.</summary>
    [Fact]
    public async Task ReadAsync_ANewFileCannotBeHadWhileTheHubIsAhead_EndsWithItsError()
    {
        using Stage stage = new(["1 2"], HubWith(Held(5)));

        await stage.PlayAsync(async () =>
        {
            await ShouldGiveAsync(stage.Reader, ReadOrigin.Files, 1, 2);
            Task<PartitionItem> asked = await stage.AskAsync();
            stage.Comes(1, "3");
            stage.Files[1] = stage.Files[1] with { State = EntryState.Gone };
            await stage.ShouldBringAsync(asked, PartitionItem.Failed);
            PartitionFailure failure = await ShouldFailAsync(stage.Reader);
            failure.Files.ShouldNotBeNull().Kind.ShouldBe(FileFailureKind.Gone);
            failure.LastSequenceNumber.ShouldBe(2);
        });
    }

    [Fact]
    public async Task ReadAsync_ANewFileCannotBeHad_EndsWithItsError()
    {
        using Stage stage = new(["1 2"], HubWith(Held(1), Held(2)));

        await stage.PlayAsync(async () =>
        {
            await ShouldGiveAsync(stage.Reader, ReadOrigin.Files, 1, 2);
            stage.Comes(1, "3");
            stage.Files[1] = stage.Files[1] with { State = EntryState.Gone };
            PartitionFailure failure = await ShouldFailAsync(stage.Reader);
            failure.Files.ShouldNotBeNull().Kind.ShouldBe(FileFailureKind.Gone);
            failure.LastSequenceNumber.ShouldBe(2);
        });
    }

    /// <summary>Its events would come behind later ones. Each such file counts once, however often the files are listed.</summary>
    [Fact]
    public async Task ReadAsync_AFileComesTooLate_IsCountedAndNotRead()
    {
        using Stage stage = new(["", "2"], HubWith(Held(2)), EmptyHub(Held(2)));

        await stage.PlayAsync(async () =>
        {
            await ShouldGiveAsync(stage.Reader, ReadOrigin.Files, 2);
            stage.Files[0] = stage.Files[0] with { Tag = "0x9A" };
            Task<PartitionItem> asked = await stage.AskAsync();
            stage.Reader.TooLate.ShouldBe(1);
            await stage.PassAsync(asked, Wait.BetweenLists * 3);
            stage.Reader.TooLate.ShouldBe(1);
        });
    }

    /// <summary>Its events have come out. It is counted once, also if it changes again.</summary>
    [Fact]
    public async Task ReadAsync_TheLastFileHasChanged_IsNotReadAgain()
    {
        using Stage stage = new(["1 2"], HubWith(Held(2)), EmptyHub(Held(2), Held(3)));
        stage.HubNames(3, 3);

        await stage.PlayAsync(async () =>
        {
            await ShouldGiveAsync(stage.Reader, ReadOrigin.Files, 1, 2);
            stage.Files[0] = stage.Files[0] with { Tag = "0x9A" };
            Task<PartitionItem> asked = await stage.AskAsync();
            stage.Reader.TooLate.ShouldBe(1);
            await stage.PassAsync(asked, StoredPartition.AnswerTime);
            stage.Files[0] = stage.Files[0] with { Tag = "0x9B" };
            await stage.PassAsync(asked, Wait.BetweenLists * 2);
            stage.Reader.TooLate.ShouldBe(1);
            // With the next file it is another one.
            stage.Comes(1, "3");
            await stage.ShouldBringAsync(asked, PartitionItem.Events);
            stage.Files[1] = stage.Files[1] with { Tag = "0x9C" };
            await stage.AskAsync();
            stage.Reader.TooLate.ShouldBe(2);
        });
    }

    [Fact]
    public async Task ReadAsync_AFinishedFileIsGone_ChangesNothing()
    {
        using Stage stage = new(["1", "2"], HubWith(Held(1), Held(2), Held(3), Held(4)));

        await stage.PlayAsync(async () =>
        {
            await ShouldGiveAsync(stage.Reader, ReadOrigin.Files, 1);
            await ShouldGiveAsync(stage.Reader, ReadOrigin.Files, 2);
            stage.Files.Clear();
            stage.Comes(2, "3");
            await ShouldGiveAsync(stage.Reader, ReadOrigin.Files, 3);
            await ShouldSwitchAsync(stage.Reader, 3);
            stage.Reader.TooLate.ShouldBe(0);
        });
    }

    [Fact]
    public async Task ReadAsync_TheSecondListingFails_EndsWithItsError()
    {
        using Stage stage = new(["1 2"], HubWith(Held(1), Held(2)));

        await stage.PlayAsync(async () =>
        {
            await ShouldGiveAsync(stage.Reader, ReadOrigin.Files, 1, 2);
            stage.AtListing = () => StoredPartition.Refusal(403, "AuthorizationFailure");
            PartitionFailure failure = await ShouldFailAsync(stage.Reader);
            failure.Listing.ShouldNotBeNull().Kind.ShouldBe(ListingFailureKind.NoPage);
            failure.LastSequenceNumber.ShouldBe(2);
        });

        stage.Openings.ShouldBe(1);
    }

    /// <summary>While it waits for the next listing, and during one.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReadAsync_CancelledWhileItWaits_IsCancelledForGood(bool isListing)
    {
        using Stage stage = new(["1 2 3"], HubWith(Held(5)));

        await stage.PlayAsync(async () =>
        {
            await ShouldGiveAsync(stage.Reader, ReadOrigin.Files, 1, 2, 3);
            Task<PartitionItem> asked = await stage.AskAsync();
            if (isListing)
            {
                stage.AtListing = () =>
                {
                    stage.Cancel();
                    return null;
                };
                stage.Clock.Advance(Wait.BetweenLists);
            }
            else
            {
                await stage.CancelAsync();
            }
            await Should.ThrowAsync<OperationCanceledException>(() => SignInStage.SoonAsync(asked));
            await ShouldThrowAsync<OperationCanceledException>(stage.Reader);
            (stage.Reader.Failure, stage.Clock.Waiting).ShouldBe((null, 0));
        });
    }

    /// <summary>The program works on the events of a file for an hour, while the hub is ahead. That is no silence of the files, and nobody asks for anything.</summary>
    [Fact]
    public async Task ReadAsync_TheProgramIsAway_NothingIsAsked()
    {
        using Stage stage = new(["1 2 3"], HubWith(Held(5)));

        await stage.PlayAsync(async () =>
        {
            await ShouldGiveAsync(stage.Reader, ReadOrigin.Files, 1, 2, 3);
            Task<PartitionItem> asked = await stage.AskAsync();
            stage.Comes(1, "4");
            await stage.ShouldBringAsync(asked, PartitionItem.Events);
            (int listings, int openings) = (stage.Listings, stage.Openings);
            stage.Clock.Advance(TimeSpan.FromHours(1));
            (stage.Listings, stage.Openings, stage.Clock.Waiting).ShouldBe((listings, openings, 0));
            asked = await stage.AskAsync();
            await stage.PassAsync(asked, Wait.Silence - s_step);
            asked.IsCompleted.ShouldBeFalse();
            await stage.PassAsync(asked, s_step);
            (await SignInStage.SoonAsync(asked)).ShouldBe(PartitionItem.ModeChange);
        });
    }

    /// <summary>
    /// Capture has stalled. The gap item covers all up to the hub's first event, also one that the look saw and the hub has removed since. The files are listed once more
    /// after the silence.
    /// </summary>
    [Theory]
    [InlineData(5)]
    [InlineData(4)]
    public async Task ReadAsync_NoFileComesInTime_GoesLiveBehindAGapItem(long oldest)
    {
        HubStandIn hub = oldest == 4 ? HubWith(Held(4), Held(5), Held(6)) : HubWith(Held(5), Held(6));
        using Stage stage = new(["1 2 3"], hub);

        await stage.PlayAsync(async () =>
        {
            await ShouldGiveAsync(stage.Reader, ReadOrigin.Files, 1, 2, 3);
            hub.Partition().AgeOut(4);
            Task<PartitionItem> asked = await stage.AskAsync();
            await stage.PassAsync(asked, Wait.Silence - s_step);
            (asked.IsCompleted, stage.Listings, stage.Openings).ShouldBe((false, 32, 2));
            await stage.PassAsync(asked, s_step);
            (await SignInStage.SoonAsync(asked)).ShouldBe(PartitionItem.ModeChange);
            stage.ShouldBeStalledAt(3);
            (stage.Listings, stage.Openings).ShouldBe((33, 3));
            await stage.ShouldGiveGapAsync(GapReason.LivePositionMissing, 3, 5);
            await ShouldGiveAsync(stage.Reader, ReadOrigin.Live, 5, 6);
        });
    }

    [Fact]
    public async Task ReadAsync_AFileComesAtTheLastMoment_IsReadAndNothingIsMissing()
    {
        using Stage stage = new(["1 2 3"], HubWith(Held(5), Held(6)));

        await stage.PlayAsync(async () =>
        {
            await ShouldGiveAsync(stage.Reader, ReadOrigin.Files, 1, 2, 3);
            Task<PartitionItem> asked = await stage.AskAsync();
            await stage.PassAsync(asked, Wait.Silence - s_step);
            stage.Comes(1, "4 5");
            await stage.PassAsync(asked, s_step);
            (await SignInStage.SoonAsync(asked)).ShouldBe(PartitionItem.Events);
            stage.ShouldHave(ReadOrigin.Files, 4, 5);
            await ShouldSwitchAsync(stage.Reader, 5);
            await ShouldGiveAsync(stage.Reader, ReadOrigin.Live, 6);
        });
    }

    /// <summary>Reads events 1 to 3 from the files, and lets the silence of the files go by. At the first check, the hub begins with event 5. The look before that has
    /// seen event 1, so nothing but the check can have shown event 5.</summary>
    private static async Task StallAsync(string third, HubStandIn then, Func<Stage, Task<PartitionItem>, Task> check)
    {
        using Stage stage = new([$"1 2 {third}"], HubWith(Held(1)), HubWith(Held(5), Held(6)), then);
        await stage.PlayAsync(async () =>
        {
            await ShouldGiveAsync(stage.Reader, ReadOrigin.Files, 1, 2, 3);
            Task<PartitionItem> asked = await stage.AskAsync();
            await stage.PassAsync(asked, Wait.Silence);
            await check(stage, asked);
        });
        stage.Openings.ShouldBe(3);
    }

    [Fact]
    public Task ReadAsync_NoFileComesAndTheHubHasTheLastEventAfterAll_GoesOnBehindIt() =>
        StallAsync("3", HubWith(Held(3), Held(4)), async (stage, asked) =>
        {
            (await SignInStage.SoonAsync(asked)).ShouldBe(PartitionItem.ModeChange);
            stage.ShouldBeStalledAt(3);
            await ShouldGiveAsync(stage.Reader, ReadOrigin.Live, 4);
        });

    /// <summary>The first check has shown event 5. If the hub's events then go past it without having it, the read ends before them.</summary>
    [Theory]
    [InlineData(3, 0)]
    [InlineData(4, 0)]
    [InlineData(3, 1)]
    [InlineData(5, 1)]
    public Task ReadAsync_NoFileComesAndTheHubLacksTheRememberedEvent_SaysSo(long first, long later) =>
        StallAsync("3", HubWith([.. FromOneOn(first, later)]), async (stage, asked) =>
        {
            (await SignInStage.SoonAsync(asked)).ShouldBe(PartitionItem.ModeChange);
            stage.ShouldBeStalledAt(3);
            if (first == 4)
            {
                // It ends in front of event 5, so it says nothing about that one.
                await stage.ShouldGiveGapAsync(GapReason.LivePositionMissing, 3, 4);
            }
            if (first == 5)
            {
                // So does the one before another event 5.
                (await stage.Reader.ReadAsync()).ShouldBe(PartitionItem.Gap);
            }
            if (later == 0)
            {
                // The numbers jump from 4 to 6, and what stands before a jump comes out first.
                await ShouldGiveAsync(stage.Reader, ReadOrigin.Live, 4);
            }
            if (first == 3 && later > 0)
            {
                // No jump, but another event 5 than the remembered one.
                await ShouldGiveAsync(stage.Reader, ReadOrigin.Live, 4);
            }
            (await stage.Reader.ReadAsync()).ShouldBe(PartitionItem.Gap, $"{stage.Reader.Failure}");
            stage.Reader.Gap.ShouldBe(
                new Gap(
                    GapReason.KnownEventMissing,
                    Position(first == 5 ? 3 : 4),
                    later == 0 ? Position(6) : Position(5, later)
                )
            );
            await ShouldGiveAsync(stage.Reader, ReadOrigin.Live, later == 0 ? [6] : [5, 6]);
            stage.Question.Asked.ShouldBe(0, "an item is due at the jump anyway");
        });

    /// <summary>Events 3, 4 and 6, or 4 and 6. With a time of its own, there is another event 5 too.</summary>
    private static IEnumerable<HeldEvent> FromOneOn(long first, long later)
    {
        for (long number = first; number <= 6; number++)
        {
            if (number != 5 || later > 0)
            {
                yield return Held(number, number == 5 ? later : 0);
            }
        }
    }

    [Fact]
    public Task ReadAsync_NoFileComesAndOnlyTheOffsetDiffers_GoesLiveWithAGapItem() =>
        StallAsync("3#9", HubWith(Held(3), Held(4)), async (stage, asked) =>
        {
            (await SignInStage.SoonAsync(asked)).ShouldBe(PartitionItem.ModeChange);
            stage.ShouldBeStalledAt(3);
            (await stage.Reader.ReadAsync()).ShouldBe(PartitionItem.Gap);
            stage.Reader.Gap.ShouldBe(new Gap(GapReason.PositionUnproven, Position(3), NextFound: null));
            await ShouldGiveAsync(stage.Reader, ReadOrigin.Live, 4);
        });

    [Fact]
    public Task ReadAsync_NoFileComesAndTheHubDisagreesNewly_GivesTheGapItemAndEndsWithAnError() =>
        StallAsync("3", HubWith(Held(3, later: 5), Held(4)), async (stage, asked) =>
        {
            (await SignInStage.SoonAsync(asked)).ShouldBe(PartitionItem.Gap);
            stage.Reader.Gap.ShouldBe(new Gap(GapReason.PositionMismatch, Position(3), NextFound: null));
            ShouldNameBoth(await ShouldFailAsync(stage.Reader), number: 3);
        });

    private static void ShouldNameBoth(PartitionFailure failure, long number, long? last = null)
    {
        Mismatch both = failure.Hub.ShouldNotBeNull().Mismatch.ShouldNotBeNull();
        (both.Expected.Position, both.Found.Position.SequenceNumber).ShouldBe((Position(number), number));
        both.Found.Position.ShouldNotBe(both.Expected.Position);
        failure.LastSequenceNumber.ShouldBe(last ?? number);
    }

    /// <summary>
    /// The switch waits for what this hub brings. The stage's own way to let time go by is for a read that rests in the files: at a switch, the timer for the next listing is there before the receiver waits, and would pass
    /// for such a rest.
    /// </summary>
    private static Task SwitchRestsAsync(Stage stage, HubStandIn hub, Task asked) =>
        SignInStage.UntilAsync(() => SwitchCaseTests.RestsAtSwitch(hub, stage.Clock) || asked.IsCompleted);

    /// <summary>
    /// The hub disagreed before, and nothing has shown since that it has the last event. So the read never goes live there, whatever the hub says at the end of the silence:
    /// the same, a later event, or nothing.
    /// </summary>
    [Theory]
    [InlineData("the same")]
    [InlineData("later")]
    [InlineData("nothing")]
    public async Task ReadAsync_NoFileComesAndTheHubDisagrees_EndsWithAnError(string atTheEnd)
    {
        HubStandIn disagrees = HubWith(Held(1), Held(2, later: 5), Held(3));
        HubStandIn then = atTheEnd switch
        {
            "the same" => disagrees,
            "later" => HubWith(Held(3)),
            _ => EmptyHub(Held(2)),
        };
        // The look, the first check, and two more within the silence.
        using Stage stage = new(["1 2"], disagrees, disagrees, disagrees, disagrees, then)
        {
            MayLook = true,
            ForTheHub = LiveCaseTests.OneMoreTry(),
        };
        // Once behind each check, and once more if the switch asks.
        stage.HubNames(1, 3, times: 4);

        await stage.PlayAsync(async () =>
        {
            await ShouldGiveAsync(stage.Reader, ReadOrigin.Files, 1, 2);
            (await stage.Reader.ReadAsync()).ShouldBe(PartitionItem.Gap);
            Task<PartitionItem> asked = await stage.AskAsync();
            await stage.PassAsync(asked, Wait.Silence);
            if (atTheEnd is "nothing")
            {
                // It takes two receivers and an answer to know that.
                await SwitchRestsAsync(stage, then, asked);
                for (int steps = 0; !asked.IsCompleted; steps++)
                {
                    steps.ShouldBeLessThan(200, "the read never ends");
                    await SwitchCaseTests.PassAtSwitchAsync(then, stage.Clock, () => asked.IsCompleted, s_step);
                }
            }
            (await SignInStage.SoonAsync(asked)).ShouldBe(PartitionItem.Failed);
            ShouldNameBoth(await ShouldFailAsync(stage.Reader), number: 2);
        });

        stage.Openings.ShouldBe(atTheEnd is "nothing" ? 6 : 5);
    }

    /// <summary>The program's own strategy throws in a check that the read could do without. That is a mistake of the program, so the read ends with it (decision 0187, point 11).</summary>
    [Theory]
    [InlineData("WaitBefore")]
    [InlineData("MaySend")]
    public async Task ReadAsync_TheStrategyThrowsInACheckByChoice_EndsWithThat(string where)
    {
        NotedStrategy strategy = new();
        using Stage stage = new(["1 2"], HubWith(Held(3))) { ForTheHub = strategy };

        await stage.PlayAsync(async () =>
        {
            await ShouldGiveAsync(stage.Reader, ReadOrigin.Files, 1, 2);
            strategy.ThrowsIn = where;

            PartitionFailure failure = await ShouldFailAsync(stage.Reader);

            failure.Hub.ShouldNotBeNull().Tries.ShouldNotBeNull().Exception.ShouldBeSameAs(strategy.Mistake);
            failure.LastSequenceNumber.ShouldBe(2);
        });
    }

    /// <summary>
    /// The hub has another event under the number of the files' last one, and the strategy throws as it hears that the hub has answered. The item says what the hub has shown, and the strategy's failure comes in place
    /// of the error for that (decision 0200).
    /// </summary>
    [Fact]
    public async Task ReadAsync_TheStrategyThrowsAtACheckByChoiceThatShowsAnotherEvent_SaysSoFirst()
    {
        NotedStrategy strategy = new();
        using Stage stage = new(["1 2"], HubWith(Held(1), Held(2, later: 5))) { ForTheHub = strategy };

        await stage.PlayAsync(async () =>
        {
            await ShouldGiveAsync(stage.Reader, ReadOrigin.Files, 1, 2);
            strategy.ThrowsIn = "Ended";

            await JoinedStartTests.ShouldGiveGapAsync(
                stage.Reader,
                new Gap(GapReason.PositionMismatch, Position(2), NextFound: null)
            );
            (await ShouldFailAsync(stage.Reader))
                .Hub.ShouldNotBeNull()
                .Tries.ShouldNotBeNull()
                .Exception.ShouldBeSameAs(strategy.Mistake);
        });
    }

    /// <summary>
    /// A switch waits for the hub. While the files are listed once more, an event of the hub comes, and the strategy throws as it hears of that. The new file could carry the read on. But it ends, and what the hub's
    /// event shows of another history comes first (decision 0200).
    /// </summary>
    [Theory]
    [InlineData("another event")]
    [InlineData("a lower number")]
    [InlineData("a later event")]
    public async Task ReadAsync_TheStrategyThrowsWhileASwitchListsTheFiles_ASignComesFirst(string what)
    {
        NotedStrategy strategy = new();
        HubStandIn then = EmptyHub(Held(2));
        using Stage stage = new(["1 2"], HubWith(Held(1)), HubWith(Held(5)), then)
        {
            ForTheHub = strategy,
            MayLook = true,
        };

        await stage.PlayAsync(async () =>
        {
            await ShouldGiveAsync(stage.Reader, ReadOrigin.Files, 1, 2);
            Task<PartitionItem> asked = await stage.AskAsync();
            while (then.OpenCalls == 0)
            {
                await stage.PassAsync(asked, s_step);
            }
            await SwitchRestsAsync(stage, then, asked);
            bool hasCome = false;
            stage.AtListing = () =>
            {
                if (!hasCome)
                {
                    hasCome = true;
                    strategy.ThrowsIn = "Ended";
                    stage.Comes(1, "3");
                    then.Partition()
                        .Arrive(
                            what switch
                            {
                                // The stand-in counts its events itself. What the reader sees is the number in the message.
                                "another event" => Held(2, later: 5) with { Number = 6 },
                                "a lower number" => Held(1) with { Number = 6 },
                                _ => Held(6),
                            }
                        );
                }
                return null;
            };
            for (int steps = 0; !asked.IsCompleted; steps++)
            {
                steps.ShouldBeLessThan(60, "the files are never listed");
                await SwitchCaseTests.PassAtSwitchAsync(then, stage.Clock, () => asked.IsCompleted, s_step);
            }

            bool isAnother = what is "another event";
            (await SignInStage.SoonAsync(asked)).ShouldBe(isAnother ? PartitionItem.Gap : PartitionItem.Failed);
            hasCome.ShouldBeTrue();
            if (isAnother)
            {
                stage.Reader.Gap.ShouldBe(new Gap(GapReason.PositionMismatch, Position(2), NextFound: null));
            }
            LiveFailure failure = (await ShouldFailAsync(stage.Reader)).Hub.ShouldNotBeNull();
            (failure.Error?.Fault, failure.Tries?.Exception).ShouldBe(
                what is "a lower number"
                    ? (LiveFault.SequenceNumberNotRising, null)
                    : ((LiveFault?)null, strategy.Mistake)
            );
        });
    }

    /// <summary>
    /// A switch waits for the hub, which is asked in the silence. The question fails for good while the files are listed once more, and that brings a new file. Then this comes.
    /// </summary>
    /// <param name="sketch">The new file. Null if none comes.</param>
    /// <param name="reply">What the question fails with.</param>
    /// <param name="comesFirst">A later event of the hub comes while the question is under way. So nobody waits for that any more, and the files are listed at once.</param>
    /// <param name="happens">What else happens during the listing. What it gives takes the place of storage's answer.</param>
    /// <param name="check">Gets the stage and the item.</param>
    /// <param name="mistake">What the strategy for storage throws over the new file. Null for nothing.</param>
    /// <param name="hasDisagreed">An earlier check has found another event in the hub under the last one's number, and the program has had the item for that.</param>
    private static async Task FailAtASwitchAsync(
        string? sketch,
        RangeReply reply,
        bool comesFirst,
        Func<Stage, HubStandIn, ServerAnswer?> happens,
        Func<Stage, Task<PartitionItem>, Task> check,
        Exception? mistake = null,
        bool hasDisagreed = false
    )
    {
        HubStandIn then = EmptyHub(Held(2));
        HubStandIn disagrees = HubWith(Held(1), Held(2, later: 5), Held(3));
        HubStandIn[] before = hasDisagreed ? [disagrees, disagrees] : [HubWith(Held(1)), HubWith(Held(5))];
        SilenceTests.HeldQuestion question = new();
        // The check that disagrees asks too.
        int earlier = hasDisagreed ? 1 : 0;
        using Stage stage = new(["1 2"], [.. before, then])
        {
            Held = question,
            MayLook = true,
            Mistake = mistake,
            // One check, and then the switch.
            Times = hasDisagreed ? Wait with { BetweenChecks = 2 * Wait.Silence } : null,
        };

        await stage.PlayAsync(async () =>
        {
            await ShouldGiveAsync(stage.Reader, ReadOrigin.Files, 1, 2);
            if (hasDisagreed)
            {
                question.Reply(BackToFilesTests.Names(3));
                (await stage.Reader.ReadAsync()).ShouldBe(PartitionItem.Gap);
            }
            Task<PartitionItem> asked = await stage.AskAsync();
            while (then.OpenCalls == 0)
            {
                await stage.PassAsync(asked, s_step);
            }
            await SwitchRestsAsync(stage, then, asked);
            for (int steps = 0; question.Asked == earlier && !asked.IsCompleted; steps++)
            {
                steps.ShouldBeLessThan(60, "the hub is never asked");
                await SwitchCaseTests.PassAtSwitchAsync(
                    then,
                    stage.Clock,
                    () => asked.IsCompleted || question.Asked > earlier,
                    s_step
                );
            }
            bool hasFailed = false;
            stage.AtListing = () =>
            {
                if (!hasFailed)
                {
                    hasFailed = true;
                    if (sketch is not null)
                    {
                        stage.Comes(1, sketch);
                    }
                    question.Reply(reply, earlier + 1);
                    return happens(stage, then);
                }
                return null;
            };
            if (comesFirst)
            {
                then.Partition().Arrive(Held(6));
                await SignInStage.UntilAsync(() => hasFailed || asked.IsCompleted);
                hasFailed.ShouldBeTrue("the files are never listed");
            }
            for (int steps = 0; !hasFailed; steps++)
            {
                steps.ShouldBeLessThan(10, "the files are never listed");
                await SignInStage.UntilAsync(() => hasFailed || SwitchCaseTests.WaitsInTheFiles(stage.Clock));
                if (!hasFailed)
                {
                    stage.Clock.Advance(s_step);
                }
            }
            await check(stage, asked);
        });
    }

    /// <summary>The new file could carry the read on, and then nobody would hear of the question. So the read ends with that, unless the hub shows another history (decision 0200, points 2 and 5).</summary>
    [Theory]
    [InlineData("the strategy throws", null)]
    [InlineData("no memory", null)]
    [InlineData("the strategy throws", 6L)]
    [InlineData("no memory", 6L)]
    [InlineData("the strategy throws", 1L)]
    public Task ReadAsync_AQuestionFailsWhileASwitchListsTheFiles_OnlyASignGoesFirst(string what, long? comes)
    {
        RangeReply reply = SilenceTests.EndsTheRead(what);
        return FailAtASwitchAsync(
            "3",
            reply,
            comesFirst: false,
            (_, hub) =>
            {
                if (comes is { } number)
                {
                    // The stand-in counts its events itself. What the reader sees is the number in the message.
                    hub.Partition().Arrive(Held(number) with { Number = 6 });
                }
                return null;
            },
            async (stage, asked) =>
            {
                (await SignInStage.SoonAsync(asked)).ShouldBe(PartitionItem.Failed);
                LiveFailure failure = (await ShouldFailAsync(stage.Reader)).Hub.ShouldNotBeNull();
                (failure.Error?.Fault, failure.Question).ShouldBe(
                    comes == 1 ? (LiveFault.SequenceNumberNotRising, null) : ((LiveFault?)null, reply.Failure)
                );
            }
        );
    }

    /// <summary>The same, but the new file begins with a number that isn't higher than the last one. That can show another history, so it goes first, also in front of what the strategy has thrown.</summary>
    [Fact]
    public Task ReadAsync_AQuestionFailsAndTheNewFileDoesNotRise_EndsWithTheFilesError() =>
        FailAtASwitchAsync(
            "2@9000",
            SilenceTests.EndsTheRead("the strategy throws"),
            comesFirst: true,
            static (_, _) => null,
            static async (stage, asked) =>
            {
                await SignInStage.UntilAsync(() => asked.IsCompleted);
                CaptureFormatException error = await ShouldThrowAsync<CaptureFormatException>(stage.Reader);
                (error.Error, error.SequenceNumber).ShouldBe((CaptureError.SequenceNumberNotRising, 2));
            }
        );

    /// <summary>
    /// The new file's first event is good, and the one behind that has a number that doesn't rise. The reader knows of that by then. So this error comes, and not what the question has failed with. The good event stays away (decision 0200,
    /// points 1 and 2).
    /// </summary>
    [Theory]
    [InlineData("the strategy throws")]
    [InlineData("no memory")]
    public Task ReadAsync_AQuestionFailsAndANumberInTheNewFileFalls_EndsWithTheFilesError(string what) =>
        FailAtASwitchAsync(
            "3 1",
            SilenceTests.EndsTheRead(what),
            comesFirst: true,
            static (_, _) => null,
            static async (stage, asked) =>
            {
                await SignInStage.UntilAsync(() => asked.IsCompleted);
                await ShouldEndAtOneAsync(stage.Reader);
            }
        );

    /// <summary>The new file begins behind a hole. Its item is due by then, so it comes first. Then the read ends as without it, and the file's event stays away (decision 0200, point 5).</summary>
    [Theory]
    [InlineData("the strategy throws", "4")]
    [InlineData("no memory", "4")]
    [InlineData("the strategy throws", "4 1")]
    [InlineData("no memory", "4 1")]
    public Task ReadAsync_AQuestionFailsAndTheNewFileBeginsBehindAHole_SaysSoFirst(string what, string sketch)
    {
        RangeReply reply = SilenceTests.EndsTheRead(what);
        return FailAtASwitchAsync(
            sketch,
            reply,
            comesFirst: true,
            static (_, _) => null,
            async (stage, asked) =>
            {
                (await SignInStage.SoonAsync(asked)).ShouldBe(PartitionItem.Gap, $"{stage.Reader.Failure}");
                stage.Reader.Gap.ShouldBe(new Gap(GapReason.FilesContinuityUnproven, Position(2), Position(4)));
                if (sketch is "4 1")
                {
                    await ShouldEndAtOneAsync(stage.Reader);
                    return;
                }
                PartitionFailure failure = await ShouldFailAsync(stage.Reader);
                failure.ShouldBe(
                    new PartitionFailure
                    {
                        Hub = LiveFailure.Of(reply) with { LastSequenceNumber = 2 },
                        LastSequenceNumber = 2,
                    }
                );
            }
        );
    }

    /// <summary>Behind the new file's good event stands one without a usable offset. That is no sign of another history, so what the question has failed with goes before it.</summary>
    [Theory]
    [InlineData("the strategy throws")]
    [InlineData("no memory")]
    public Task ReadAsync_AQuestionFailsAndAnEventInTheNewFileCannotBeUsed_EndsWithTheQuestion(string what)
    {
        RangeReply reply = SilenceTests.EndsTheRead(what);
        return FailAtASwitchAsync(
            "3 4-o",
            reply,
            comesFirst: true,
            static (_, _) => null,
            async (stage, asked) =>
            {
                (await SignInStage.SoonAsync(asked)).ShouldBe(PartitionItem.Failed);
                (await ShouldFailAsync(stage.Reader)).Hub.ShouldNotBeNull().Question.ShouldBe(reply.Failure);
            }
        );
    }

    /// <summary>The hub shows another event under the last one's number, and the new file begins behind a hole. Beside two histories, nobody can say what that hole means. So only the item for the two comes, and then what has failed.</summary>
    [Fact]
    public Task ReadAsync_AQuestionFailsBesideAnotherHistoryAndAHole_SaysOnlyThatOfTheHistories()
    {
        RangeReply reply = SilenceTests.EndsTheRead("the strategy throws");
        return FailAtASwitchAsync(
            "4",
            reply,
            comesFirst: false,
            static (_, hub) =>
            {
                hub.Partition().Arrive(Held(2, later: 5) with { Number = 6 });
                return null;
            },
            async (stage, asked) =>
            {
                (await SignInStage.SoonAsync(asked)).ShouldBe(PartitionItem.Gap, $"{stage.Reader.Failure}");
                stage.Reader.Gap.ShouldBe(new Gap(GapReason.PositionMismatch, Position(2), NextFound: null));
                (await ShouldFailAsync(stage.Reader)).Hub.ShouldNotBeNull().Question.ShouldBe(reply.Failure);
            }
        );
    }

    /// <summary>
    /// Memory has run out over the question, and the strategy for storage has thrown in the request for the new file, in which the read would go on. What the strategy has thrown goes first, whatever that file holds,
    /// but for a number that doesn't rise. A gap item that is due comes before either (decision 0200, points 1, 2 and 5).
    /// </summary>
    [Theory]
    [InlineData("3", "the strategy")]
    [InlineData("3 4-o", "the strategy")]
    [InlineData("4", "a gap, the strategy")]
    [InlineData("3 1", "the number")]
    [InlineData("4 1", "a gap, the number")]
    public async Task ReadAsync_NoMemoryForAQuestionAndTheStrategyThrowsOverTheNewFile_EndsWithTheStrategy(
        string sketch,
        string stream
    )
    {
        InvalidOperationException mistake = new("the program's mistake");
        await FailAtASwitchAsync(
            sketch,
            SilenceTests.EndsTheRead("no memory"),
            comesFirst: true,
            static (_, _) => null,
            async (stage, asked) =>
            {
                if (stream.StartsWith("a gap", StringComparison.Ordinal))
                {
                    (await SignInStage.SoonAsync(asked)).ShouldBe(PartitionItem.Gap);
                    stage.Reader.Gap.ShouldBe(new Gap(GapReason.FilesContinuityUnproven, Position(2), Position(4)));
                }
                else
                {
                    // Nothing comes in front of the error.
                    await Should.ThrowAsync<Exception>(() => SignInStage.SoonAsync(asked));
                }
                if (stream.EndsWith("the number", StringComparison.Ordinal))
                {
                    await ShouldEndAtOneAsync(stage.Reader);
                    return;
                }
                (await ShouldThrowAsync<InvalidOperationException>(stage.Reader)).ShouldBeSameAs(mistake);
                stage.Reader.Failure.ShouldBeNull();
            },
            mistake
        );
    }

    /// <summary>The strategy has failed over the question too, or memory has run out over both. Then the question's failure comes.</summary>
    [Theory]
    [InlineData("the strategy throws", false)]
    [InlineData("no memory", true)]
    public async Task ReadAsync_AQuestionAndTheNewFileFailInTheSameWay_EndsWithTheQuestion(
        string what,
        bool lacksMemory
    )
    {
        RangeReply reply = SilenceTests.EndsTheRead(what);
#pragma warning disable CA2201, MA0012 // It stands for the runtime's own one.
        Exception mistake = lacksMemory ? new OutOfMemoryException() : new InvalidOperationException("the program's");
#pragma warning restore CA2201, MA0012
        await FailAtASwitchAsync(
            "3",
            reply,
            comesFirst: true,
            static (_, _) => null,
            async (stage, asked) =>
            {
                (await SignInStage.SoonAsync(asked)).ShouldBe(PartitionItem.Failed);
                (await ShouldFailAsync(stage.Reader)).Hub.ShouldNotBeNull().Question.ShouldBe(reply.Failure);
            },
            mistake
        );
    }

    /// <summary>
    /// The hub has disagreed before, and the program has had the item for that. At the switch, the question fails just as an event of the hub comes. The sign is out already, so the question's failure comes in place of the
    /// error for the two histories (decision 0200, point 2). Only a number that doesn't rise is a sign of its own.
    /// </summary>
    [Theory]
    [InlineData("the strategy throws", "a later event")]
    [InlineData("no memory", "a later event")]
    [InlineData("the strategy throws", "another event")]
    [InlineData("no memory", "another event")]
    [InlineData("the strategy throws", "a lower number")]
    public Task ReadAsync_AQuestionFailsAtASwitchAfterADisagreement_EndsWithTheQuestion(string what, string comes)
    {
        RangeReply reply = SilenceTests.EndsTheRead(what);
        return FailAtASwitchAsync(
            sketch: null,
            reply,
            comesFirst: false,
            (_, hub) =>
            {
                // The stand-in counts its events itself. What the reader sees is the number in the message.
                hub.Partition()
                    .Arrive(
                        comes switch
                        {
                            "another event" => Held(2, later: 5) with { Number = 6 },
                            "a lower number" => Held(1) with { Number = 6 },
                            _ => Held(6),
                        }
                    );
                return null;
            },
            async (stage, asked) =>
            {
                (await SignInStage.SoonAsync(asked)).ShouldBe(PartitionItem.Failed);
                PartitionFailure failure = await ShouldFailAsync(stage.Reader);
                LiveFailure ofHub = failure.Hub.ShouldNotBeNull();
                (ofHub.Error?.Fault, ofHub.Question, ofHub.Mismatch, failure.LastSequenceNumber).ShouldBe(
                    comes is "a lower number"
                        ? (LiveFault.SequenceNumberNotRising, null, null, 2)
                        : ((LiveFault?)null, reply.Failure, null, 2)
                );
            },
            hasDisagreed: true
        );
    }

    /// <summary>
    /// A switch waits for the hub. While the files are listed once more, memory runs out as the receiver's token is renewed, and a new file comes, in which the read would go on. What that file shows or needs goes first:
    /// a gap item that is due, a number that doesn't rise, and what the strategy for storage has thrown, unless that is a lack of memory too (decision 0200, points 1, 2 and 5).
    /// </summary>
    [Theory]
    [InlineData("3", null, "no memory")]
    [InlineData("4", null, "a gap, no memory")]
    [InlineData("3 1", null, "the number")]
    [InlineData("4 1", null, "a gap, the number")]
    [InlineData("3", "a mistake", "the strategy")]
    [InlineData("4", "a mistake", "a gap, the strategy")]
    [InlineData("3 1", "a mistake", "the number")]
    [InlineData("4 1", "a mistake", "a gap, the number")]
    [InlineData("3", "no memory", "no memory")]
    public async Task ReadAsync_MemoryRunsOutForATokenWhileASwitchListsTheFiles_TheNewFileGoesFirst(
        string sketch,
        string? thrown,
        string stream
    )
    {
#pragma warning disable CA2201, MA0012 // It stands for the runtime's own one.
        Exception? mistake = thrown switch
        {
            null => null,
            "no memory" => new OutOfMemoryException(),
            _ => new InvalidOperationException("the program's mistake"),
        };
#pragma warning restore CA2201, MA0012
        HubStandIn then = EmptyHub(Held(2));
        using Stage stage = new(["1 2"], HubWith(Held(1)), HubWith(Held(5)), then)
        {
            MayLook = true,
            Mistake = mistake,
        };

        await stage.PlayAsync(async () =>
        {
            await ShouldGiveAsync(stage.Reader, ReadOrigin.Files, 1, 2);
            Task<PartitionItem> asked = await stage.AskAsync();
            while (then.OpenCalls == 0)
            {
                await stage.PassAsync(asked, s_step);
            }
            await SwitchRestsAsync(stage, then, asked);
            bool hasCome = false;
            stage.AtListing = () =>
            {
                if (!hasCome)
                {
                    hasCome = true;
                    stage.Comes(1, sketch);
                    then.Partition().EndReceivers(HubEndingKind.TokenLacksMemory);
                }
                return null;
            };
            for (int steps = 0; !asked.IsCompleted; steps++)
            {
                steps.ShouldBeLessThan(60, "the files are never listed");
                await SwitchCaseTests.PassAtSwitchAsync(then, stage.Clock, () => asked.IsCompleted, s_step);
            }

            hasCome.ShouldBeTrue();
            if (stream.StartsWith("a gap", StringComparison.Ordinal))
            {
                (await asked).ShouldBe(PartitionItem.Gap, $"{stage.Reader.Failure}");
                stage.Reader.Gap.ShouldBe(new Gap(GapReason.FilesContinuityUnproven, Position(2), Position(4)));
            }
            else
            {
                // Nothing comes in front of the error.
                await Should.ThrowAsync<Exception>(() => asked);
            }
            if (stream.EndsWith("the number", StringComparison.Ordinal))
            {
                await ShouldEndAtOneAsync(stage.Reader);
            }
            else if (stream.EndsWith("the strategy", StringComparison.Ordinal))
            {
                (await ShouldThrowAsync<InvalidOperationException>(stage.Reader)).ShouldBeSameAs(mistake);
            }
            else
            {
                await ShouldThrowAsync<OutOfMemoryException>(stage.Reader);
            }
            stage.Reader.Failure.ShouldBeNull();
        });
    }

    /// <summary>The same, and a question has failed too. That the strategy has thrown there goes before the lack of memory, behind the new file's gap item.</summary>
    [Fact]
    public Task ReadAsync_MemoryRunsOutForATokenBesideTheQuestionOfASwitch_EndsWithTheQuestion()
    {
        RangeReply reply = SilenceTests.EndsTheRead("the strategy throws");
        return FailAtASwitchAsync(
            "4",
            reply,
            comesFirst: false,
            static (_, hub) =>
            {
                hub.Partition().EndReceivers(HubEndingKind.TokenLacksMemory);
                return null;
            },
            async (stage, asked) =>
            {
                (await SignInStage.SoonAsync(asked)).ShouldBe(PartitionItem.Gap, $"{stage.Reader.Failure}");
                stage.Reader.Gap.ShouldBe(new Gap(GapReason.FilesContinuityUnproven, Position(2), Position(4)));
                (await ShouldFailAsync(stage.Reader)).Hub.ShouldNotBeNull().Question.ShouldBe(reply.Failure);
            }
        );
    }

    /// <summary>The program has had 2, and event 1 behind a good one ends the read.</summary>
    private static async Task ShouldEndAtOneAsync(PartitionReader reader)
    {
        CaptureFormatException error = await ShouldThrowAsync<CaptureFormatException>(reader);
        (error.Error, error.SequenceNumber, error.LastSequenceNumber, error.NewStart).ShouldBe(
            (CaptureError.SequenceNumberNotRising, 1, 2, null)
        );
        reader.Failure.ShouldBeNull();
    }

    /// <summary>The files' own error isn't one of those that go first: a listing that fails, or a new file that is damaged.</summary>
    [Theory]
    [InlineData("the strategy throws", "the listing")]
    [InlineData("no memory", "the listing")]
    [InlineData("the strategy throws", "!Damaged")]
    [InlineData("no memory", "!Damaged")]
    public Task ReadAsync_AQuestionFailsAndThenTheFiles_EndsWithTheQuestion(string what, string fails)
    {
        RangeReply reply = SilenceTests.EndsTheRead(what);
        bool isListing = fails is "the listing";
        return FailAtASwitchAsync(
            isListing ? "3" : fails,
            reply,
            comesFirst: true,
            (_, _) => isListing ? StoredPartition.Refusal(403, "AuthorizationFailure") : null,
            async (stage, asked) =>
            {
                (await SignInStage.SoonAsync(asked)).ShouldBe(PartitionItem.Failed);
                PartitionFailure failure = await ShouldFailAsync(stage.Reader);
                (failure.Hub?.Question, failure.Listing, failure.LastSequenceNumber).ShouldBe((reply.Failure, null, 2));
            }
        );
    }

    /// <summary>The program cancels just as the question has failed. Then it gets its own cancellation, and no error.</summary>
    [Fact]
    public Task ReadAsync_AQuestionFailsAndTheProgramCancels_IsCancelled() =>
        FailAtASwitchAsync(
            "3",
            SilenceTests.EndsTheRead("the strategy throws"),
            comesFirst: true,
            static (stage, _) =>
            {
                stage.Cancel();
                return null;
            },
            static async (stage, asked) =>
            {
                await SignInStage.UntilAsync(() => asked.IsCompleted);
                await ShouldThrowAsync<OperationCanceledException>(stage.Reader);
            }
        );

    /// <summary>
    /// The hub disagrees about the last event, and the program has heard of that. At a later check it does so again, and the strategy throws. The item for it doesn't come twice, so the failure comes alone.
    /// </summary>
    [Fact]
    public async Task ReadAsync_TheStrategyThrowsAtASecondDisagreement_EndsWithThatAlone()
    {
        NotedStrategy strategy = new();
        using Stage stage = new(["1 2"], HubWith(Held(1), Held(2, later: 5), Held(3))) { ForTheHub = strategy };
        stage.HubNames(1, 3, times: 2);

        await stage.PlayAsync(async () =>
        {
            await ShouldGiveAsync(stage.Reader, ReadOrigin.Files, 1, 2);
            await JoinedStartTests.ShouldGiveGapAsync(
                stage.Reader,
                new Gap(GapReason.PositionMismatch, Position(2), NextFound: null)
            );
            Task<PartitionItem> asked = await stage.AskAsync();
            strategy.ThrowsIn = "Ended";
            for (int steps = 0; !asked.IsCompleted; steps++)
            {
                steps.ShouldBeLessThan(200, "the hub is never asked again");
                await stage.PassAsync(asked, s_step);
            }

            (await SignInStage.SoonAsync(asked)).ShouldBe(PartitionItem.Failed);
            (await ShouldFailAsync(stage.Reader))
                .Hub.ShouldNotBeNull()
                .Tries.ShouldNotBeNull()
                .Exception.ShouldBeSameAs(strategy.Mistake);
        });
    }

    /// <summary>
    /// No file has come for the silence time, and the hub begins behind the last event. The strategy throws as it hears of that. The files were listed just before, so nobody has to be asked any more: the read goes live,
    /// says what is missing, and ends. The hub's event stays out (decision 0200, point 5).
    /// </summary>
    [Fact]
    public async Task ReadAsync_TheStrategyThrowsAtTheSwitchAfterAStall_SaysWhatIsMissingFirst()
    {
        NotedStrategy strategy = new();
        using Stage stage = new(["1 2 3"], HubWith(Held(5), Held(6))) { ForTheHub = strategy };

        await stage.PlayAsync(async () =>
        {
            await ShouldGiveAsync(stage.Reader, ReadOrigin.Files, 1, 2, 3);
            Task<PartitionItem> asked = await stage.AskAsync();
            strategy.ThrowsIn = "Ended";
            await stage.PassAsync(asked, Wait.Silence);

            (await SignInStage.SoonAsync(asked)).ShouldBe(PartitionItem.ModeChange, $"{stage.Reader.Failure}");
            stage.ShouldBeStalledAt(3);
            await stage.ShouldGiveGapAsync(GapReason.LivePositionMissing, 3, 5);
            (await ShouldFailAsync(stage.Reader))
                .Hub.ShouldNotBeNull()
                .Tries.ShouldNotBeNull()
                .Exception.ShouldBeSameAs(strategy.Mistake);
        });
    }

    /// <summary>The hub refuses the place of the files' last event, and the strategy throws as it hears of that. The refusal can mean another history, so the program hears of it. The read never goes live.</summary>
    [Fact]
    public async Task ReadAsync_TheStrategyThrowsAtTheRefusalOfASwitch_EndsWithTheRefusal()
    {
        NotedStrategy strategy = new();
        using Stage stage = new(["1 2 3"], HubWith(Held(5)), HubWith(Held(5)), HubWith(Held(1)))
        {
            ForTheHub = strategy,
        };

        await stage.PlayAsync(async () =>
        {
            await ShouldGiveAsync(stage.Reader, ReadOrigin.Files, 1, 2, 3);
            Task<PartitionItem> asked = await stage.AskAsync();
            strategy.ThrowsIn = "Ended";
            await stage.PassAsync(asked, Wait.Silence);

            (await SignInStage.SoonAsync(asked)).ShouldBe(PartitionItem.Failed);
            PartitionFailure failure = await ShouldFailAsync(stage.Reader);
            (failure.Hub?.Ending?.Kind, failure.Hub?.Tries, failure.LastSequenceNumber).ShouldBe(
                (HubEndingKind.PlaceRefused, null, 3)
            );
        });
    }

    /// <summary>
    /// The same as at a stall, but the first try to open the hub has failed since the files were listed. They would have to be listed once more before anything counts as missing (decision 0187, point 4). Nobody does that any more, so
    /// the failure comes alone.
    /// </summary>
    [Fact]
    public async Task ReadAsync_TheStrategyThrowsAtTheSwitchAfterAWait_EndsWithThatAlone()
    {
        NotedStrategy strategy = new();
        using Stage stage = new(["1 2"], HubWith(Held(1)), HubWith(Held(5)), HubWith(Held(6))) { ForTheHub = strategy };

        await stage.PlayAsync(async () =>
        {
            await ShouldGiveAsync(stage.Reader, ReadOrigin.Files, 1, 2);
            Task<PartitionItem> asked = await stage.AskAsync();
            // The next opening is that of the switch. Its second try goes out at once, so no listing lies between the two.
            stage.InsteadOfOpening = _ =>
            {
                stage.InsteadOfOpening = null;
                return Task.FromResult(new HubOpening(new HubEnding(HubEndingKind.ConnectionFailed, HubStep.Tcp)));
            };
            strategy.BeforeTry = next => strategy.ThrowsIn = next.FailedTries == 1 ? "Ended" : strategy.ThrowsIn;
            int openings = stage.Openings;
            await stage.PassAsync(asked, Wait.Silence);

            (await SignInStage.SoonAsync(asked)).ShouldBe(PartitionItem.Failed);
            (await ShouldFailAsync(stage.Reader))
                .Hub.ShouldNotBeNull()
                .Tries.ShouldNotBeNull()
                .Exception.ShouldBeSameAs(strategy.Mistake);
            stage.Openings.ShouldBe(openings + 2);
        });
    }

    /// <summary>A strategy that lets no try go out hasn't failed. So there is no check, and the read goes on in the files.</summary>
    [Fact]
    public async Task ReadAsync_TheStrategyRefusesACheckByChoice_GoesOnInTheFiles()
    {
        NotedStrategy strategy = new();
        using Stage stage = new(["1 2"], HubWith(Held(3))) { ForTheHub = strategy };

        await stage.PlayAsync(async () =>
        {
            await ShouldGiveAsync(stage.Reader, ReadOrigin.Files, 1, 2);
            int openings = stage.Openings;
            strategy.Most = 0;
            Task<PartitionItem> asked = await stage.AskAsync();
            stage.Openings.ShouldBe(openings);
            stage.Comes(1, "3");
            await stage.ShouldBringAsync(asked, PartitionItem.Events);
            stage.ShouldHave(ReadOrigin.Files, 3);
        });
    }

    /// <summary>
    /// The hub can't be opened for a check. The strategy gives up after one try, or its wait would go past the limit for the hub, or that limit is over. None of these is a failure of the strategy, and the read
    /// goes on in the files.
    /// </summary>
    [Theory]
    [InlineData("the strategy gives up")]
    [InlineData("the wait is too long")]
    [InlineData("the time is up")]
    public async Task ReadAsync_TheTriesOfACheckByChoiceAreOver_GoesOnInTheFiles(string why)
    {
        TimeSpan limit = TimeSpan.FromSeconds(3);
        NotedStrategy strategy = new();
        using Stage stage = new(["1 2"], HubWith(Held(3)))
        {
            ForTheHub = strategy,
            HubTimeout = why is "the strategy gives up" ? null : limit,
        };

        await stage.PlayAsync(async () =>
        {
            await ShouldGiveAsync(stage.Reader, ReadOrigin.Files, 1, 2);
            int openings = stage.Openings;
            strategy.Most = why is "the strategy gives up" ? 1 : long.MaxValue;
            strategy.Wait = why is "the wait is too long" ? TimeSpan.FromHours(1) : TimeSpan.Zero;
            stage.InsteadOfOpening = why is "the time is up"
                ? static stop => NeverOpensAsync(stop)
                : static _ =>
                    Task.FromResult(new HubOpening(new HubEnding(HubEndingKind.ConnectionFailed, HubStep.Tcp)));
            Task<PartitionItem> asked = stage.Reader.ReadAsync().AsTask();
            if (why is "the time is up")
            {
                await SignInStage.UntilAsync(() =>
                    (stage.Openings > openings && stage.Clock.Waiting == 2) || asked.IsCompleted
                );
                stage.Clock.Advance(limit);
            }
            await stage.RestAsync(asked);

            asked.IsCompleted.ShouldBeFalse($"{stage.Reader.Failure}");
            stage.Comes(1, "3");
            await stage.ShouldBringAsync(asked, PartitionItem.Events);
            stage.ShouldHave(ReadOrigin.Files, 3);
        });
    }

    /// <summary>Nothing says why it takes so long.</summary>
    private static async Task<HubOpening> NeverOpensAsync(CancellationToken stop)
    {
        TaskCompletionSource over = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await using (stop.Register(over.SetResult))
        {
            await over.Task;
        }
        return new HubOpening(new HubEnding(HubEndingKind.GivenUp, HubStep.Tcp));
    }

    /// <summary>
    /// The hub disagrees, and takes six seconds to say that it is ahead. That time isn't part of the silence, which begins only then: the read ends one silence time later, and not before.
    /// </summary>
    [Fact]
    public async Task ReadAsync_TheQuestionOfADisagreementTakesLong_IsNotCountedAsSilence()
    {
        HubStandIn disagrees = HubWith(Held(1), Held(2, later: 5), Held(3));
        using Stage stage = new(["1 2"], disagrees) { MayLook = true, Held = new(BackToFilesTests.Names(3)) };

        await stage.PlayAsync(async () =>
        {
            await ShouldGiveAsync(stage.Reader, ReadOrigin.Files, 1, 2);
            (await stage.Reader.ReadAsync()).ShouldBe(PartitionItem.Gap);
            Task<PartitionItem> asked = stage.Reader.ReadAsync().AsTask();
            SilenceTests.HeldQuestion question = stage.Held.ShouldNotBeNull();
            await SignInStage.UntilAsync(() => (question.Asked == 1 && stage.Clock.Waiting == 1) || asked.IsCompleted);
            stage.Clock.Advance(TimeSpan.FromSeconds(6));
            question.Reply(BackToFilesTests.Names(3));
            await stage.RestAsync(asked);

            await stage.PassAsync(asked, Wait.Silence - s_step);

            asked.IsCompleted.ShouldBeFalse("the silence isn't over");
            await stage.PassAsync(asked, s_step);
            (await SignInStage.SoonAsync(asked)).ShouldBe(PartitionItem.Failed);
            ShouldNameBoth(await ShouldFailAsync(stage.Reader), number: 2);
        });
    }

    /// <summary>
    /// The hub disagrees, and names 4 while a switch waits. Then a file ends the switch. As long as the hub disagrees, its numbers say nothing of the order, so 4 isn't remembered, and a file that goes from 3 to 5 is
    /// sound.
    /// </summary>
    [Fact]
    public async Task ReadAsync_AFileEndsTheSwitchWhileTheHubDisagrees_RemembersNothing()
    {
        HubStandIn disagrees = HubWith(Held(1), Held(2, later: 5), Held(3));
        HubStandIn then = EmptyHub(Held(2));
        using Stage stage = new(["1 2"], disagrees, disagrees, disagrees, disagrees, then)
        {
            MayLook = true,
            ForTheHub = LiveCaseTests.OneMoreTry(),
        };
        stage.HubNames(1, 4, times: 8);

        await stage.PlayAsync(async () =>
        {
            await ShouldGiveAsync(stage.Reader, ReadOrigin.Files, 1, 2);
            (await stage.Reader.ReadAsync()).ShouldBe(PartitionItem.Gap);
            Task<PartitionItem> asked = await stage.AskAsync();
            await stage.PassAsync(asked, Wait.Silence);
            await SwitchRestsAsync(stage, then, asked);
            for (int steps = 0; stage.Openings < 6; steps++)
            {
                steps.ShouldBeLessThan(60, "there is no second receiver");
                asked.IsCompleted.ShouldBeFalse($"{stage.Reader.Failure}");
                await SwitchCaseTests.PassAtSwitchAsync(then, stage.Clock, () => asked.IsCompleted, s_step);
            }

            stage.Comes(1, "3 | 5 6");
            await stage.ShouldBringAsync(asked, PartitionItem.Events);
            stage.ShouldHave(ReadOrigin.Files, 3);
            await ShouldGiveAsync(stage.Reader, ReadOrigin.Files, 5, 6);
        });
    }

    /// <summary>
    /// The strategy lets the check wait for an hour. The time for the check is up long before, so it is given up, and the strategy fails as it hears of that. The read had no use for that wait any more, so it
    /// goes on (decision 0187, point 8).
    /// </summary>
    [Fact]
    public async Task ReadAsync_TheStrategyFailsAsItHearsThatACheckWasGivenUp_GoesOnInTheFiles()
    {
        NotedStrategy strategy = new();
        using Stage stage = new(["1 2"], HubWith(Held(3))) { ForTheHub = strategy };

        await stage.PlayAsync(async () =>
        {
            await ShouldGiveAsync(stage.Reader, ReadOrigin.Files, 1, 2);
            int openings = stage.Openings;
            strategy.Heard.Clear();
            (strategy.Wait, strategy.ThrowsIn) = (TimeSpan.FromHours(1), "Ended");
            Task<PartitionItem> asked = stage.Reader.ReadAsync().AsTask();
            // The strategy's wait, and the time for the check.
            await SignInStage.UntilAsync(() =>
                (strategy.Heard.Count == 1 && stage.Clock.Waiting == 2) || asked.IsCompleted
            );
            stage.Clock.Advance(StoredPartition.AnswerTime);
            await stage.RestAsync(asked);

            strategy.Heard.Last().ShouldBe($"{TryResult.Abandoned}");
            stage.Openings.ShouldBe(openings);
            stage.Comes(1, "3");
            await stage.ShouldBringAsync(asked, PartitionItem.Events);
            stage.ShouldHave(ReadOrigin.Files, 3);
        });
    }

    /// <summary>
    /// The hub disagrees, and nothing shows that it is ahead of the files: it names their last event, or the partition is empty, or the question fails. So nothing shows that Capture has stalled. The read waits on for
    /// much longer than the silence time, and then gives the next file's event (decision 0187, point 12).
    /// </summary>
    [Theory]
    [InlineData("the last one")]
    [InlineData("nothing")]
    [InlineData("a failure")]
    public async Task ReadAsync_TheHubDisagreesAndIsNotAhead_WaitsForTheFiles(string answer)
    {
        using Stage stage = new(["1 2"], HubWith(Held(1), Held(2, later: 5)));
        for (int i = 0; i < 80; i++)
        {
            if (answer is "the last one")
            {
                stage.HubNames(1, 2);
            }
            else
            {
                stage.Question.Answer(
                    answer is "nothing"
                        ? new RangeReply(QuestionWay.Https, new RangeAnswer(Range: null))
                        : new RangeReply(QuestionWay.Https, QuestionFailure.GivenUp)
                );
            }
        }

        await stage.PlayAsync(async () =>
        {
            await ShouldGiveAsync(stage.Reader, ReadOrigin.Files, 1, 2);
            (await stage.Reader.ReadAsync()).ShouldBe(PartitionItem.Gap);
            Task<PartitionItem> asked = await stage.AskAsync();
            stage.Question.Asked.ShouldBe(1);
            await stage.PassAsync(asked, Wait.Silence * 3);
            // Behind each check, and never without one. The first opening was the look before the read's first event. An answer without an event can be old, so the hub is asked again each second of the answer time (decision 0192, point 3).
            int checks = stage.Openings - 1;
            int most = answer is "nothing" ? 8 : 1;
            stage.Question.Asked.ShouldBeInRange(answer is "nothing" ? checks * 7 : checks, checks * most);
            stage.Comes(1, "3");
            await stage.ShouldBringAsync(asked, PartitionItem.Events);
            stage.ShouldHave(ReadOrigin.Files, 3);
        });
    }

    /// <summary>Plays the read until it ends or a time long after the silence is over, and gives what has come. Each step of the clock is a small one.</summary>
    private static async Task<List<string>> PlayToTheEndAsync(Stage stage)
    {
        List<string> come = [];
        await stage.PlayAsync(async () =>
        {
            while (stage.Clock.GetElapsedTime(0) < Wait.Silence * 5)
            {
                Task<PartitionItem> asked = await stage.AskAsync();
                while (!asked.IsCompleted && stage.Clock.GetElapsedTime(0) < Wait.Silence * 5)
                {
                    await stage.PassAsync(asked, s_step);
                }
                if (!asked.IsCompleted)
                {
                    come.Add("waits");
                    return;
                }
                PartitionItem item = await asked;
                come.Add(
                    item switch
                    {
                        PartitionItem.Events => string.Join(
                            ' ',
                            stage.Reader.Events.Select(static one => one.SequenceNumber)
                        ),
                        PartitionItem.Gap =>
                            $"{stage.Reader.Gap.Reason} at {stage.Reader.Gap.LastKnown?.SequenceNumber}",
                        PartitionItem.Failed =>
                            $"mismatch of {stage.Reader.Failure?.Hub?.Mismatch?.Expected.Position.SequenceNumber}",
                        _ => $"{item}",
                    }
                );
                if (item is PartitionItem.Failed)
                {
                    return;
                }
            }
        });
        return come;
    }

    /// <summary>The files end with 3, and the hub has named 9. Then a check finds another 3, which the hub names as its newest event from then on. The 9 is forgotten, but not that the hub was ahead. The retained number 9 makes the reader attempt a switch after the files' silence time (decision 0192, point 4). The switch in this test returns the other 3 again, so the read ends with the mismatch error. If the hub has never named a later event, the read waits on.</summary>
    [Theory]
    [InlineData(9, "mismatch of 3")]
    [InlineData(3, "waits")]
    public async Task ReadAsync_TheHubNamedALaterEventBeforeItDisagreed_StillCountsAsAhead(long named, string end)
    {
        using Stage stage = new(["3"], HubWith(Held(3)), EmptyHub(Held(3)), HubWith(Held(3, later: 5)));
        stage.HubNames(named, named);
        stage.HubNames(3, 3, times: 40);

        List<string> come = await PlayToTheEndAsync(stage);

        come.ShouldBe(["3", "PositionMismatch at 3", end], string.Join(" | ", come));
        // One question behind each check, whatever the hub names.
        stage.Question.Asked.ShouldBeLessThan(stage.Openings);
    }

    /// <summary>The same with a hub that has only shown the 9, at the start of the read, and has never named it.</summary>
    [Theory]
    [InlineData(true, "mismatch of 3")]
    [InlineData(false, "waits")]
    public async Task ReadAsync_TheHubShowedALaterEventBeforeItDisagreed_StillCountsAsAhead(bool hasShown, string end)
    {
        using Stage stage = new(["3"], HubWith(Held(hasShown ? 9 : 3)), HubWith(Held(3, later: 5)));
        stage.HubNames(3, 3, times: 40);

        List<string> come = await PlayToTheEndAsync(stage);

        come.ShouldBe(["3", "PositionMismatch at 3", end], string.Join(" | ", come));
    }

    /// <summary>
    /// A start at second 15. The hub has shown 8 from just before it, and the files begin with 5. A check then finds another 5. So nothing that the hub has shown says what is missing in the files, and no gap item comes
    /// for the 8 (decisions 0062, point 3, and 0193, point 5).
    /// </summary>
    [Fact]
    public async Task ReadAsync_AtATimeAndTheHubThatShowedAnEarlierEventDisagrees_ForgetsThatEventToo()
    {
        HubStandIn first = HubWith(Held(4), Held(8, later: 6_999), Held(10, later: 6_000));
        first.Partition().BeginsEarlyAt = 8;
        using Stage stage = new(["5@15100"], first, HubWith(Held(5, later: 10_200)))
        {
            Start = new Start.AtTime(FileSketch.Moment.AddSeconds(15)),
        };
        HeldEvent newest = Held(10, later: 6_000);
        HeldEvent another = Held(5, later: 10_200);
        stage.Question.Answer(Names(4, newest));
        stage.Question.Answer(Names(4, newest));
        for (int i = 0; i < 8; i++)
        {
            stage.Question.Answer(Names(5, another));
        }

        await stage.PlayAsync(async () =>
        {
            await ShouldGiveAsync(stage.Reader, ReadOrigin.Files, 5);
            (await stage.Reader.ReadAsync()).ShouldBe(PartitionItem.Gap, $"{stage.Reader.Failure}");
            stage.Reader.Gap.Reason.ShouldBe(GapReason.PositionMismatch);
            Task<PartitionItem> asked = await stage.AskAsync();
            stage.Comes(1, "6@15500 10@16000");
            await stage.ShouldBringAsync(asked, PartitionItem.Events);
            stage.ShouldHave(ReadOrigin.Files, 6, 10);
        });

        static RangeReply Names(long oldest, HeldEvent last) =>
            new(QuestionWay.Https, new RangeAnswer(new PartitionRange(oldest, last.Number, last.Offset, last.Time)));
    }

    /// <summary>The hub disagrees and has named 9. Behind the next check it names only 4. As long as it disagrees, an answer isn't compared with those behind earlier checks, so the reader doesn't retry that question (decision 0192, point 3).</summary>
    [Fact]
    public async Task ReadAsync_TheHubDisagreesAndNamesLessThanBefore_IsNotAskedAgain()
    {
        HubStandIn disagrees = HubWith(Held(1), Held(2, later: 5));
        using Stage stage = new(["1 2"], disagrees, disagrees, EmptyHub(Held(2)));
        stage.HubNames(1, 9);
        stage.HubNames(1, 4, times: 9);

        await stage.PlayAsync(async () =>
        {
            await ShouldGiveAsync(stage.Reader, ReadOrigin.Files, 1, 2);
            (await stage.Reader.ReadAsync()).ShouldBe(PartitionItem.Gap);
            Task<PartitionItem> asked = await stage.AskAsync();
            stage.Question.Asked.ShouldBe(1);
            await stage.PassAsync(asked, Wait.BetweenChecks + StoredPartition.AnswerTime + Wait.BetweenLists);
            stage.Openings.ShouldBe(3);
            await stage.PassAsync(asked, TimeSpan.FromSeconds(4));
            stage.Question.Asked.ShouldBe(2);
        });
    }

    /// <summary>The program's own strategy has failed at the question, or there is no memory. That ends the read, although the read could do without the answer (decision 0187, point 11).</summary>
    [Theory]
    [InlineData("a strategy that throws")]
    [InlineData("no memory")]
    public async Task ReadAsync_TheQuestionOfADisagreementEndsTheRead_GivesTheGapItemAndThenTheError(string what)
    {
        using Stage stage = new(["1 2"], HubWith(Held(1), Held(2, later: 5)));
        stage.Question.Answer(SilenceTests.EndsTheRead(what));

        await stage.PlayAsync(async () =>
        {
            await ShouldGiveAsync(stage.Reader, ReadOrigin.Files, 1, 2);
            (await stage.Reader.ReadAsync()).ShouldBe(PartitionItem.Gap);
            LiveFailure failure = (await ShouldFailAsync(stage.Reader)).Hub.ShouldNotBeNull();
            failure.Mismatch.ShouldBeNull();
            RangeReply expected = SilenceTests.EndsTheRead(what);
            (failure.Question, failure.Tries?.Reason).ShouldBe((expected.Failure, expected.Token?.Reason));
            stage.Reader.Failure.ShouldNotBeNull().LastSequenceNumber.ShouldBe(2);
        });
    }

    /// <summary>The hub has another event 2, and another event 3 as well. The files bring theirs in between. The error has the two as they were when the disagreement was found.</summary>
    [Fact]
    public async Task ReadAsync_TheHubDisagreesAboutALaterEventToo_TheErrorNamesTheFirst()
    {
        using Stage stage = new(["1 2"], HubWith(Held(1), Held(2, later: 5), Held(3, later: 5)));
        stage.HubNames(1, 4, times: 6);

        await stage.PlayAsync(async () =>
        {
            await ShouldGiveAsync(stage.Reader, ReadOrigin.Files, 1, 2);
            (await stage.Reader.ReadAsync()).ShouldBe(PartitionItem.Gap);
            stage.Comes(1, "3");
            Task<PartitionItem> asked = await stage.AskAsync();
            await stage.ShouldBringAsync(asked, PartitionItem.Events);
            asked = await stage.AskAsync();
            await stage.PassAsync(asked, Wait.Silence);
            (await SignInStage.SoonAsync(asked)).ShouldBe(PartitionItem.Failed);
            ShouldNameBoth(await ShouldFailAsync(stage.Reader), number: 2, last: 3);
        });
    }

    /// <summary>A timer takes no more than some weeks. The read waits for longer in several goes.</summary>
    [Fact]
    public async Task ReadAsync_TheWaitIsLongerThanATimerTakes_WaitsAllTheSame()
    {
        TimeSpan days = TimeSpan.FromDays(100);
        using Stage stage = new(["1 2"], HubWith(Held(3))) { Times = new WaitTimes(days, days, days * 2) };

        await stage.PlayAsync(async () =>
        {
            await ShouldGiveAsync(stage.Reader, ReadOrigin.Files, 1, 2);
            Task<PartitionItem> asked = stage.Reader.ReadAsync().AsTask();
            for (int day = 0; day < 100; day++)
            {
                // The look at the hub before it has timers too.
                await SignInStage.UntilAsync(() =>
                    stage.Clock.WaitsFor(TimeSpan.FromDays(day + 1)) || asked.IsCompleted
                );
                if (day == 0)
                {
                    stage.Comes(1, "3");
                }
                (asked.IsCompleted, stage.Listings).ShouldBe((false, 2));
                stage.Clock.Advance(TimeSpan.FromDays(1));
            }
            (await SignInStage.SoonAsync(asked)).ShouldBe(PartitionItem.Events);
        });
    }

    /// <summary>A timer counts whole milliseconds. With none, the read would go round without a wait until the clock has moved.</summary>
    [Fact]
    public async Task ReadAsync_TheWaitIsShorterThanAMillisecond_WaitsForOne()
    {
        TimeSpan tick = TimeSpan.FromTicks(1);
        using Stage stage = new(["1 2 3"], HubWith(Held(5)))
        {
            Times = new WaitTimes(tick, tick, TimeSpan.FromHours(1)),
        };

        await stage.PlayAsync(async () =>
        {
            await ShouldGiveAsync(stage.Reader, ReadOrigin.Files, 1, 2, 3);
            // On another thread: a read that never waits would keep this one.
            Task<PartitionItem> asked = Task.Run(() => stage.Reader.ReadAsync().AsTask());
            // The look at the hub before it has timers too.
            await SignInStage.UntilAsync(() => stage.Clock.WaitsFor(TimeSpan.FromMilliseconds(1)) || asked.IsCompleted);
            asked.IsCompleted.ShouldBeFalse();
        });
    }
}
