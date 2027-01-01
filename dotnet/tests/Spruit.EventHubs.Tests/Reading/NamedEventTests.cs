using Shouldly;
using Spruit.EventHubs.Events;
using Spruit.EventHubs.Questions;
using Spruit.EventHubs.Reading;
using Spruit.EventHubs.Tests.Live;
using Spruit.EventHubs.Tests.Storage;
using Xunit;
using static Spruit.EventHubs.Tests.Reading.BackToFilesTests;
using static Spruit.EventHubs.Tests.Reading.PartitionReaderTests;

namespace Spruit.EventHubs.Tests.Reading;

/// <summary>
/// The hub names an event as its newest one, and no receiver ever brings it. Then the read goes on in the files. If they lack it too, the read must not go past it without a sign (decision 0187, point 6).
/// </summary>
public sealed class NamedEventTests
{
    /// <summary>A read that starts at 3, in the hub. It has named this event by then. Nothing is in the files yet.</summary>
    private static Stage FromThreeOn(long named, long? later = null)
    {
        SilenceTests.HeldQuestion question = new(later is { } other ? BackToFilesTests.Names(other) : null);
        question.Reply(BackToFilesTests.Names(named));
        Stage stage = new()
        {
            Question = question,
            Hub = HubWith(Held(3)),
            Start = new Start.AtNumber(3),
        };
        stage.Files.Clear();
        return stage;
    }

    /// <summary>The hub has another event for the read than the one that it has named. Both are remembered.</summary>
    [Theory]
    [InlineData(5, "3 4 6 7", 5L, new long[0])]
    [InlineData(8, "3 4 5 6 7 | 9", 8L, new long[] { 4, 5, 6, 7 })]
    [InlineData(8, "3 4 5 6 7 | 8 9", null, new long[] { 4, 5, 6, 7 })]
    public async Task ReadAsync_TheHubHasNamedOneAndGivesAnother_RemembersBoth(
        long named,
        string sketch,
        long? missed,
        long[] before
    )
    {
        Stage stage = FromThreeOn(named);
        await stage.PlayAsync(async reader =>
        {
            await ShouldGiveAsync(reader, ReadOrigin.Live, 3);
            stage.Comes(sketch);
            stage.Then = HubWith(Held(6));
            stage.Hub.Current.Break();

            await ShouldGoBackAsync(reader, 3);
            if (before.Length > 0)
            {
                await ShouldGiveAsync(reader, ReadOrigin.Files, before);
            }
            if (missed is { } one)
            {
                (await ShouldFailAsync(reader)).Missed.ShouldBe(Position(one));
                return;
            }
            await ShouldGiveAsync(reader, ReadOrigin.Files, 8, 9);
        });
    }

    /// <summary>The hub names 7, and then 9 while 7 is still to come. Once 7 has come, 9 takes its place.</summary>
    [Fact]
    public async Task ReadAsync_TheLowerNamedEventHasCome_TheHigherOneIsStillRemembered()
    {
        Stage stage = FromThreeOn(7, later: 9);
        await stage.PlayAsync(async reader =>
        {
            await ShouldGiveAsync(reader, ReadOrigin.Live, 3);
            // A hole: at that, the hub names 9.
            stage.Hub.Partition().Arrive(Held(5));
            await ShouldGiveAsync(reader, ReadOrigin.Live, 5);
            stage.Hub.Partition().Arrive(Held(7));
            await ShouldGiveAsync(reader, ReadOrigin.Live, 7);
            stage.Comes("7 | 10");
            stage.Then = HubWith(Held(1), Held(2));
            stage.Hub.Current.Break();

            await ShouldGoBackAsync(reader, 7);
            (await ShouldFailAsync(reader)).Missed.ShouldBe(Position(9));
        });
    }

    /// <summary>Two are ahead when the read goes back. The files have the lower one and lack the higher one, in one block or behind it.</summary>
    [Theory]
    [InlineData("5 | 6 7 8 | 10", new long[] { 6, 7, 8 })]
    [InlineData("5 | 6 7 8 10", new long[0])]
    public async Task ReadAsync_TwoNamedEventsAreAhead_TheFilesMustNotGoPastEither(string sketch, long[] before)
    {
        Stage stage = FromThreeOn(6, later: 9);
        await stage.PlayAsync(async reader =>
        {
            await ShouldGiveAsync(reader, ReadOrigin.Live, 3);
            stage.Hub.Partition().Arrive(Held(5));
            await ShouldGiveAsync(reader, ReadOrigin.Live, 5);
            stage.Comes(sketch);
            stage.Then = HubWith(Held(1), Held(2));
            stage.Hub.Current.Break();

            await ShouldGoBackAsync(reader, 5);
            if (before.Length > 0)
            {
                await ShouldGiveAsync(reader, ReadOrigin.Files, before);
            }
            (await ShouldFailAsync(reader)).Missed.ShouldBe(Position(9));
        });
    }

    /// <summary>The hub has named 6, and at the hole in front of 5 it names 9. In a silence, it names 5, the last event of the read. That is no event to come, so 6 stays the lowest one. The files lack it.</summary>
    [Fact]
    public async Task ReadAsync_AnAnswerInASilenceNamesTheLastEvent_TheLowestToComeIsStillRemembered()
    {
        SilenceTests.HeldQuestion question = new();
        question.Reply(BackToFilesTests.Names(6));
        question.Reply(BackToFilesTests.Names(9), question: 2);
        question.Reply(BackToFilesTests.Names(5), question: 3);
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
            await ShouldGiveAsync(reader, ReadOrigin.Live, 5);
            Task<PartitionItem> asked = reader.ReadAsync().AsTask();
            // Only the silence of a live link lasts longer than the answer time.
            TimeSpan? silence = null;
            await SignInStage.UntilAsync(() =>
                (stage.Hub.OpenCalls == 1 && (silence = stage.Clock.Next) > StoredPartition.AnswerTime)
                || asked.IsCompleted
            );
            asked.IsCompleted.ShouldBeFalse($"{reader.Failure}");
            stage.Clock.Advance(silence.GetValueOrDefault());
            await SignInStage.UntilAsync(() =>
                (question.Asked == 3 && stage.Clock.Next > StoredPartition.AnswerTime) || asked.IsCompleted
            );
            stage.Comes("5 | 7 8 9");
            stage.Then = HubWith(Held(1), Held(2));
            stage.Hub.Current.Break();

            (await SignInStage.SoonAsync(asked)).ShouldBe(PartitionItem.ModeChange, $"{reader.Failure}");
            (await ShouldFailAsync(reader)).Missed.ShouldBe(Position(6));
        });
    }

    /// <summary>
    /// The start asks the hub, and the read then begins in the files. The event that the hub has named there is remembered, unless it lies in front of the one with which the read begins: that is for the rules of
    /// the start.
    /// </summary>
    [Theory]
    [InlineData(false, 6, "2 4 5 | 7 8", 6L)]
    [InlineData(true, 6, "2 4 5 | 7 8", 6L)]
    [InlineData(false, 7, "2 4 5 | 7 8", null)]
    [InlineData(false, 5, "2 4 5 | 7 8", null)]
    public async Task ReadAsync_TheHubHasNamedAnEventAtTheStart_IsRememberedInTheFiles(
        bool isAtATime,
        long named,
        string sketch,
        long? missed
    )
    {
        SilenceTests.HeldQuestion question = new(BackToFilesTests.Names(named));
        question.Reply(BackToFilesTests.Names(named));
        Stage stage = new()
        {
            Question = question,
            Hub = HubWith(Held(4)),
            Start = isAtATime ? new Start.AtTime(Position(3).EnqueuedTime) : new Start.AtNumber(3),
        };
        stage.Files.Clear();
        stage.Comes(sketch);
        await stage.PlayAsync(async reader =>
        {
            await ShouldGiveAsync(reader, ReadOrigin.Files, 4, 5);
            if (missed is { } one)
            {
                (await ShouldFailAsync(reader)).Missed.ShouldBe(Position(one));
                return;
            }
            await ShouldGiveAsync(reader, ReadOrigin.Files, 7, 8);
        });
    }

    /// <summary>The read has come to 3, which the hub had named. Then the hub names 8, and later 10. So the lower one ahead is 8, and not the one that has come.</summary>
    [Fact]
    public async Task ReadAsync_ThreeAreNamedAndTheFirstHasCome_TheSecondIsRemembered()
    {
        SilenceTests.HeldQuestion question = new();
        question.Reply(BackToFilesTests.Names(3));
        question.Reply(BackToFilesTests.Names(8), question: 2);
        question.Reply(BackToFilesTests.Names(10), question: 3);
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
            // Two holes, and an answer at each.
            stage.Hub.Partition().Arrive(Held(5));
            await ShouldGiveAsync(reader, ReadOrigin.Live, 5);
            stage.Hub.Partition().Arrive(Held(7));
            await ShouldGiveAsync(reader, ReadOrigin.Live, 7);
            stage.Comes("7 | 9 10 11");
            stage.Then = HubWith(Held(1), Held(2));
            stage.Hub.Current.Break();

            await ShouldGoBackAsync(reader, 7);
            (await ShouldFailAsync(reader)).Missed.ShouldBe(Position(8));
        });
    }

    /// <summary>
    /// The live read jumps from 3 to 9. The first answer names 8, so it is older than 9, and the hub is asked again. By the next one, all up to 8 has gone, and the read goes back to the files. They lack 8, which the
    /// hub had.
    /// </summary>
    [Fact]
    public async Task ReadAsync_AnAnswerAtAJumpWasTooOld_WhatItNamedIsRemembered()
    {
        SilenceTests.HeldQuestion question = new();
        question.Reply(BackToFilesTests.Names(3));
        question.Reply(BackToFilesTests.Names(8), question: 2);
        question.Reply(
            new RangeReply(QuestionWay.Https, new RangeAnswer(new PartitionRange(9, 9, Held(9).Offset, Held(9).Time))),
            question: 3
        );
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
            stage.Comes("3 4");
            stage.Comes("9 10");
            stage.Hub.Partition().ArriveAndAgeOut(8, Held(9));
            Task<PartitionItem> asked = reader.ReadAsync().AsTask();
            await SignInStage.UntilAsync(() =>
                (
                    question.Asked == 2
                    && stage.Clock.WaitsFor(TimeSpan.FromTicks(stage.Clock.GetTimestamp()) + RepeatedQuestion.Between)
                ) || asked.IsCompleted
            );
            asked.IsCompleted.ShouldBeFalse($"{reader.Failure}");
            stage.Clock.Advance(RepeatedQuestion.Between);

            (await SignInStage.SoonAsync(asked)).ShouldBe(PartitionItem.ModeChange, $"{reader.Failure}");
            await ShouldGiveAsync(reader, ReadOrigin.Files, 4);
            await ShouldSayAsync(reader, GapReason.KnownEventMissing, last: 4, next: 9);
            await ShouldGiveAsync(reader, ReadOrigin.Files, 9, 10);
        });
    }

    /// <summary>The files lack the last event too, and go on with 6. Their gap item tells of all in front of that, so also of the 5 that the hub has named.</summary>
    [Fact]
    public async Task ReadAsync_AGapItemOfTheFilesCoversTheNamedEvent_NothingMoreIsSaid()
    {
        Stage stage = FromThreeOn(5);
        await stage.PlayAsync(async reader =>
        {
            await ShouldGiveAsync(reader, ReadOrigin.Live, 3);
            stage.Comes("6 7 | 8");
            stage.Then = HubWith(Held(8));
            stage.Hub.Current.Break();

            await ShouldGoBackAsync(reader, 3);
            await ShouldSayAsync(reader, GapReason.FilesPositionMissing, last: 3, next: 6);
            await ShouldGiveAsync(reader, ReadOrigin.Files, 6, 7);
        });
    }

    /// <summary>A read in the files. At its start, the hub has named 8.</summary>
    private static Stage InTheFiles(RangeReply? later = null)
    {
        SilenceTests.HeldQuestion question = new();
        question.Reply(BackToFilesTests.Names(8));
        // The hub's first event lies behind the start's number, so it is asked what it has removed.
        question.Reply(BackToFilesTests.Names(8), question: 2);
        if (later is not null)
        {
            question.Reply(later, question: 3);
        }
        Stage stage = new()
        {
            Question = question,
            Hub = HubWith(Held(4)),
            Start = new Start.AtNumber(3),
        };
        stage.Files.Clear();
        stage.Comes("2 4 5");
        return stage;
    }

    /// <summary>The first file ends with 5, and the next one begins with 9. The hub has only named 8. The item for the jump goes past that one, so it says that a known event is missing.</summary>
    [Fact]
    public async Task ReadAsync_TheItemBetweenTwoFilesGoesPastTheNamedEvent_SaysThatItIsKnown()
    {
        Stage stage = InTheFiles();
        stage.Comes("9 10");
        await stage.PlayAsync(static async reader =>
        {
            await ShouldGiveAsync(reader, ReadOrigin.Files, 4, 5);
            await ShouldSayAsync(reader, GapReason.KnownEventMissing, last: 5, next: 9);
            await ShouldGiveAsync(reader, ReadOrigin.Files, 9, 10);
        });
    }

    /// <summary>
    /// The files run out, and a check finds 9 in the hub. That doesn't take the place of the 8 that the hub had named at the start. If the hub disagrees instead, its numbers say nothing of the order, and 8 is
    /// forgotten.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReadAsync_ACheckFollows_TheNamedEventStaysUnlessTheHubDisagrees(bool disagrees)
    {
        // Behind a check that finds another event, the hub is asked how far it goes.
        Stage stage = InTheFiles(later: disagrees ? BackToFilesTests.Names(5) : null);
        await stage.PlayAsync(async reader =>
        {
            await ShouldGiveAsync(reader, ReadOrigin.Files, 4, 5);
            stage.Then = HubWith(disagrees ? Held(5, later: 5) : Held(9));
            if (disagrees)
            {
                await ShouldSayAsync(reader, GapReason.PositionMismatch, last: 5, next: null);
            }
            Task<PartitionItem> asked = reader.ReadAsync().AsTask();
            await SignInStage.UntilAsync(() => SwitchCaseTests.WaitsInTheFiles(stage.Clock) || asked.IsCompleted);
            stage.Comes("6 7 9");
            await stage.WaitForAsync(asked);

            if (disagrees)
            {
                (await asked).ShouldBe(PartitionItem.Events, $"{reader.Failure}");
                reader.Events.Count.ShouldBe(3);
                return;
            }
            (await asked).ShouldBe(PartitionItem.Failed);
            (reader.Failure.ShouldNotBeNull().Missed).ShouldBe(Position(8));
        });
    }

    /// <summary>
    /// At the start, the hub has named 8. The files end with 5, and by then the hub has removed everything. So no check finds anything, but the read knows that the hub was ahead. After the silence of the files, it
    /// goes to the hub and says what is missing, and doesn't list the files for ever.
    /// </summary>
    [Fact]
    public async Task ReadAsync_TheHubHasNamedALaterEventAndThenRemovedAll_GoesLiveAfterTheSilence()
    {
        Stage stage = InTheFiles(later: BackToFilesTests.Names(8));
        await stage.PlayAsync(async reader =>
        {
            await ShouldGiveAsync(reader, ReadOrigin.Files, 4, 5);
            HubStandIn empty = HubWith(Held(8));
            empty.Partition().AgeOut(8);
            stage.Then = empty;
            Task<PartitionItem> asked = reader.ReadAsync().AsTask();
            await PartitionOpenAgainTests.PassTimersAsync(stage.Clock, () => asked.IsCompleted);

            (await asked).ShouldBe(PartitionItem.ModeChange, $"{reader.Failure}");
            reader.ModeChange.ShouldBe(
                new ModeChange(ReadOrigin.Files, ReadOrigin.Live, ModeChangeReason.FilesStalled, 5)
            );
            await ShouldSayAsync(reader, GapReason.LivePositionMissing, last: 5, next: null);
        });
    }

    /// <summary>The read goes live, and the hub jumps over the 8 that it had named. What that means is for the hub's own reader to say, by its item. The read goes on.</summary>
    [Fact]
    public async Task ReadAsync_TheHubItselfGoesPastTheNamedEvent_SaysSoByItsOwnItem()
    {
        Stage stage = InTheFiles(later: new RangeReply(QuestionWay.Https, QuestionFailure.RightRefused));
        await stage.PlayAsync(async reader =>
        {
            await ShouldGiveAsync(reader, ReadOrigin.Files, 4, 5);
            stage.Then = HubWith(Held(5), Held(9));
            await ShouldSwitchAsync(reader, 5);

            await ShouldSayAsync(reader, GapReason.LiveContinuityUnproven, last: 5, next: 9);
            await ShouldGiveAsync(reader, ReadOrigin.Live, 9);
        });
    }
}
