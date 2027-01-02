using Shouldly;
using Spruit.EventHubs.Events;
using Spruit.EventHubs.Questions;
using Spruit.EventHubs.Reading;
using Spruit.EventHubs.Retries;
using Spruit.EventHubs.Tests.Live;
using Spruit.EventHubs.Tests.Storage;
using Xunit;
using static Spruit.EventHubs.Tests.Reading.BackToFilesTests;
using static Spruit.EventHubs.Tests.Reading.PartitionReaderTests;

#pragma warning disable VSTHRD003 // The tests start the read, move the clock, and wait for the read only then.

namespace Spruit.EventHubs.Tests.Reading;

/// <summary>
/// Capture has stalled, and the read goes to the hub. That one has removed all that it had by then, so it brings nothing at first (decision 0187, point 1). The shared cases have the plain ways through that.
/// </summary>
public sealed class SwitchAfterStallTests
{
    private static readonly TimeSpan s_step = TimeSpan.FromSeconds(0.25);

    /// <summary>The files end with 2. By then the hub has removed 1 to 3, so a check finds 4. Then the hub gets 5 and 6 too, and has none of them any more.</summary>
    private static Stage Stalled(params RangeReply[] replies) => Stalled(new Start.Earliest(), replies);

    private static Stage Stalled(Start start, params RangeReply[] replies)
    {
        SilenceTests.HeldQuestion question = new();
        for (int i = 0; i < replies.Length; i++)
        {
            question.Reply(replies[i], question: i + 1);
        }
        return new Stage
        {
            Hub = HubWith(Held(1), Held(2), Held(3), Held(4)),
            Question = question,
            Start = start,
            // No listing falls on the moment at which an answer time is over. So a test can tell whether that wait has been noted.
            Times = StoredPartition.Wait with { BetweenLists = TimeSpan.FromSeconds(0.75) },
        };
    }

    /// <summary>The read has given 1 and 2, the files have been silent for their time, and the switch waits at the hub.</summary>
    private static Task WhileItWaitsAsync(Stage stage, Func<PartitionReader, Task<PartitionItem>, Task> play) =>
        stage.PlayAsync(async reader =>
        {
            await ShouldGiveAsync(reader, ReadOrigin.Files, 1, 2);
            stage.Hub.Partition().ArriveAndAgeOut(3);
            Task<PartitionItem> asked = reader.ReadAsync().AsTask();
            await SignInStage.UntilAsync(() => SwitchCaseTests.WaitsInTheFiles(stage.Clock) || asked.IsCompleted);
            await ShouldGoOnAsync(reader, asked);
            stage.Hub.Partition().ArriveAndAgeOut(6, Held(5), Held(6));
            int before = stage.Hub.Openings.Count;
            for (int steps = 0; stage.Hub.OpenCalls == 0; steps++)
            {
                steps.ShouldBeLessThan(200, "the read never goes to the hub");
                // The silence ends between two listings, so the last wait in the files is cut short. Behind it, the switch sets the time of its next listing before it opens its receiver. That looks like one more wait in
                // the files, and a clock that moves then takes time away from the receiver.
                bool isLast =
                    stage.Clock.Next <= s_step
                    && stage.Clock.Limits[^1] < (stage.Times ?? StoredPartition.Wait).BetweenLists;
                stage.Clock.Advance(s_step);
                // The switch waits as long as the files do. So from its opening on, the clock stands still until it rests.
                await SignInStage.UntilAsync(() =>
                    (!isLast && SwitchCaseTests.WaitsInTheFiles(stage.Clock) && stage.Hub.Openings.Count == before)
                    || stage.Hub.OpenCalls == 1
                    || asked.IsCompleted
                );
                await ShouldGoOnAsync(reader, asked);
            }
            await SignInStage.UntilAsync(() =>
                SwitchCaseTests.RestsAtSwitch(stage.Hub, stage.Clock) || asked.IsCompleted
            );
            await ShouldGoOnAsync(reader, asked);
            await play(reader, asked);
        });

    /// <summary>The read has no item yet, and has not failed either. If it has, that comes out here, and no test waits for it in vain.</summary>
    private static Task<bool> PassStepAsync(Stage stage, Func<bool> isOver) =>
        SwitchCaseTests.PassStepAsync(
            stage.Hub,
            stage.Clock,
            () => stage.Listings,
            isOver,
            s_step,
            (stage.Times ?? StoredPartition.Wait).BetweenLists
        );

    private static async Task ShouldGoOnAsync(PartitionReader reader, Task<PartitionItem> asked)
    {
        if (asked.IsCompleted)
        {
            // What it has thrown comes out here.
            PartitionItem item = await asked;
            asked.IsCompleted.ShouldBeFalse($"{item} {reader.Failure}");
        }
    }

    /// <summary>Lets time go by in small steps. After each, the read has done what was due.</summary>
    private static async Task PassAsync(Stage stage, Task asked, TimeSpan time)
    {
        for (TimeSpan gone = TimeSpan.Zero; gone < time; gone += s_step)
        {
            asked.IsCompleted.ShouldBeFalse($"after {gone}");
            await SwitchCaseTests.PassAtSwitchAsync(stage.Hub, stage.Clock, () => asked.IsCompleted, s_step);
        }
    }

    /// <summary>
    /// Lets the answer time go by, and then a little more until something has come. The clock can move between two steps of the reader, and then what is due comes that much later. So a test counts the steps
    /// only up to the answer time, and waits for the rest by what comes.
    /// </summary>
    private static async Task PassUntilAsync(Stage stage, Task asked, Func<bool> hasCome)
    {
        await PassAsync(stage, asked, StoredPartition.AnswerTime - s_step);
        hasCome().ShouldBeFalse("the answer time isn't over");
        for (int steps = 0; !hasCome(); steps++)
        {
            steps.ShouldBeLessThan(8, "it never comes");
            await PassAsync(stage, asked, s_step);
        }
    }

    private static bool HasAsked(Stage stage, int times) => stage.Question.ShouldNotBeNull().Asked == times;

    private static async Task ShouldGoLiveAsync(PartitionReader reader, Task<PartitionItem> asked)
    {
        (await SignInStage.SoonAsync(asked)).ShouldBe(PartitionItem.ModeChange, $"{reader.Failure}");
        reader.ModeChange.ShouldBe(new ModeChange(ReadOrigin.Files, ReadOrigin.Live, ModeChangeReason.FilesStalled, 2));
    }

    /// <summary>What the hub can say that shows nothing: it has held a later event than 2 already.</summary>
    private static RangeReply Useless(string what) =>
        what switch
        {
            "the last event" => BackToFilesTests.Names(2),
            "a lower one" => BackToFilesTests.Names(1),
            "another one under its number" => new RangeReply(
                QuestionWay.Https,
                new RangeAnswer(new PartitionRange(1, 2, Held(2).Offset, Held(2, later: 5).Time))
            ),
            "never an event" => new RangeReply(QuestionWay.Https, new RangeAnswer(null)),
            _ => new RangeReply(QuestionWay.Https, QuestionFailure.RightRefused),
        };

    /// <summary>
    /// Such an answer opens no other receiver, and the read waits on. The hub is asked again after the silence time of a live link. By then it names 6, and a second receiver brings nothing either.
    /// </summary>
    [Theory]
    [InlineData("the last event")]
    [InlineData("a lower one")]
    [InlineData("another one under its number")]
    [InlineData("never an event")]
    [InlineData("no answer")]
    public async Task ReadAsync_TheAnswerShowsNothing_WaitsOnAndAsksAgain(string what)
    {
        Stage stage = Stalled(Useless(what), BackToFilesTests.Names(6));
        await WhileItWaitsAsync(stage, async (reader, asked) =>
        {
            int openings = stage.Hub.Openings.Count;
            await PassAsync(stage, asked, StoredPartition.AnswerTime + TimeSpan.FromSeconds(50));
            SilenceTests.HeldQuestion question = stage.Question.ShouldNotBeNull();
            (question.Asked, stage.Hub.Openings.Count, asked.IsCompleted).ShouldBe((1, openings, false));
            for (int steps = 0; question.Asked == 1; steps++)
            {
                steps.ShouldBeLessThan(200, "the hub isn't asked again");
                await PassAsync(stage, asked, s_step);
            }
            stage.Hub.Openings.Count.ShouldBe(openings + 1);
            await PassUntilAsync(stage, asked, () => asked.IsCompleted);

            await ShouldGoLiveAsync(reader, asked);
            await ShouldSayAsync(reader, GapReason.LivePositionMissing, last: 2, next: null);
        });
    }

    /// <summary>The hub names 2 as its newest event. After a silence of a live link, that would confirm the place. Here it doesn't, so 7 comes behind a gap item.</summary>
    [Fact]
    public async Task ReadAsync_TheAnswerNamesTheLastEvent_ConfirmsNothing()
    {
        Stage stage = Stalled(Useless("the last event"));
        await WhileItWaitsAsync(stage, async (reader, asked) =>
        {
            await PassUntilAsync(stage, asked, () => HasAsked(stage, 1));
            stage.Hub.Partition().Arrive(Held(7));

            await ShouldGoLiveAsync(reader, asked);
            await ShouldSayAsync(reader, GapReason.LivePositionMissing, last: 2, next: 7);
            await ShouldGiveAsync(reader, ReadOrigin.Live, 7);
        });
    }

    /// <summary>
    /// The read has waited since its last listing: for an answer time that brought a useless answer, for one of a second receiver, or for a receiver that broke. Just now a file with 3 to 6 has come, and the hub
    /// brings 7, or nothing any more. So the read lists once more, and goes on in that file (decision 0187, point 4).
    /// </summary>
    [Theory]
    [InlineData("a useless answer")]
    [InlineData("a second receiver")]
    [InlineData("a break")]
    public async Task ReadAsync_ItHasWaitedSinceTheLastListing_ListsTheFilesOnceMore(string wait)
    {
        Stage stage = Stalled(wait is "a useless answer" ? Useless("the last event") : BackToFilesTests.Names(6));
        await WhileItWaitsAsync(stage, async (reader, asked) =>
        {
            if (wait is "a break")
            {
                await PassAsync(stage, asked, TimeSpan.FromSeconds(1));
                stage.Comes("3 4 5 6");
                stage.Hub.BreakAnd(() => stage.Hub.Partition().Arrive(Held(7)));
            }
            else
            {
                await PassUntilAsync(stage, asked, () => HasAsked(stage, 1));
                if (wait is "a second receiver")
                {
                    await PassAsync(stage, asked, StoredPartition.AnswerTime - s_step);
                    stage.Comes("3 4 5 6");
                    for (int steps = 0; !asked.IsCompleted; steps++)
                    {
                        steps.ShouldBeLessThan(8, "the second receiver's time is never over");
                        await PassAsync(stage, asked, s_step);
                    }
                }
                else
                {
                    stage.Comes("3 4 5 6");
                    stage.Hub.Partition().Arrive(Held(7));
                }
            }

            (await SignInStage.SoonAsync(asked)).ShouldBe(PartitionItem.Events, $"{reader.Failure}");
            reader.Origin.ShouldBe(ReadOrigin.Files);
            reader.Events.Count.ShouldBe(4);
        });
    }

    /// <summary>
    /// The read goes on from a checkpoint at 2, and hasn't given an event yet. While a switch waits, the hub names 2, and then a file with 3 comes. The read has had 2 already, by its checkpoint, so it isn't one
    /// that the file lacks.
    /// </summary>
    [Theory]
    [InlineData(2, "3 4 5 6")]
    // This one lies behind the checkpoint's event, and the files lack it. So it belongs to the read, also before the first event.
    [InlineData(3, "4 5 6")]
    // The files have another event under its number.
    [InlineData(3, "3 4 5 6", 5)]
    public async Task ReadAsync_TheHubNamesAnEventBeforeTheFirstOne_IsMissedOnlyBehindTheCheckpoint(
        long named,
        string sketch,
        long later = 0
    )
    {
        HeldEvent newest = Held(named, later);
        RangeReply names = new(
            QuestionWay.Https,
            new RangeAnswer(new PartitionRange(1, named, newest.Offset, newest.Time))
        );
        Stage stage = Stalled(JoinedCheckpointTests.Resume(2), names);
        stage.Hub.Partition().ArriveAndAgeOut(3);
        await stage.PlayAsync(async reader =>
        {
            Task<PartitionItem> asked = reader.ReadAsync().AsTask();
            await SignInStage.UntilAsync(() =>
                SwitchCaseTests.WaitsInTheFiles(stage.Clock) || stage.Hub.OpenCalls == 1 || asked.IsCompleted
            );
            for (int steps = 0; !HasAsked(stage, 1); steps++)
            {
                steps.ShouldBeLessThan(400, "the switch never asks");
                await ShouldGoOnAsync(reader, asked);
                if (steps == 4)
                {
                    stage.Hub.Partition().ArriveAndAgeOut(6, Held(5), Held(6));
                }
                await PassStepAsync(stage, () => HasAsked(stage, 1) || asked.IsCompleted);
            }

            stage.Comes(sketch);
            for (int steps = 0; !asked.IsCompleted; steps++)
            {
                steps.ShouldBeLessThan(40, "the file is never listed");
                await SignInStage.UntilAsync(() => SwitchCaseTests.WaitsInTheFiles(stage.Clock) || asked.IsCompleted);
                stage.Clock.Advance(s_step);
            }

            if (later > 0)
            {
                (await asked).ShouldBe(PartitionItem.Gap, $"{reader.Failure}");
                reader.Gap.ShouldBe(new Gap(GapReason.KnownEventMissing, Position(2), Position(3)));
                await ShouldGiveAsync(reader, ReadOrigin.Files, 3, 4, 5, 6);
                return;
            }
            if (named > 2)
            {
                (await asked).ShouldBe(PartitionItem.Gap, $"{reader.Failure}");
                reader.Gap.ShouldBe(new Gap(GapReason.KnownEventMissing, Position(2), Position(4)));
                return;
            }
            (await asked).ShouldBe(PartitionItem.Events, $"{reader.Failure}");
            reader.Origin.ShouldBe(ReadOrigin.Files);
            reader.Events.Count.ShouldBe(4);
        });
    }

    /// <summary>The first receiver breaks after three seconds. The next one has the whole answer time, before the hub is asked.</summary>
    [Fact]
    public async Task ReadAsync_TheFirstReceiverBreaks_TheNextHasItsWholeAnswerTime()
    {
        Stage stage = Stalled(BackToFilesTests.Names(6));
        await WhileItWaitsAsync(stage, async (_, asked) =>
        {
            int openings = stage.Hub.Openings.Count;
            await PassAsync(stage, asked, TimeSpan.FromSeconds(3));
            stage.Hub.Current.Break();
            await SignInStage.UntilAsync(() =>
                stage.Hub.Openings.Count == openings + 1 && SwitchCaseTests.RestsAtSwitch(stage.Hub, stage.Clock)
            );

            await PassUntilAsync(stage, asked, () => HasAsked(stage, 1));
        });
    }

    /// <summary>The first receiver breaks, and the program's strategy lets no other try go out. The files have stalled, so the read can't do without the hub, and ends with that.</summary>
    [Fact]
    public async Task ReadAsync_TheStrategyGivesUpAtTheSwitch_EndsWithThat()
    {
        Stage stage = Stalled();
        await WhileItWaitsAsync(stage, async (reader, asked) =>
        {
            stage.Strategy.Most = 1;
            stage.Hub.Current.Break();

            (await SignInStage.SoonAsync(asked)).ShouldBe(PartitionItem.Failed);
            RequestEnd tries = reader.Failure.ShouldNotBeNull().Hub.ShouldNotBeNull().Tries.ShouldNotBeNull();
            tries.Reason.ShouldBe(RequestEndReason.GivenUp);
        });
    }

    /// <summary>
    /// The read is live after the switch. From then on, a silence is one like any other: if the hub names a lower number than the last one, that shows nothing by itself, and a new receiver looks. At the switch, it
    /// would not.
    /// </summary>
    [Fact]
    public async Task ReadAsync_TheHubNamesLessOnceTheReadIsLive_LooksWithANewReceiver()
    {
        Stage stage = Stalled(Useless("the last event"), BackToFilesTests.Names(2));
        await WhileItWaitsAsync(stage, async (reader, asked) =>
        {
            await PassUntilAsync(stage, asked, () => HasAsked(stage, 1));
            stage.Hub.Partition().Arrive(Held(7));
            await ShouldGoLiveAsync(reader, asked);
            await ShouldSayAsync(reader, GapReason.LivePositionMissing, last: 2, next: 7);
            await ShouldGiveAsync(reader, ReadOrigin.Live, 7);

            asked = reader.ReadAsync().AsTask();
            int openings = stage.Hub.Openings.Count;
            for (int steps = 0; !HasAsked(stage, 2); steps++)
            {
                steps.ShouldBeLessThan(20, "the hub is never asked");
                // Only the silence of a live link lasts longer than the answer time. While something else is under way, the clock stands still.
                TimeSpan? silence = null;
                await SignInStage.UntilAsync(() =>
                    HasAsked(stage, 2)
                    || (stage.Hub.OpenCalls == 1 && (silence = stage.Clock.Next) > StoredPartition.AnswerTime)
                );
                if (!HasAsked(stage, 2))
                {
                    stage.Clock.Advance(silence.GetValueOrDefault());
                }
            }
            // Wait for the replacement receiver to await messages before the test helper closes the reader.
            await SignInStage.UntilAsync(() =>
                (stage.Hub.Openings.Count > openings && stage.Hub.OpenCalls == 1) || asked.IsCompleted
            );
            asked.IsCompleted.ShouldBeFalse();
        });
    }

    /// <summary>
    /// The switch had brought 7, and was given up for a file with 3 to 6. The next file has come already, so no check finds 7 a second time: only the switch knows of it. If that file begins with 8, the gap item
    /// in front of it tells of 7. If 8 stands in the same file as 6, there can't be an item yet, and the read ends.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReadAsync_OnlyTheSwitchHasBroughtAnEvent_IsNotPassedInSilence(bool isInOneFile)
    {
        Stage stage = Stalled(Useless("the last event"));
        await WhileItWaitsAsync(stage, async (reader, asked) =>
        {
            await PassUntilAsync(stage, asked, () => HasAsked(stage, 1));
            stage.Comes(isInOneFile ? "3 4 5 6 | 8 9" : "3 4 5 6");
            if (!isInOneFile)
            {
                stage.Comes("8 9");
            }
            stage.Hub.Partition().Arrive(Held(7));
            (await SignInStage.SoonAsync(asked)).ShouldBe(PartitionItem.Events, $"{reader.Failure}");
            reader.Events.Count.ShouldBe(4);

            await ShouldSayAsync(reader, GapReason.KnownEventMissing, last: 6, next: 8);
            await ShouldGiveAsync(reader, ReadOrigin.Files, 8, 9);
        });
    }

    /// <summary>
    /// 7 comes from the second receiver. The read has waited since its last listing, so it lists once more. By now, there is a file with 3 to 6: the read goes on there, and 7 is remembered. A file that begins
    /// with 8 leaves it out, and the gap item says so.
    /// </summary>
    [Fact]
    public async Task ReadAsync_TheHubBringsAnEventAfterAWaitAndAFileIsThere_GoesOnInTheFilesAndRemembersIt()
    {
        Stage stage = Stalled(BackToFilesTests.Names(6));
        await WhileItWaitsAsync(stage, async (reader, asked) =>
        {
            await PassUntilAsync(stage, asked, () => HasAsked(stage, 1));
            stage.Comes("3 4 5 6");
            stage.Hub.Partition().Arrive(Held(7));

            (await SignInStage.SoonAsync(asked)).ShouldBe(PartitionItem.Events, $"{reader.Failure}");
            reader.Origin.ShouldBe(ReadOrigin.Files);
            reader.Events.Count.ShouldBe(4);
            stage.Hub.OpenReceivers.ShouldBe(0);
            asked = reader.ReadAsync().AsTask();
            await SignInStage.UntilAsync(() => SwitchCaseTests.WaitsInTheFiles(stage.Clock) || asked.IsCompleted);
            stage.Comes("8 9");
            await stage.WaitForAsync(asked);

            (await asked).ShouldBe(PartitionItem.Gap);
            reader.Gap.ShouldBe(new Gap(GapReason.KnownEventMissing, Position(6), Position(8)));
            await ShouldGiveAsync(reader, ReadOrigin.Files, 8, 9);
        });
    }

    /// <summary>The same, but that listing fails. Then it isn't settled that events are missing: neither a mode change nor a gap item comes, and the read ends with the listing's error.</summary>
    [Fact]
    public async Task ReadAsync_TheLastListingFails_EndsWithoutAModeChange()
    {
        Stage stage = Stalled(BackToFilesTests.Names(6));
        await WhileItWaitsAsync(stage, async (reader, asked) =>
        {
            await PassUntilAsync(stage, asked, () => HasAsked(stage, 1));
            stage.InsteadOfList = StoredPartition.Refusal(403, "AuthorizationFailure");
            stage.Hub.Partition().Arrive(Held(7));

            (await SignInStage.SoonAsync(asked)).ShouldBe(PartitionItem.Failed);
            reader.Failure.ShouldNotBeNull().Listing.ShouldNotBeNull();
        });
    }

    /// <summary>The program's own strategy throws in the question. That ends the read, as after a silence of the live link.</summary>
    [Fact]
    public async Task ReadAsync_TheStrategyThrowsInTheQuestion_EndsWithThat()
    {
        RangeReply thrown = SilenceTests.EndsTheRead("the strategy throws");
        Stage stage = Stalled(thrown);
        await WhileItWaitsAsync(stage, async (reader, asked) =>
        {
            await PassUntilAsync(stage, asked, () => asked.IsCompleted);

            (await SignInStage.SoonAsync(asked)).ShouldBe(PartitionItem.Failed);
            reader.Failure.ShouldNotBeNull().Hub.ShouldNotBeNull().Tries.ShouldBe(thrown.Token);
        });
    }

    /// <summary>The hub takes five seconds to open the second receiver. That time isn't taken from the one that it then has to bring something.</summary>
    [Fact]
    public async Task ReadAsync_TheSecondReceiverOpensLate_HasItsWholeAnswerTime()
    {
        Stage stage = Stalled(BackToFilesTests.Names(6));
        await WhileItWaitsAsync(stage, async (reader, asked) =>
        {
            TaskCompletionSource opens = new(TaskCreationOptions.RunContinuationsAsynchronously);
            bool isOpening = false;
            stage.BeforeOpening = () =>
            {
                Volatile.Write(ref isOpening, true);
                return opens.Task;
            };
            await PassAsync(stage, asked, StoredPartition.AnswerTime - s_step);
            // One timer is for the next listing, and one for the opening.
            bool RestsWhileItOpens() => Volatile.Read(ref isOpening) && stage.Clock.Waiting == 2;
            for (TimeSpan gone = TimeSpan.Zero; gone < TimeSpan.FromSeconds(5); gone += s_step)
            {
                stage.Clock.Advance(s_step);
                await SignInStage.UntilAsync(() => RestsWhileItOpens() || asked.IsCompleted);
                await ShouldGoOnAsync(reader, asked);
            }
            opens.SetResult();
            await SignInStage.UntilAsync(() =>
                SwitchCaseTests.RestsAtSwitch(stage.Hub, stage.Clock) || asked.IsCompleted
            );

            await PassUntilAsync(stage, asked, () => asked.IsCompleted);

            await ShouldGoLiveAsync(reader, asked);
            await ShouldSayAsync(reader, GapReason.LivePositionMissing, last: 2, next: null);
        });
    }

    /// <summary>The second receiver breaks before its time is over. That begins anew: it takes one that brings nothing, an answer, and another one, before the read says that all has gone.</summary>
    [Fact]
    public async Task ReadAsync_TheSecondReceiverBreaks_BeginsAnew()
    {
        Stage stage = Stalled(BackToFilesTests.Names(6), BackToFilesTests.Names(6));
        await WhileItWaitsAsync(stage, async (reader, asked) =>
        {
            int openings = stage.Hub.Openings.Count;
            await PassUntilAsync(stage, asked, () => HasAsked(stage, 1));
            await PassAsync(stage, asked, TimeSpan.FromSeconds(1));
            stage.Hub.Openings.Count.ShouldBe(openings + 1);
            stage.Hub.Current.Break();
            await SignInStage.UntilAsync(() =>
                stage.Hub.Openings.Count == openings + 2 && SwitchCaseTests.RestsAtSwitch(stage.Hub, stage.Clock)
            );

            await PassUntilAsync(stage, asked, () => HasAsked(stage, 2));
            asked.IsCompleted.ShouldBeFalse("one more empty receiver isn't enough");
            stage.Hub.Openings.Count.ShouldBe(openings + 3);
            await PassUntilAsync(stage, asked, () => asked.IsCompleted);

            await ShouldGoLiveAsync(reader, asked);
            await ShouldSayAsync(reader, GapReason.LivePositionMissing, last: 2, next: null);
        });
    }

    /// <summary>The switch has asked the hub, and has no answer yet. Nobody lets time go by any more.</summary>
    private static async Task WhileItAsksAsync(Stage stage, Func<PartitionReader, Task<PartitionItem>, Task> play) =>
        await WhileItWaitsAsync(stage, async (reader, asked) =>
        {
            await PassAsync(stage, asked, StoredPartition.AnswerTime - s_step);
            for (int steps = 0; !HasAsked(stage, 1); steps++)
            {
                steps.ShouldBeLessThan(8, "the hub is never asked");
                // Not a step further: with the next listing, the wait would be settled.
                await SwitchCaseTests.PassAtSwitchAsync(
                    stage.Hub,
                    stage.Clock,
                    () => asked.IsCompleted || HasAsked(stage, 1),
                    s_step
                );
                await ShouldGoOnAsync(reader, asked);
            }
            await play(reader, asked);
        });

    /// <summary>The answer time is over, and while the hub is asked, its receiver brings 7. The read has waited, so it lists the files once more before it says that 3 to 6 are missing. By now a file has them.</summary>
    [Fact]
    public async Task ReadAsync_TheHubBringsAnEventWhileItIsAsked_ListsTheFilesOnceMore()
    {
        Stage stage = Stalled();
        await WhileItAsksAsync(stage, async (reader, asked) =>
        {
            stage.Comes("3 4 5 6");
            stage.Hub.Partition().Arrive(Held(7));

            (await SignInStage.SoonAsync(asked)).ShouldBe(PartitionItem.Events, $"{reader.Failure}");
            (reader.Origin, reader.Events.Count).ShouldBe((ReadOrigin.Files, 4));
        });
    }

    /// <summary>The same, but the files have been listed since the answer time was over, while the hub still hadn't answered. So the read hasn't waited since, and doesn't list them another time.</summary>
    [Fact]
    public async Task ReadAsync_TheFilesWereListedWhileTheHubIsAsked_GoesLiveWithoutAnotherListing()
    {
        Stage stage = Stalled();
        await WhileItAsksAsync(stage, async (reader, asked) =>
        {
            int listings = stage.Listings;
            stage.Clock.Advance(stage.Clock.Next.ShouldNotBeNull());
            await SignInStage.UntilAsync(() => stage.Listings > listings);
            stage.Hub.Partition().Arrive(Held(7));

            await ShouldGoLiveAsync(reader, asked);
            stage.Listings.ShouldBe(listings + 1);
            await ShouldSayAsync(reader, GapReason.LivePositionMissing, last: 2, next: 7);
        });
    }

    /// <summary>The files have stalled, and the hub goes on with an event whose time or offset can't be used. No file has come that could have it. So it is due now, and its error ends the read.</summary>
    [Theory]
    [InlineData(UnusableFirstEventTests.Lack.Time)]
    [InlineData(UnusableFirstEventTests.Lack.Offset)]
    public async Task ReadAsync_TheHubGoesOnWithAnEventThatCannotBeUsedAfterAStall_EndsWithItsError(
        UnusableFirstEventTests.Lack lack
    )
    {
        Stage stage = Stalled(BackToFilesTests.Names(6));
        await WhileItWaitsAsync(stage, async (reader, asked) =>
        {
            await PassUntilAsync(stage, asked, () => HasAsked(stage, 1));
            stage.Hub.Partition().Arrive(UnusableFirstEventTests.Lacking(lack, 7));

            (await SignInStage.SoonAsync(asked)).ShouldBe(PartitionItem.Failed);
            (reader.Failure?.Hub?.Error?.SequenceNumber).ShouldBe(7);
        });
    }

    /// <summary>While the files are listed, the hub's answer comes, or its event. The list has a file that lacks it. So the switch ends, and the read has to know of it all the same.</summary>
    [Theory]
    [InlineData(false, "3 4 5 7", 6)]
    [InlineData(true, "3 4 5 6 8", 7)]
    // Without a time or an offset that can be used, it is known by its number.
    [InlineData(true, "3 4 5 6 8", 7, UnusableFirstEventTests.Lack.Time)]
    [InlineData(true, "3 4 5 6 8", 7, UnusableFirstEventTests.Lack.Offset)]
    public async Task ReadAsync_TheHubShowsAnEventWhileTheFilesAreListed_IsNotPassedInSilence(
        bool isBrought,
        string sketch,
        long shown,
        UnusableFirstEventTests.Lack? lack = null
    )
    {
        Stage stage = Stalled();
        await WhileItAsksAsync(stage, async (reader, asked) =>
        {
            stage.Comes(sketch);
            bool hasShown = false;
            stage.Before = _ =>
            {
                if (!hasShown)
                {
                    hasShown = true;
                    if (isBrought)
                    {
                        stage
                            .Hub.Partition()
                            .Arrive(lack is { } what ? UnusableFirstEventTests.Lacking(what, shown) : Held(shown));
                    }
                    else
                    {
                        stage.Question.ShouldNotBeNull().Reply(BackToFilesTests.Names(shown));
                    }
                }
                return Task.CompletedTask;
            };
            await PartitionOpenAgainTests.PassTimersAsync(stage.Clock, () => asked.IsCompleted);

            (await asked).ShouldBe(PartitionItem.Events, $"{reader.Failure}");
            reader.Events[^1].SequenceNumber.ShouldBe(shown - 1);
            await ShouldTellAsync(reader, ReadOrigin.Files, last: shown - 1, shown + 1);
        });
    }

    /// <summary>The receiver breaks, and the strategy has been asked about another try. Otherwise it would hear of the break only later, and perhaps only as the look is given up.</summary>
    private static async Task BreakAsync(Stage stage)
    {
        int asked = stage.Strategy.Numbers.Count;
        stage.Hub.Current.Break();
        await SignInStage.UntilAsync(() => stage.Strategy.Numbers.Count > asked);
    }

    /// <summary>Lets this happen as the files are listed next, and then the list has a file that ends the switch.</summary>
    private static void WhenListed(Stage stage, Action happens)
    {
        stage.Comes("3 4 5 6");
        bool hasHappened = false;
        stage.Before = _ =>
        {
            if (!hasHappened)
            {
                hasHappened = true;
                happens();
            }
            return Task.CompletedTask;
        };
    }

    /// <summary>
    /// While the files are listed, the program's own strategy throws in the question to the hub. Or its wait before another try is over by then, and it throws as it is asked whether that one may go out. The list has a
    /// file, so the read could do without the hub. But the program has to hear of its mistake, and the read ends with that.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ReadAsync_TheStrategyThrowsWhileTheFilesAreListed_EndsWithThat(bool isInTheQuestion)
    {
        Stage stage = Stalled();
        await WhileItAsksAsync(stage, async (reader, asked) =>
        {
            TimeSpan wait = TimeSpan.FromSeconds(5);
            if (!isInTheQuestion)
            {
                stage.Strategy.Wait = wait;
                await BreakAsync(stage);
            }
            WhenListed(stage, () =>
            {
                if (isInTheQuestion)
                {
                    stage.Question.ShouldNotBeNull().Reply(SilenceTests.EndsTheRead("the strategy throws"));
                }
                else
                {
                    stage.Strategy.ThrowsIn = "MaySend";
                    stage.Clock.Advance(wait);
                }
            });
            await PartitionOpenAgainTests.PassTimersAsync(stage.Clock, () => asked.IsCompleted);

            (await asked).ShouldBe(PartitionItem.Failed);
            RequestEnd tries = reader.Failure.ShouldNotBeNull().Hub.ShouldNotBeNull().Tries.ShouldNotBeNull();
            tries.Reason.ShouldBe(RequestEndReason.StrategyThrew);
        });
    }

    /// <summary>
    /// The receiver has broken. The strategy lets no other try go out for now, and by the time the files have been listed, it gives up. That is no mistake. The list has a file, so the read goes on there without the
    /// hub.
    /// </summary>
    [Fact]
    public async Task ReadAsync_TheStrategyGivesUpWhileTheFilesAreListed_GoesOnInTheFiles()
    {
        Stage stage = Stalled();
        await WhileItAsksAsync(stage, async (reader, asked) =>
        {
            stage.Strategy.MayGo = false;
            await BreakAsync(stage);
            WhenListed(stage, () =>
            {
                stage.Strategy.Most = 1;
                // The pause after its no is over, so it is asked again.
                stage.Clock.Advance(TimeSpan.FromSeconds(1));
            });
            await PartitionOpenAgainTests.PassTimersAsync(stage.Clock, () => asked.IsCompleted);

            (await asked).ShouldBe(PartitionItem.Events, $"{reader.Failure}");
            (reader.Origin, reader.Events.Count).ShouldBe((ReadOrigin.Files, 4));
        });
    }

    /// <summary>
    /// The hub names 6, and then 9. Each time, the receiver that looks for it breaks. The next answer is an old one and names 2, which the read has had. That says nothing of 6, which a file then lacks.
    /// </summary>
    [Fact]
    public async Task ReadAsync_AnOldAnswerNamesAnEventThatTheReadHasHad_TheLowestToComeIsStillRemembered()
    {
        Stage stage = Stalled(BackToFilesTests.Names(6), BackToFilesTests.Names(9), Useless("the last event"));
        await WhileItWaitsAsync(stage, async (reader, asked) =>
        {
            for (int answer = 1; answer <= 2; answer++)
            {
                int openings = stage.Hub.Openings.Count;
                await PassUntilAsync(stage, asked, () => HasAsked(stage, answer));
                await PassAsync(stage, asked, TimeSpan.FromSeconds(1));
                stage.Hub.Current.Break();
                await SignInStage.UntilAsync(() =>
                    stage.Hub.Openings.Count == openings + 2 && SwitchCaseTests.RestsAtSwitch(stage.Hub, stage.Clock)
                );
            }
            await PassUntilAsync(stage, asked, () => HasAsked(stage, 3));
            stage.Comes("3 4 5 7");
            await PartitionOpenAgainTests.PassTimersAsync(stage.Clock, () => asked.IsCompleted);

            (await asked).ShouldBe(PartitionItem.Events, $"{reader.Failure}");
            reader.Events.Count.ShouldBe(3);
            await ShouldTellAsync(reader, ReadOrigin.Files, last: 5, 7);
        });
    }

    /// <summary>
    /// The switch had brought 7, and was given up for a file with 3 to 6. Then the hub removes all that it has. The next switch finds nothing, and its item tells of everything up to the hub's next event, so of 7
    /// too. So 10 comes without another word.
    /// </summary>
    [Fact]
    public async Task ReadAsync_AnItemWithoutANextEventFollows_ItCoversWhatASwitchHadBrought()
    {
        Stage stage = Stalled(Useless("the last event"), BackToFilesTests.Names(7));
        await WhileItWaitsAsync(stage, async (reader, asked) =>
        {
            await PassUntilAsync(stage, asked, () => HasAsked(stage, 1));
            stage.Comes("3 4 5 6");
            stage.Hub.Partition().Arrive(Held(7));
            (await SignInStage.SoonAsync(asked)).ShouldBe(PartitionItem.Events, $"{reader.Failure}");
            stage.Hub.Partition().ArriveAndAgeOut(7);

            asked = reader.ReadAsync().AsTask();
            await SignInStage.UntilAsync(() => SwitchCaseTests.WaitsInTheFiles(stage.Clock) || asked.IsCompleted);
            for (int steps = 0; !asked.IsCompleted; steps++)
            {
                steps.ShouldBeLessThan(400, "the read never goes to the hub");
                await PassStepAsync(stage, () => asked.IsCompleted);
            }
            (await asked).ShouldBe(PartitionItem.ModeChange, $"{reader.Failure}");
            await ShouldSayAsync(reader, GapReason.LivePositionMissing, last: 6, next: null);
            stage.Hub.Partition().Arrive(Held(10));
            await ShouldGiveAsync(reader, ReadOrigin.Live, 10);
        });
    }

    /// <summary>The hub has only named 6 when a file ends the switch. It is remembered beside the 4 that the check had found, so the file must not go past it.</summary>
    [Fact]
    public async Task ReadAsync_AFileEndsTheSwitchAndLacksTheNamedEvent_SaysSo()
    {
        Stage stage = Stalled(BackToFilesTests.Names(6));
        await WhileItWaitsAsync(stage, async (reader, asked) =>
        {
            await PassUntilAsync(stage, asked, () => HasAsked(stage, 1));
            stage.Comes("3 4 5 | 7");
            for (int steps = 0; !asked.IsCompleted; steps++)
            {
                steps.ShouldBeLessThan(8, "the files are never listed");
                await PassAsync(stage, asked, s_step);
            }

            (await asked).ShouldBe(PartitionItem.Events, $"{reader.Failure}");
            reader.Events.Count.ShouldBe(3);
            await ShouldTellAsync(reader, ReadOrigin.Files, last: 5, 7);
        });
    }

    /// <summary>A new file without an event comes while the switch waits. It ends nothing: the switch waits on until a file brings an event, or until the hub has nothing more to show.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ReadAsync_AFileWithoutAnEventComesWhileTheSwitchWaits_WaitsOn(bool anotherFileComes)
    {
        Stage stage = Stalled(BackToFilesTests.Names(6));
        await WhileItWaitsAsync(stage, async (reader, asked) =>
        {
            int openings = stage.Hub.Openings.Count;
            stage.Comes("");
            await PassAsync(stage, asked, TimeSpan.FromSeconds(2));
            stage.Hub.Openings.Count.ShouldBe(openings);
            if (anotherFileComes)
            {
                stage.Comes("3 4 5 6");
            }
            for (int steps = 0; !asked.IsCompleted; steps++)
            {
                steps.ShouldBeLessThan(200, "the switch never ends");
                await PassAsync(stage, asked, s_step);
            }

            if (anotherFileComes)
            {
                (await asked).ShouldBe(PartitionItem.Events, $"{reader.Failure}");
                reader.Origin.ShouldBe(ReadOrigin.Files);
                reader.Events.Count.ShouldBe(4);
            }
            else
            {
                await ShouldGoLiveAsync(reader, asked);
                await ShouldSayAsync(reader, GapReason.LivePositionMissing, last: 2, next: null);
                stage.Hub.Partition().Arrive(Held(7));
                await ShouldGiveAsync(reader, ReadOrigin.Live, 7);
            }
        });
    }
}
