using Shouldly;
using Spruit.EventHubs.Events;
using Spruit.EventHubs.Live;
using Spruit.EventHubs.Reading;
using Spruit.EventHubs.Retries;
using Spruit.EventHubs.Tests.Reading;
using Spruit.EventHubs.Tests.Storage;
using Xunit;
using static Spruit.EventHubs.Tests.Live.AmqpBytes;
using static Spruit.EventHubs.Tests.Live.SignInStage;

namespace Spruit.EventHubs.Tests.Live;

/// <summary>
/// The most important cases of <see cref="OpenAgainTests"/> with the real receiver: AMQP to a hub on this machine. Each opening has a connection of its own, and all of
/// them go to the same partition.
/// </summary>
public sealed class AmqpOpenAgainTests : IAsyncDisposable
{
    private readonly HubStandIn _hub = new();
    private readonly SetClock _clock = new();
    private readonly NotedStrategy _strategy = new();
    private readonly Line _line;

    public AmqpOpenAgainTests() => _line = new Line(_hub);

    public ValueTask DisposeAsync() => _line.DisposeAsync();

    /// <summary>Puts a new connection in front of the hub for each receiver.</summary>
    private sealed class Line(HubStandIn hub) : IHubConnector, IAsyncDisposable
    {
        private readonly List<AmqpHub> _all = [];

        public int Openings => _all.Count;

        public AmqpHub Last => _all[^1];

        public Task<HubOpening> OpenAsync(ReceiverRequest request, CancellationToken stop)
        {
            _all.Add(new AmqpHub(hub));
            return Last.OpenAsync(request, stop);
        }

        public async ValueTask DisposeAsync()
        {
            foreach (AmqpHub one in _all)
            {
                await one.DisposeAsync();
            }
        }
    }

    private HubReader Reader() =>
        new(
            new HubAccess(_line, _strategy, Limit: null, new StorageMemory(), _clock),
            new ReceiverRequest(
                "example.servicebus.windows.net",
                "hub",
                "$Default",
                "0",
                HubPlace.Beginning,
                new WaitingLimits(100, long.MaxValue)
            ),
            new Start.Earliest(),
            LiveMessages.MostEntries,
            answerTime: TimeSpan.FromSeconds(10)
        );

    /// <summary>The hub's message for the event that a file has under this number. Its offset can be another one there.</summary>
    private static HeldEvent Held(long number, string? offset = null)
    {
        string own = offset ?? FileSketch.OffsetOf($"{number}");
        byte[][] annotations = LiveMessages.HubsOwn(number);
        annotations[3] = Text(own);
        annotations[5] = LiveMessages.Timestamp(FileSketch.Moment.AddSeconds(number).ToUnixTimeMilliseconds());
        byte[] message = [.. Section(0x72, LongMap(annotations)), .. Section(0x75, Binary(1, 2, 3))];
        return new HeldEvent(number, own, message);
    }

    /// <summary>Reads until so many events have come. The hub can give them in one delivery or in several.</summary>
    private static async Task<string> ReadAsync(HubReader reader, int count)
    {
        List<long> numbers = [];
        while (numbers.Count < count)
        {
            (await SoonAsync(reader.ReadAsync(Cancel).AsTask())).ShouldBe(PartitionItem.Events, $"{reader.Failure}");
            numbers.AddRange(reader.Events.Select(static one => one.SequenceNumber));
        }
        return string.Join(' ', numbers);
    }

    /// <summary>What had come before the break is read first. Then the hub is opened at the last event, and that one does not come out again.</summary>
    [Fact]
    public async Task Read_TheConnectionBreaks_GoesOnBehindTheLastEvent()
    {
        HubReader reader = Reader();
        _hub.Partition().Arrive(Held(4), Held(5));
        (await ReadAsync(reader, 2)).ShouldBe("4 5");
        _hub.Partition().Arrive(Held(6));
        await SoonAsync(_line.Last.HasArrivedAsync());
        await SoonAsync(_line.Last.BreakAsync());
        _hub.Partition().Arrive(Held(7), Held(8));

        (await ReadAsync(reader, 1)).ShouldBe("6");
        _line.Openings.ShouldBe(1);
        (await ReadAsync(reader, 2)).ShouldBe("7 8");

        _hub.Openings.Select(static one => one.Place).ShouldBe([HubPlace.Beginning, HubPlace.At(6)]);
        reader.Close();
    }

    /// <summary>The hub ends the link. Whether there is another try goes by the reason that it gives.</summary>
    [Theory]
    [InlineData(nameof(HubEndingKind.Busy), nameof(HubCondition.ServerBusy), true)]
    [InlineData(nameof(HubEndingKind.Other), nameof(HubCondition.DetachForced), true)]
    [InlineData(nameof(HubEndingKind.AnotherReader), nameof(HubCondition.LinkStolen), false)]
    public async Task Read_TheHubEndsTheReceiver_OpensAgainUnlessItIsFinal(string kind, string condition, bool goesOn)
    {
        HubReader reader = Reader();
        _hub.Partition().Arrive(Held(5));
        (await ReadAsync(reader, 1)).ShouldBe("5");
        await SoonAsync(_line.Last.EndAsync(Enum.Parse<HubEndingKind>(kind), Enum.Parse<HubCondition>(condition)));
        _hub.Partition().Arrive(Held(6));

        if (goesOn)
        {
            (await ReadAsync(reader, 1)).ShouldBe("6");
        }
        else
        {
            (await SoonAsync(reader.ReadAsync(Cancel).AsTask())).ShouldBe(PartitionItem.Failed);
            reader.Failure.ShouldNotBeNull().Ending.ShouldNotBeNull().Kind.ToString().ShouldBe(kind);
        }

        _line.Openings.ShouldBe(goesOn ? 2 : 1);
        reader.Close();
    }

    /// <summary>
    /// From the files to the hub, where the last event has another offset than in the file. The connection breaks before the hub has given anything new, and the hub's
    /// own copy of the last event comes back.
    /// </summary>
    [Fact]
    public async Task ReadAsync_ABreakRightBehindTheSwitch_GoesOnWithTheHubsNextEvent()
    {
        _hub.Partition().Arrive(Held(1), Held(2, "in the other region"));
        StoredEntry file = new(StoredPartition.NameAt(0), FileSketch.Of("1 2").InAList(0).Bytes.ToArray());
        List<string> items = [];

        await StoredPartition.JoinAsync(
            [file],
            new PartitionRead { HubStrategy = _strategy },
            _line,
            most: 100,
            _clock,
            async (found, _) =>
            {
                PartitionReader reader = found.ShouldNotBeNull();
                while (items.Count < 4)
                {
                    PartitionItem item = await reader.ReadAsync();
                    item.ShouldNotBe(PartitionItem.Failed, $"{reader.Failure}");
                    items.Add(
                        item is PartitionItem.Events
                            ? $"{reader.Origin} {string.Join(' ', reader.Events.Select(static one => one.SequenceNumber))}"
                            : $"{item}"
                    );
                    if (item is PartitionItem.Gap)
                    {
                        reader.Gap.Reason.ShouldBe(GapReason.PositionUnproven);
                        await SoonAsync(_line.Last.BreakAsync());
                        _hub.Partition().Arrive(Held(3));
                    }
                }
                reader.Close();
            }
        );

        items.ShouldBe(["Files 1 2", "ModeChange", "Gap", "Live 3"]);
        _hub.Openings.Select(static one => one.Place).ShouldBe([HubPlace.Beginning, HubPlace.At(2), HubPlace.At(2)]);
    }
}
