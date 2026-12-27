using Shouldly;
using Spruit.EventHubs.Questions;
using Xunit;

namespace Spruit.EventHubs.Tests.Questions;

/// <summary>A layer around a question to the hub can delay it, refuse it, cut its answer off or lose it. A class for each way runs this list.</summary>
public abstract class QuestionFaultsTests
{
    /// <summary>Of real time. A test that would wait for ever fails instead.</summary>
    private static readonly TimeSpan s_longEnough = TimeSpan.FromSeconds(20);

    private static readonly CancellationToken s_fired = new(canceled: true);

    private static readonly RangeAnswer s_answer = new(
        new PartitionRange(3, 9, "a", new DateTimeOffset(2026, 12, 25, 17, 45, 43, TimeSpan.Zero))
    );

    private readonly QuestionWay _way;
    private readonly long? _connection;
    private readonly QuestionStandIn _hub;
    private readonly QuestionFaults _layer;

    private protected QuestionFaultsTests(QuestionWay way, long? connection)
    {
        (_way, _connection) = (way, connection);
        _hub = new QuestionStandIn(way, connection);
        _hub.Set("0", s_answer);
        _layer = new QuestionFaults(_hub, way);
    }

    private RangeReply Reply(RangeAnswer answer) => new(_way, answer, _connection);

    /// <summary>A failure of a question that has reached the hub.</summary>
    private RangeReply Reply(QuestionFailure failure) => new(_way, failure, _connection);

    /// <summary>A failure of a question that has not left.</summary>
    private RangeReply NotSent(QuestionFailure failure) => new(_way, failure);

    private Task<RangeReply> AskAsync(CancellationToken? stop = null, string partition = "0") =>
        AskAsync(_layer, stop, partition);

    private static Task<RangeReply> AskAsync(IHubQuestion hub, CancellationToken? stop, string partition = "0") =>
        hub.AskAsync(RangeText.Question with { Partition = partition }, stop ?? TestContext.Current.CancellationToken);

    private static Task<RangeReply> SoonAsync(Task<RangeReply> task) =>
        task.WaitAsync(s_longEnough, TestContext.Current.CancellationToken);

    [Fact]
    public async Task Ask_NoFault_GivesWhatTheHubSays()
    {
        _hub.Set("1", new RangeAnswer(null));
        _hub.Set("2", QuestionFailure.NoSuchConsumerGroup);
        (await SoonAsync(AskAsync())).ShouldBe(Reply(s_answer));
        (await SoonAsync(AskAsync(partition: "1"))).ShouldBe(Reply(new RangeAnswer(null)));
        (await SoonAsync(AskAsync(partition: "2"))).ShouldBe(Reply(QuestionFailure.NoSuchConsumerGroup));
        (await SoonAsync(AskAsync(partition: "3"))).ShouldBe(Reply(QuestionFailure.NotFound));
        _hub.Asked.Select(question => question.Partition).ShouldBe(["0", "1", "2", "3"]);
    }

    [Fact]
    public async Task Ask_Delayed_AsksWhenItIsLetThrough()
    {
        _layer.Set(QuestionFault.Delay);
        Task<RangeReply> asking = AskAsync();
        _hub.Asked.ShouldBeEmpty();
        asking.IsCompleted.ShouldBeFalse();
        _layer.Set(QuestionFault.None);
        (await SoonAsync(asking)).ShouldBe(Reply(s_answer));
        _hub.Asked.ShouldBe([RangeText.Question]);
    }

    [Fact]
    public async Task Ask_DelayedUntilTheCallerGivesUp_AsksNobody()
    {
        _layer.Set(QuestionFault.Delay);
        using CancellationTokenSource stop = new();
        Task<RangeReply> asking = AskAsync(stop.Token);
        await stop.CancelAsync();
        (await SoonAsync(asking)).ShouldBe(NotSent(QuestionFailure.GivenUp));
        _hub.Asked.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(QuestionFailure.Busy)]
    [InlineData(QuestionFailure.NoConnection)]
    [InlineData(QuestionFailure.InternalError)]
    [InlineData(QuestionFailure.RightRefused)]
    public async Task Ask_Refused_AsksNobody(object refusal)
    {
        _layer.Set(QuestionFault.Refuse, (QuestionFailure)refusal);
        (await SoonAsync(AskAsync())).ShouldBe(NotSent((QuestionFailure)refusal));
        _hub.Asked.ShouldBeEmpty();
    }

    /// <summary>These say something about the hub, or about the caller, that nobody has found out.</summary>
    [Theory]
    [InlineData(QuestionFailure.NoSuchConsumerGroup)]
    [InlineData(QuestionFailure.NotFound)]
    [InlineData(QuestionFailure.GivenUp)]
    public void Set_RefusalThatWouldBeBelieved_Throws(object refusal) =>
        Should.Throw<ArgumentOutOfRangeException>(() => _layer.Set(QuestionFault.Refuse, (QuestionFailure)refusal));

    [Fact]
    public async Task Ask_CutOff_HasAskedAndGivesNoAnswer()
    {
        _layer.Set(QuestionFault.CutOff);
        (await SoonAsync(AskAsync())).ShouldBe(Reply(QuestionFailure.BrokenOff));
        _hub.Asked.Count.ShouldBe(1);
    }

    [Fact]
    public async Task Ask_WhoseReplyIsLost_HasAskedAndWaitsUntilTheCallerGivesUp()
    {
        _layer.Set(QuestionFault.LoseReply);
        using CancellationTokenSource stop = new();
        Task<RangeReply> asking = AskAsync(stop.Token);
        _hub.Asked.Count.ShouldBe(1);
        // Two changes, and a question that waits for the second. Whoever the first change woke has then most likely had its turn: the thread pool
        // promises no order, so this could overlook a fault, but never report one that is not there.
        _layer.Set(QuestionFault.Delay);
        Task<RangeReply> next = AskAsync();
        _layer.Set(QuestionFault.None);
        (await SoonAsync(next)).ShouldBe(Reply(s_answer));
        asking.IsCompleted.ShouldBeFalse();
        await stop.CancelAsync();
        (await SoonAsync(asking)).ShouldBe(Reply(QuestionFailure.GivenUp));
    }

    /// <summary>A fault hides no failure that is real.</summary>
    [Theory]
    [InlineData(QuestionFault.CutOff)]
    [InlineData(QuestionFault.LoseReply)]
    public async Task Ask_ThatFailsBehindAFault_GivesTheRealFailure(object fault)
    {
        _hub.Set("0", QuestionFailure.NoSuchConsumerGroup);
        _layer.Set((QuestionFault)fault);
        (await SoonAsync(AskAsync())).ShouldBe(Reply(QuestionFailure.NoSuchConsumerGroup));
    }

    /// <summary>No fault stands in the way of a caller that gives up.</summary>
    [Theory]
    [InlineData(QuestionFault.None)]
    [InlineData(QuestionFault.Delay)]
    [InlineData(QuestionFault.Refuse)]
    [InlineData(QuestionFault.CutOff)]
    [InlineData(QuestionFault.LoseReply)]
    public async Task Ask_GivenUpBefore_IsGivenUp(object fault)
    {
        _layer.Set((QuestionFault)fault);
        (await SoonAsync(AskAsync(s_fired))).ShouldBe(NotSent(QuestionFailure.GivenUp));
        _hub.Asked.ShouldBeEmpty();
    }

    /// <summary>The question is out, and the hub says nothing. The caller's token reaches the one who waits for the hub.</summary>
    [Theory]
    [InlineData(QuestionFault.None)]
    [InlineData(QuestionFault.CutOff)]
    [InlineData(QuestionFault.LoseReply)]
    public async Task Ask_GivenUpWhileTheHubIsSilent_IsGivenUp(object fault)
    {
        QuestionStandIn hub = new(_way, _connection) { IsSilent = true };
        QuestionFaults layer = new(hub, _way);
        layer.Set((QuestionFault)fault);
        using CancellationTokenSource stop = new();
        Task<RangeReply> asking = AskAsync(layer, stop.Token);
        hub.Asked.Count.ShouldBe(1);
        asking.IsCompleted.ShouldBeFalse();
        await stop.CancelAsync();
        (await SoonAsync(asking)).ShouldBe(Reply(QuestionFailure.GivenUp));
    }

    [Fact]
    public async Task Ask_StandInWithATokenThatHasFired_AsksNobody()
    {
        (await SoonAsync(AskAsync(_hub, s_fired))).ShouldBe(NotSent(QuestionFailure.GivenUp));
        _hub.Asked.ShouldBeEmpty();
    }
}

/// <summary>Over HTTPS there is no connection to name.</summary>
public sealed class HttpsQuestionFaultsTests() : QuestionFaultsTests(QuestionWay.Https, null);

/// <summary>Over AMQP the connection's number comes with each reply that had got as far as one.</summary>
public sealed class AmqpQuestionFaultsTests() : QuestionFaultsTests(QuestionWay.Amqp, 7);
