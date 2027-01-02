using Shouldly;
using Spruit.EventHubs.Events;
using Spruit.EventHubs.Live;
using Spruit.EventHubs.Questions;
using Spruit.EventHubs.Reading;
using Spruit.EventHubs.Tests.Live;
using Xunit;
using static Spruit.EventHubs.Tests.Reading.JoinedStartTests;
using static Spruit.EventHubs.Tests.Reading.PartitionReaderTests;
using static Spruit.EventHubs.Tests.Reading.UnusableFirstEventTests;

namespace Spruit.EventHubs.Tests.Reading;

/// <summary>
/// What the shared cases (<see cref="SwitchCaseTests"/>) don't show of a start at which the hub's event has a lower number than the files' one and is more than ten seconds later (decision 0162). If nothing
/// else is said, the event with the number n was enqueued at the second n.
/// </summary>
public sealed class AnotherHistoryTests
{
    private static Gap Mismatch(EventPosition? lastKnown = null) =>
        new(GapReason.PositionMismatch, lastKnown, NextFound: null);

    private static async Task ShouldEndByAsync(
        PartitionReader reader,
        EventPosition inFiles,
        EventPosition inHub,
        string offsetInHub
    )
    {
        PartitionFailure failure = await ShouldFailAsync(reader);
        failure.ShouldBe(
            new PartitionFailure
            {
                Beginnings = new BeginningsDiffer(
                    new Reference(inFiles, FileSketch.OffsetOf($"{inFiles.SequenceNumber}")),
                    inHub,
                    offsetInHub
                ),
            }
        );
    }

    /// <summary>
    /// The files go from 2 to 7, and the hub gives 5. The numbers 3 and 4 can have been removed, so the hub would be asked for that. Not so if the two show two histories: that ends the read, without a question
    /// and without another item, and no receiver stays open behind the item.
    /// </summary>
    [Theory]
    [InlineData(true, false, true)]
    [InlineData(false, false, true)]
    [InlineData(true, true, true)]
    [InlineData(true, false, false)]
    [InlineData(false, false, false)]
    public async Task ReadAsync_TheHubBeginsLowerAndLater_IsAskedOnceOnlyIfThatIsAnotherHistory(
        bool isAtANumber,
        bool isUnreadable,
        bool isAnother
    )
    {
        long later = isAnother ? 12_001 : 12_000;
        HubStandIn hub = HubWith(isUnreadable ? Unreadable(5, later) : Held(5, later), Held(9, later: 20_000));
        ScriptedQuestion question = Answers((5, 9), (5, 9));
        Stage stage = new(["2 7 8"], hub, question);

        await stage.PlayAsync(
            isAtANumber ? new Start.AtNumber(3) : new Start.AtTime(Position(3).EnqueuedTime),
            async reader =>
            {
                if (!isAnother)
                {
                    await ShouldGiveGapAsync(
                        reader,
                        new Gap(GapReason.StartUnavailable, LastKnown: null, Position(5, later), Requested: 3)
                    );
                    await ShouldGiveAsync(reader, ReadOrigin.Live, 5);
                    return;
                }
                await ShouldGiveGapAsync(reader, Mismatch());
                hub.OpenReceivers.ShouldBe(0);
                await ShouldEndByAsync(reader, Position(7), Position(5, later), FileSketch.OffsetOf("5"));
            }
        );

        question.Asked.ShouldBe(isAnother ? 1 : 2);
    }

    /// <summary>
    /// The files begin with 7, and the hub goes on with 20, thirteen seconds later. Within one history that is so as a rule. So the hub is asked what it has removed, and says by then that 5 and 6 have gone.
    /// </summary>
    [Fact]
    public async Task ReadAsync_TheHubBeginsHigherAndMuchLater_IsStillAskedWhatIsMissing()
    {
        ScriptedQuestion question = Answers((4, 30), (20, 30));
        Stage stage = new(["7 8"], HubWith(Held(4), Held(20), Held(30)), question);

        await stage.PlayAsync(new Start.AtNumber(5), static async reader =>
        {
            await ShouldGiveGapAsync(
                reader,
                new Gap(GapReason.StartUnavailable, LastKnown: null, Position(7), Requested: 5)
            );
            await ShouldGiveAsync(reader, ReadOrigin.Files, 7, 8);
        });

        question.Asked.ShouldBe(2);
    }

    /// <summary>The same, and the offset of the hub's event can't be used. Under another number, nothing is compared then, so the other rules hold: the item for the start, and then the error for that event.</summary>
    [Fact]
    public async Task ReadAsync_TheHubBeginsLowerAndLaterWithoutAnOffset_EndsWithItsError()
    {
        HubStandIn hub = HubWith(Lacking(Lack.Offset, 5, later: 12_001), Held(9, later: 20_000));
        Stage stage = new(["7 8"], hub, Answers((5, 9), (5, 9)));

        await stage.PlayAsync(new Start.AtNumber(3), async reader =>
        {
            await ShouldGiveGapAsync(
                reader,
                new Gap(GapReason.StartUnavailable, LastKnown: null, Position(5, later: 12_001), Requested: 3)
            );
            (await ShouldFailAsync(reader)).ShouldBe(ErrorOf(Lack.Offset, 5, later: 12_001));
        });
    }

    /// <summary>
    /// The files hold 41, whose offset the start names. The hub gives 3 for that offset, which comes 38 seconds before 41 but for what is added. Behind 41, the item names it as the last known event. That is so also if
    /// it is the files' last one.
    /// </summary>
    [Theory]
    [InlineData("41 42", false, false)]
    [InlineData("41 42", true, false)]
    [InlineData("41", true, false)]
    [InlineData("41 42", false, true)]
    public async Task ReadAsync_TheHubHasALaterEventWithALowerNumberAtTheOffset_EndsWithBoth(
        string file,
        bool isBehind,
        bool isUnreadable
    )
    {
        string offset = FileSketch.OffsetOf("41");
        HeldEvent other = Held(3, later: 48_001, offset);
        if (isUnreadable)
        {
            // It has one of its parts twice.
            other = other with { Message = (byte[])[.. other.Message.Span, .. other.Message.Span] };
        }
        HubStandIn hub = HubWith(other, Held(4, later: 48_001));
        Stage stage = new([file], hub);

        await stage.PlayAsync(
            isBehind ? new Start.AfterOffset(offset, 41) : new Start.AtOffset(offset, 41),
            async reader =>
            {
                await ShouldGiveGapAsync(reader, Mismatch(isBehind ? Position(41) : null));
                await ShouldEndByAsync(reader, Position(41), Position(3, later: 48_001), offset);
            }
        );

        hub.OpenReceivers.ShouldBe(0);
    }

    /// <summary>Up to ten seconds later, the hub's clock can have gone back. An event with a higher number is later as a rule. And without a time or an offset that can be used, nothing is compared. Then the read begins in the files.</summary>
    [Theory]
    [InlineData(null, 3, 48_000)]
    [InlineData(null, 60, 0)]
    [InlineData(Lack.Offset, 3, 48_001)]
    [InlineData(Lack.Time, 3, 48_001)]
    public async Task ReadAsync_TheHubHasAnotherEventAtTheOffset_BeginsInTheFiles(Lack? lack, long number, long later)
    {
        string offset = FileSketch.OffsetOf("41");
        HeldEvent other = lack is { } field ? Lacking(field, number, later, offset) : Held(number, later, offset);
        Stage stage = new(["41 42"], HubWith(other, Held(number + 1, later)));

        await stage.PlayAsync(new Start.AtOffset(offset, 41), static reader =>
            ShouldGiveAsync(reader, ReadOrigin.Files, 41, 42)
        );
    }
}
