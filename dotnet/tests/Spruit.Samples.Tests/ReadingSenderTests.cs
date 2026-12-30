using Azure.Messaging.EventHubs;
using Azure.Messaging.EventHubs.Producer;
using Readings;
using Shouldly;
using Spruit.Envelopes;
using Xunit;

namespace Spruit.Samples.Tests;

/// <summary>Runs the example that sends, with a stand-in for the client. Nothing goes to a hub.</summary>
public sealed class ReadingSenderTests : IAsyncDisposable
{
    private readonly StandIn _hub = new(room: 2);
    private readonly Queue<Reading> _waiting = new([
        new Reading("r-1", "pump-1", "1"),
        new Reading("r-2", "pump-2", "2"),
        new Reading("r-3", "pump-1", "3"),
    ]);

    public ValueTask DisposeAsync() => _hub.DisposeAsync();

    [Fact]
    public async Task Send_MoreThanOneBatchHolds_NumbersOnWithoutAHole()
    {
        ReadingSender sender = new(_hub, "3");

        await sender.SendAsync(_waiting, CancellationToken.None);
        _waiting.Count.ShouldBe(1);
        await sender.SendAsync(_waiting, CancellationToken.None);
        (await sender.EndAsync(CancellationToken.None)).ShouldBe(SendOutcome.Confirmed);

        _waiting.ShouldBeEmpty();
        NumberedEvent[] read = [.. _hub.Sent.Select(Read)];
        read.Select(one => one.Number).ShouldBe([1, 2, 3, 4]);
        read.Select(one => one.IsClosing).ShouldBe([false, false, false, true]);
        read.Select(one => one.Run).Distinct().ShouldHaveSingleItem();
        _hub.Sent.Select(one => one.ContentType).Distinct(StringComparer.Ordinal).ShouldBe(["application/json"]);
        _hub.Sent.Select(one => one.EventBody.ToString()).ShouldBe(["1", "2", "3", "{}"]);
        read.Take(3).Select(one => one.Fields.Id).ShouldBe(["r-1", "r-2", "r-3"]);
        read.Take(3).Select(one => one.PartitionKey).ShouldBe(["pump-1", "pump-2", "pump-1"]);
    }

    /// <summary>A batch that names no partition would be spread by the hub.</summary>
    [Theory]
    [InlineData("0")]
    [InlineData("3")]
    public async Task Send_EachBatchAndTheClosingEvent_NamesThePartition(string partition)
    {
        ReadingSender sender = new(_hub, partition);

        await sender.SendAsync(_waiting, CancellationToken.None);
        await sender.EndAsync(CancellationToken.None);

        _hub.Partitions.ShouldBe([partition, partition]);
    }

    [Fact]
    public async Task Send_EachCallOfTheClient_CanBeStopped()
    {
        using CancellationTokenSource stop = new();
        ReadingSender sender = new(_hub, "3");

        await sender.SendAsync(_waiting, stop.Token);
        await sender.EndAsync(stop.Token);

        _hub.Tokens.ShouldBe([stop.Token, stop.Token, stop.Token]);
    }

    [Fact]
    public async Task End_AfterOneThatWasCancelled_SendsTheClosingEvent()
    {
        ReadingSender sender = new(_hub, "3");
        await sender.SendAsync(_waiting, CancellationToken.None);

        await Should.ThrowAsync<OperationCanceledException>(() =>
            sender.EndAsync(new CancellationToken(canceled: true))
        );

        (await sender.EndAsync(CancellationToken.None)).ShouldBe(SendOutcome.Confirmed);
        _hub.Sent.Select(Read).Select(e => e.IsClosing).ShouldBe([false, false, true]);
    }

    [Fact]
    public async Task End_AfterOneThatFailed_SaysThatNothingWasSent()
    {
        ReadingSender sender = new(_hub, "3");
        await sender.SendAsync(_waiting, CancellationToken.None);
        _hub.Failure = new TimeoutException();

        await Should.ThrowAsync<SendOutcomeUnknownException>(() => sender.EndAsync(CancellationToken.None));

        (await sender.EndAsync(CancellationToken.None)).ShouldBe(SendOutcome.NothingSent);
    }

    [Fact]
    public async Task Send_ThatFails_LeavesTheReadingsInTheQueue()
    {
        ReadingSender sender = new(_hub, "3");
        _hub.Failure = new TimeoutException();

        SendOutcomeUnknownException thrown = await Should.ThrowAsync<SendOutcomeUnknownException>(() =>
            sender.SendAsync(_waiting, CancellationToken.None)
        );

        thrown.InnerException.ShouldBeSameAs(_hub.Failure);
        _waiting.Count.ShouldBe(3);
    }

    /// <summary>Otherwise a program that sends in a loop would never come to an end.</summary>
    [Fact]
    public async Task Send_AReadingThatIsTooLarge_Throws()
    {
        await using StandIn hub = new(room: 0);
        ReadingSender sender = new(hub, "3");

        await Should.ThrowAsync<InvalidOperationException>(() => sender.SendAsync(_waiting, CancellationToken.None));

        _waiting.Count.ShouldBe(3);
    }

    /// <summary>So the program knows which reading it is.</summary>
    [Fact]
    public async Task Send_AReadingThatIsRefused_SendsThoseBeforeItAndThenThrows()
    {
        ReadingSender sender = new(_hub, "3");
        Reading odd = new("r-2", "pump-\U0001F600", "2");
        Queue<Reading> waiting = new([new Reading("r-1", "pump-1", "1"), odd, new Reading("r-3", "pump-1", "3")]);

        await sender.SendAsync(waiting, CancellationToken.None);
        await Should.ThrowAsync<EnvelopeRefusedException>(() => sender.SendAsync(waiting, CancellationToken.None));

        _hub.Sent.Select(one => one.EventBody.ToString()).ShouldBe(["1"]);
        waiting.Peek().ShouldBeSameAs(odd);
    }

    [Fact]
    public async Task Send_NothingWaits_SendsNothing()
    {
        ReadingSender sender = new(_hub, "3");

        await sender.SendAsync(new Queue<Reading>(), CancellationToken.None);

        _hub.Partitions.ShouldBeEmpty();
    }

    private static NumberedEvent Read(EventData data)
    {
        Envelope
            .Read(data, data.ContentType, static (from, name) =>
                from.Properties.TryGetValue(name, out object? value)
                    ? EnvelopeProperty.FromText(value.ShouldBeOfType<string>())
                    : EnvelopeProperty.Absent
            )
            .TryGetNumbered(out NumberedEvent numbered)
            .ShouldBeTrue();
        return numbered;
    }

    /// <summary>A client without a hub, made as the client's own library provides for tests.</summary>
    /// <param name="room">How many events a batch holds.</param>
    private sealed class StandIn(int room) : EventHubProducerClient
    {
        private readonly List<EventData> _batch = [];
        private string? _partition;

        internal List<EventData> Sent { get; } = [];

        internal List<string?> Partitions { get; } = [];

        internal List<CancellationToken> Tokens { get; } = [];

        internal Exception? Failure { get; set; }

        public override ValueTask<EventDataBatch> CreateBatchAsync(
            CreateBatchOptions options,
            CancellationToken cancellationToken = default
        )
        {
            Tokens.Add(cancellationToken);
            _batch.Clear();
            _partition = options.PartitionId;
            return new ValueTask<EventDataBatch>(
                EventHubsModelFactory.EventDataBatch(0, _batch, options, _ => _batch.Count < room)
            );
        }

        public override Task SendAsync(EventDataBatch eventBatch, CancellationToken cancellationToken = default) =>
            TakeAsync(_batch, _partition, cancellationToken);

        public override Task SendAsync(
            IEnumerable<EventData> eventSet,
            SendEventOptions options,
            CancellationToken cancellationToken = default
        ) => TakeAsync(eventSet, options.PartitionId, cancellationToken);

        public override Task CloseAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        private Task TakeAsync(IEnumerable<EventData> events, string? partition, CancellationToken cancellationToken)
        {
            Tokens.Add(cancellationToken);
            if (Failure is not null)
            {
                return Task.FromException(Failure);
            }
            Sent.AddRange(events);
            Partitions.Add(partition);
            return Task.CompletedTask;
        }
    }
}
