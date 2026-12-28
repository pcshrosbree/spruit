using Shouldly;
using Spruit.EventHubs.Retries;
using Spruit.EventHubs.Storage;
using Xunit;

namespace Spruit.EventHubs.Tests.Retries;

/// <summary>An answer that is not there never looks like one.</summary>
public sealed class RequestResultTests
{
    [Fact]
    public void HasAnswer_EachEnd_IsTrueOnlyIfTheServiceHasAnswered()
    {
        foreach (RequestEndReason reason in Enum.GetValues<RequestEndReason>())
        {
            RequestResult<string> result = new(new RequestEnd(reason, TimeSpan.Zero, 1, null), "brought");
            bool isAnswered = reason is RequestEndReason.Answered;

            bool has = result.HasAnswer(out string? answer);

            (has, answer, result.LastFailed).ShouldBe(
                isAnswered ? (true, "brought", null) : (false, null, "brought"),
                reason.ToString()
            );
        }
    }

    [Fact]
    public void HasAnswer_ResultThatNobodyHasMade_HasNone() =>
        default(RequestResult<bool>).HasAnswer(out _).ShouldBeFalse();

    [Fact]
    public void HasValue_AnswerNo_IsNotTheSameAsNoAnswer()
    {
        StorageAnswer<bool> no = new(value: false);
        StorageAnswer<bool> none = new(AnswerFault.Refused, head: null);

        (no.HasValue(out bool said), said).ShouldBe((true, false));
        none.HasValue(out _).ShouldBeFalse();
        default(StorageAnswer<bool>).HasValue(out _).ShouldBeFalse();
    }
}
