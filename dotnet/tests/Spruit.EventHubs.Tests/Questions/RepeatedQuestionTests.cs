using Shouldly;
using Spruit.EventHubs.Questions;
using Spruit.EventHubs.Tests.Live;
using Spruit.EventHubs.Tests.Reading;
using Xunit;

namespace Spruit.EventHubs.Tests.Questions;

/// <summary>
/// The question that is asked until an answer counts, by itself. When it is asked again, and what a read makes of it, the tests of the read show (<see cref="JumpTests"/>,
/// <see cref="SilenceTests"/>).
/// </summary>
public sealed class RepeatedQuestionTests
{
    private static readonly RangeQuestion s_question = new("example.servicebus.windows.net", "hub", "$Default", "0");

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private static RangeReply Newest(long number) =>
        new(
            QuestionWay.Https,
            new RangeAnswer(new PartitionRange(OldestNumber: 0, number, "100", DateTimeOffset.UnixEpoch))
        );

    /// <summary>
    /// Whoever asked may wait no longer, and then nobody would look at a task that fails. So the lack of memory comes as a reply. The read that hears of it ends.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Ask_MemoryIsLacking_SaysSoInItsReply(bool isAtOnce)
    {
        RepeatedQuestion question = new(new Lacking(isAtOnce), new SetClock());

        RangeReply reply = await question.AskAsync(s_question, Cancel);

        (reply.Answer, reply.Failure).ShouldBe((null, QuestionFailure.NoMemory));
    }

    /// <summary>At a silent link, an answer that names less than one before, or no event at all, is what shows another history. So it has to come through.</summary>
    [Fact]
    public async Task Ask_WithoutANumberToReach_TakesEachAnswer()
    {
        ScriptedQuestion hub = new();
        RepeatedQuestion question = new(hub, new SetClock())
        {
            Shown = default(ShownNumbers).With(Newest(9).Answer?.Range),
        };
        RangeReply none = new(QuestionWay.Https, new RangeAnswer(Range: null));
        hub.Answer(Newest(3));
        hub.Answer(none);

        (await question.AskAsync(s_question, Cancel)).ShouldBe(Newest(3));
        (await question.AskAsync(s_question, Cancel)).ShouldBe(none);

        hub.Asked.ShouldBe(2);
    }

    private sealed class Lacking(bool isAtOnce) : IHubQuestion
    {
        public async Task<RangeReply> AskAsync(RangeQuestion question, CancellationToken stop)
        {
            if (!isAtOnce)
            {
                await Task.Yield();
            }
#pragma warning disable CA2201, MA0012 // It stands in for the runtime's.
            throw new OutOfMemoryException("made up");
#pragma warning restore CA2201, MA0012
        }
    }
}
