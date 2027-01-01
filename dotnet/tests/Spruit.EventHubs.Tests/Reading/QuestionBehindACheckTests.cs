using Shouldly;
using Spruit.EventHubs.Events;
using Spruit.EventHubs.Live;
using Spruit.EventHubs.Questions;
using Spruit.EventHubs.Reading;
using Spruit.EventHubs.Tests.Live;
using Spruit.EventHubs.Tests.Storage;
using Xunit;
using static Spruit.EventHubs.Tests.Reading.BackToFilesTests;
using static Spruit.EventHubs.Tests.Reading.PartitionReaderTests;

#pragma warning disable VSTHRD003 // The tests start the read, do something else meanwhile, and wait for it only then.

namespace Spruit.EventHubs.Tests.Reading;

/// <summary>
/// The files end with 2, and the hub has removed it. So each check brings nothing, and the reader asks the hub for its newest event behind it (decision 0192). What the hub says and how often it is asked is up to each test.
/// </summary>
public sealed class QuestionBehindACheckTests
{
    private readonly SetClock _clock = new();
    private readonly HubStandIn _hub = HubWith(Held(1), Held(2));

    /// <summary>The answer time of the last check is over at this moment, in ticks. The question behind it begins no sooner, so its own limit is another one.</summary>
    private long _checkEnds;
    private readonly List<StoredEntry> _files = [File(0, "1 2")];

    private static StoredEntry File(int index, string sketch) =>
        new(StoredPartition.NameAt(index), FileSketch.Of(sketch).InAList(index).Bytes.ToArray());

    /// <summary>Gives its replies one after the other, and the last one from then on. Notes when it is asked.</summary>
    private sealed class Replies(SetClock clock, params RangeReply[] replies) : IHubQuestion
    {
        private readonly Lock _gate = new();
        private readonly List<TimeSpan> _asked = [];

        /// <summary>When it was asked so far.</summary>
        public TimeSpan[] Asked
        {
            get
            {
                lock (_gate)
                {
                    return [.. _asked];
                }
            }
        }

        public Task<RangeReply> AskAsync(RangeQuestion question, CancellationToken stop)
        {
            lock (_gate)
            {
                _asked.Add(clock.GetElapsedTime(0));
                return Task.FromResult(replies[Math.Min(_asked.Count, replies.Length) - 1]);
            }
        }
    }

    /// <summary>The hub can be reached for the look before the first event, and never again.</summary>
    private sealed class AwayAfterTheLook(HubStandIn hub) : IHubConnector
    {
        private int _openings;

        public int Openings => Volatile.Read(ref _openings);

        public async Task<HubOpening> OpenAsync(ReceiverRequest request, CancellationToken stop) =>
            Interlocked.Increment(ref _openings) == 1
                ? await hub.OpenAsync(request, stop)
                : new HubOpening(new HubEnding(HubEndingKind.Busy, HubStep.OpeningLink, HubCondition.ServerBusy));
    }

    private static RangeReply Fails(QuestionFailure why) => new(QuestionWay.Https, why);

    /// <summary>Gives the files' events, and then lets the test play the wait behind them.</summary>
    private async Task PlayAsync(
        IHubQuestion question,
        Func<PartitionReader, Task<PartitionItem>, Task> play,
        IHubConnector? hub = null,
        CancellationToken? stop = null
    )
    {
        PartitionRead how = new()
        {
            HubStrategy = LiveCaseTests.OneMoreTry(),
            HubQuestion = question,
            Stop = stop,
        };
        await StoredPartition.JoinAsync(_files, how, hub ?? _hub, most: 100, _clock, async (opened, _) =>
        {
            PartitionReader reader = opened.ShouldNotBeNull();
            await ShouldGiveAsync(reader, ReadOrigin.Files, 1, 2);
            _hub.Partition().AgeOut(2);
            _hub.OnOpen = () =>
                Volatile.Write(ref _checkEnds, (_clock.GetElapsedTime(0) + StoredPartition.AnswerTime).Ticks);
            await play(reader, reader.ReadAsync().AsTask());
            reader.Close();
        });
        _hub.OpenReceivers.ShouldBe(0);
    }

    private Task PassAsync(Task asked, TimeSpan until) =>
        PassTimersAsync(() => asked.IsCompleted || _clock.GetElapsedTime(0) >= until);

    /// <summary>
    /// Lets the time go by from one timer to the next. A longer one than between two questions or two listings counts only if a check waits for its receiver, or while the test holds an answer back. Otherwise the read is about to set
    /// a shorter one.
    /// </summary>
    private async Task PassTimersAsync(Func<bool> hasCome, Func<bool>? isHeld = null)
    {
        for (int steps = 0; !hasCome(); steps++)
        {
            steps.ShouldBeLessThan(1_000, "it never comes");
            TimeSpan? next = null;
            await SignInStage.UntilAsync(() =>
                hasCome()
                || (next = _clock.Next) <= RepeatedQuestion.Between
                || (
                    next <= StoredPartition.AnswerTime
                    && (
                        next + _clock.GetElapsedTime(0) == TimeSpan.FromTicks(Volatile.Read(ref _checkEnds))
                        || isHeld?.Invoke() is true
                    )
                )
            );
            if (hasCome())
            {
                // The time that was read belongs to what was there before.
                return;
            }
            _clock.Advance(next.GetValueOrDefault());
        }
    }

    /// <summary>The read goes live after the silence, and its gap item says that events behind 2 are missing.</summary>
    private async Task ShouldGoLiveAsync(PartitionReader reader, Task<PartitionItem> asked)
    {
        await PassTimersAsync(() => asked.IsCompleted);
        (await asked).ShouldBe(PartitionItem.ModeChange, $"{reader.Failure}");
        reader.ModeChange.ShouldBe(new ModeChange(ReadOrigin.Files, ReadOrigin.Live, ModeChangeReason.FilesStalled, 2));
        await ShouldSayAsync(reader, GapReason.LivePositionMissing, last: 2, next: null);
    }

    /// <summary>The first two answers don't count: the questions fail, or the answers are older than the files' last event, or they name no event. So the reader asks again, a second later each time, and the third answer shows that the hub is ahead (decision 0192, point 3).</summary>
    [Theory]
    [InlineData("busy")]
    [InlineData("older")]
    [InlineData("no event")]
    public async Task ReadAsync_AnotherTryCanHelp_AsksAgainASecondLater(string first)
    {
        RangeReply useless = first switch
        {
            "busy" => Fails(QuestionFailure.Busy),
            "older" => BackToFilesTests.Names(1),
            _ => new RangeReply(QuestionWay.Https, new RangeAnswer(Range: null)),
        };
        Replies question = new(_clock, useless, useless, BackToFilesTests.Names(9));

        await PlayAsync(question, ShouldGoLiveAsync);

        question.Asked[0].ShouldBe(StoredPartition.AnswerTime, "the check is over then");
        (question.Asked[1] - question.Asked[0]).ShouldBe(TimeSpan.FromSeconds(1));
        (question.Asked[2] - question.Asked[1]).ShouldBe(TimeSpan.FromSeconds(1));
        (question.Asked[3] - question.Asked[2]).ShouldBeGreaterThan(StoredPartition.Wait.BetweenChecks);
    }

    /// <summary>The hub refuses the question, or there is no token for it. That shows nothing. The read goes on, and only the next check brings another question.</summary>
    [Theory]
    [InlineData("refused")]
    [InlineData("no token")]
    public async Task ReadAsync_AnotherTryCannotHelp_AsksOnlyBehindTheNextCheck(string what)
    {
        Replies question = new(
            _clock,
            Fails(what is "refused" ? QuestionFailure.RightRefused : QuestionFailure.NoToken)
        );
        using CancellationTokenSource program = CancellationTokenSource.CreateLinkedTokenSource(
            TestContext.Current.CancellationToken
        );

        await PlayAsync(
            question,
            async (reader, asked) =>
            {
                await PassAsync(asked, StoredPartition.Wait.Silence * 3);
                asked.IsCompleted.ShouldBeFalse($"{reader.Failure}");
                await program.CancelAsync();
                await Should.ThrowAsync<OperationCanceledException>(() => SignInStage.SoonAsync(asked));
            },
            stop: program.Token
        );

        question.Asked.Length.ShouldBeGreaterThan(2);
        question
            .Asked.Zip(question.Asked.Skip(1), static (one, next) => next - one)
            .ShouldAllBe(static between => between > StoredPartition.Wait.BetweenChecks);
    }

    /// <summary>The hub has named 9. Behind the next check it names only 4, and then only 6. Those answers are old, so the reader asks again for one answer time. All the same the hub has named 4, so a file that goes from 3 to 5 says that it is missing (decision 0192, points 3 and 4).</summary>
    [Fact]
    public async Task ReadAsync_AnAnswerIsOlderThanAnEarlierOne_ItsNameCountsAllTheSame()
    {
        Replies question = new(_clock, BackToFilesTests.Names(9), BackToFilesTests.Names(4), BackToFilesTests.Names(6));

        await PlayAsync(question, async (reader, asked) =>
        {
            await PassTimersAsync(() => asked.IsCompleted || question.Asked.Length > 1);
            _files.Add(File(1, "3 5"));
            await PassTimersAsync(() => asked.IsCompleted);

            (await asked).ShouldBe(PartitionItem.Events, $"{reader.Failure}");
            reader.Events.Select(static one => one.SequenceNumber).ShouldBe([3]);
            await ShouldSayAsync(reader, GapReason.KnownEventMissing, last: 3, next: 5);
        });

        // At once, and then each second as long as the answer time lasts. In its last second, a question can begin or not.
        TimeSpan first = question.Asked[1];
        question
            .Asked.Skip(1)
            .Select(one => (one - first).TotalSeconds)
            .Where(static one => one < 6)
            .ShouldBe([0, 1, 2, 3, 4, 5]);
        (question.Asked[^1] - first).ShouldBeLessThanOrEqualTo(StoredPartition.AnswerTime);
    }

    /// <summary>One answer names two events behind the files' last one: 4 as the hub's oldest, and 9 as its newest. A file that goes from 3 to 5 says that 4 is missing (decision 0192, point 4).</summary>
    [Fact]
    public async Task ReadAsync_TheOldestEventOfTheAnswerIsLaterToo_IsKnown()
    {
        HeldEvent newest = Held(9);
        Replies question = new(
            _clock,
            new RangeReply(QuestionWay.Https, new RangeAnswer(new PartitionRange(4, 9, newest.Offset, newest.Time)))
        );

        await PlayAsync(question, async (reader, asked) =>
        {
            await PassTimersAsync(() => asked.IsCompleted || question.Asked.Length == 1);
            _files.Add(File(1, "3 5"));
            await PassTimersAsync(() => asked.IsCompleted);

            (await asked).ShouldBe(PartitionItem.Events, $"{reader.Failure}");
            reader.Events.Select(static one => one.SequenceNumber).ShouldBe([3]);
            await ShouldSayAsync(reader, GapReason.KnownEventMissing, last: 3, next: 5);
        });
    }

    /// <summary>The hub has named 6, and then a file brings 3. The hub has that one, so the read goes live, and the next event is 7. The stream has gone on in the files since the hub named 6, so it is known to be missing, and nobody asks the hub about the jump (decision 0191, point 4).</summary>
    [Fact]
    public async Task ReadAsync_TheFilesGoOnAndThenTheHubGoesPastTheNamedEvent_SaysThatItIsKnown()
    {
        Replies question = new(_clock, BackToFilesTests.Names(6), BackToFilesTests.Names(7));

        await PlayAsync(question, async (reader, asked) =>
        {
            await PassTimersAsync(() => asked.IsCompleted || question.Asked.Length == 1);
            _hub.Partition().Arrive(Held(3), Held(7));
            _files.Add(File(1, "3"));
            await PassTimersAsync(() => asked.IsCompleted);
            (await asked).ShouldBe(PartitionItem.Events, $"{reader.Failure}");
            reader.Events.Select(static one => one.SequenceNumber).ShouldBe([3]);

            Task<PartitionItem> next = reader.ReadAsync().AsTask();
            await PassTimersAsync(() => next.IsCompleted);
            (await next).ShouldBe(PartitionItem.ModeChange, $"{reader.Failure}");
            reader.ModeChange.Reason.ShouldBe(ModeChangeReason.CaughtUp);
            await ShouldSayAsync(reader, GapReason.KnownEventMissing, last: 3, next: 7);
            await ShouldGiveAsync(reader, ReadOrigin.Live, 7);
        });

        question.Asked.Length.ShouldBe(1);
    }

    /// <summary>No answer comes, and meanwhile a file does. The reader gives the question up after one answer time, and lists the files only then (decision 0192, point 6).</summary>
    [Fact]
    public async Task ReadAsync_NoAnswerComes_ListsTheFilesAfterOneAnswerTime()
    {
        ScriptedQuestion question = new();

        await PlayAsync(question, async (reader, asked) =>
        {
            await PassTimersAsync(() => asked.IsCompleted || question.Asked == 1);
            _files.Add(File(1, "3"));
            await PassTimersAsync(
                () => asked.IsCompleted,
                () => question.Asked > question.Answered && _files.Count == 2
            );

            (await asked).ShouldBe(PartitionItem.Events, $"{reader.Failure}");
            reader.Events.Select(static one => one.SequenceNumber).ShouldBe([3]);
        });

        question.Asked.ShouldBe(1);
        _clock
            .GetElapsedTime(0)
            .ShouldBeInRange(
                StoredPartition.AnswerTime * 2,
                (StoredPartition.AnswerTime * 2) + StoredPartition.Wait.BetweenLists
            );
    }

    /// <summary>The program's own strategy has failed at the question, or there is no memory. That ends the read (decision 0192, point 6).</summary>
    [Theory]
    [InlineData("the strategy throws")]
    [InlineData("no memory")]
    public async Task ReadAsync_TheStrategyThrowsOrThereIsNoMemory_EndsTheRead(string what)
    {
        RangeReply reply = SilenceTests.EndsTheRead(what is "no memory" ? what : "a strategy that throws");

        await PlayAsync(new Replies(_clock, reply), async (reader, asked) =>
        {
            await PassTimersAsync(() => asked.IsCompleted);

            (await asked).ShouldBe(PartitionItem.Failed);
            PartitionFailure failure = reader.Failure.ShouldNotBeNull();
            LiveFailure ofHub = failure.Hub.ShouldNotBeNull();
            (ofHub.Question, ofHub.Tries?.Reason, failure.LastSequenceNumber).ShouldBe(
                (reply.Failure, reply.Token?.Reason, 2)
            );
        });
    }

    /// <summary>The program cancels while the hub is asked. That is a cancellation, and nothing is left behind.</summary>
    [Fact]
    public async Task ReadAsync_CancelledDuringTheQuestion_IsCancelled()
    {
        ScriptedQuestion question = new();
        using CancellationTokenSource program = CancellationTokenSource.CreateLinkedTokenSource(
            TestContext.Current.CancellationToken
        );

        await PlayAsync(
            question,
            async (reader, asked) =>
            {
                await PassTimersAsync(() => asked.IsCompleted || question.Asked == 1);
                await program.CancelAsync();

                await Should.ThrowAsync<OperationCanceledException>(() => SignInStage.SoonAsync(asked));
                reader.Failure.ShouldBeNull();
            },
            stop: program.Token
        );

        await SignInStage.UntilAsync(() => _clock.Waiting == 0);
    }

    /// <summary>The hub can't be reached when the time of the check is over. So nobody could answer, and the reader doesn't ask (decision 0192, point 2).</summary>
    [Fact]
    public async Task ReadAsync_TheHubIsAway_AsksNothing()
    {
        Replies question = new(_clock, BackToFilesTests.Names(9));
        AwayAfterTheLook hub = new(_hub);

        await PlayAsync(
            question,
            async (_, asked) =>
            {
                await PassTimersAsync(() => asked.IsCompleted || hub.Openings > 4);
                asked.IsCompleted.ShouldBeFalse();
                _files.Add(File(1, "3"));
                await PassTimersAsync(() => asked.IsCompleted);
                (await asked).ShouldBe(PartitionItem.Events);
            },
            hub
        );

        question.Asked.ShouldBeEmpty();
    }
}
