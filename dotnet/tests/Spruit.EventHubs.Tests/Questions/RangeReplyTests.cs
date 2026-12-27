using Shouldly;
using Spruit.EventHubs.Questions;
using Xunit;

namespace Spruit.EventHubs.Tests.Questions;

/// <summary>What stands beside an answer, for the report and for the choice of the next way.</summary>
public sealed class RangeReplyTests
{
    [Fact]
    public void Reply_WithAnAnswer_NamesTheWayAndTheConnection()
    {
        RangeAnswer answer = new(null);
        RangeReply reply = new(QuestionWay.Amqp, answer, 7);
        (reply.Way, reply.Answer, reply.Failure, reply.Connection).ShouldBe((QuestionWay.Amqp, answer, null, 7));
    }

    [Fact]
    public void Reply_WithoutAnAnswer_NamesTheWayAndTheConnection()
    {
        RangeReply reply = new(QuestionWay.Amqp, QuestionFailure.Busy, 7);
        (reply.Way, reply.Answer, reply.Failure, reply.Connection).ShouldBe(
            (QuestionWay.Amqp, null, QuestionFailure.Busy, 7)
        );
    }
}
