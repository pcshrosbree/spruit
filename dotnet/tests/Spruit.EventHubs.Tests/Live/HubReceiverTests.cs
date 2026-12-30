using Azure.Core;
using Microsoft.Azure.Amqp;
using Microsoft.Azure.Amqp.Encoding;
using Microsoft.Azure.Amqp.Framing;
using Shouldly;
using Spruit.EventHubs.Live;
using Spruit.EventHubs.Retries;
using Spruit.EventHubs.Tests.Reading;
using Xunit;

#pragma warning disable IDISP001, IDISP003 // The class closes what it has opened.
#pragma warning disable VSTHRD003 // The tests start something, do something else meanwhile, and wait for it only then.

namespace Spruit.EventHubs.Tests.Live;

/// <summary>Reading one partition through the connector, from the token to the last message. The clock stands still.</summary>
public sealed class HubReceiverTests : IAsyncDisposable
{
    private const string HostName = "example.servicebus.windows.net";

    /// <summary>Of real time. What does not end fails the test, and does not hold it up for ever.</summary>
    private static readonly TimeSpan s_longEnough = TimeSpan.FromMinutes(2);

    private static readonly CancellationToken s_fired = new(canceled: true);

    private readonly SetClock _clock = new();
    private readonly FakeTokenDesk _desk = new();
    private readonly FakePartition _partition = new();
    private readonly Credential _credential = new();
    private readonly List<IHubReceiver> _receivers = [];
    private FakeHub? _hub;

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    public async ValueTask DisposeAsync()
    {
        foreach (IHubReceiver receiver in _receivers)
        {
            receiver.Close();
        }
        if (_hub is not null)
        {
            await _hub.DisposeAsync();
        }
        _partition.Dispose();
    }

    private static Task<T> SoonAsync<T>(Task<T> task) => task.WaitAsync(s_longEnough, Cancel);

    private static Task SoonAsync(Task task) => task.WaitAsync(s_longEnough, Cancel);

    private static ReceiverRequest Request(
        HubPlace? place = null,
        int most = 100,
        long bytes = long.MaxValue,
        long? epoch = null,
        string hub = "orders"
    ) => new(HostName, hub, "$Default", "3", place ?? HubPlace.Beginning, new WaitingLimits(most, bytes), epoch);

    private HubConnector Connector(Func<Task<HubStreamOpening>>? connect = null) =>
        new(_credential, new OneTry(), _clock, (_, _) => connect is null ? ConnectAsync() : connect());

    private async Task<HubStreamOpening> ConnectAsync()
    {
        _hub = await FakeHub.StartAsync(desk: _desk, partition: _partition);
        return new HubStreamOpening(_hub.Client);
    }

    private async Task<HubOpening> TryAsync(ReceiverRequest? request = null, CancellationToken? stop = null) =>
        await SoonAsync(Connector().OpenAsync(request ?? Request(), stop ?? Cancel));

    private async Task<IHubReceiver> OpenAsync(ReceiverRequest? request = null)
    {
        HubOpening opening = await TryAsync(request);
        opening.IsOpen.ShouldBeTrue($"{opening.Ending}");
        _receivers.Add(opening.Receiver);
        return opening.Receiver;
    }

    private static async Task<HubDelivery> TakeAsync(IHubReceiver receiver) =>
        await SoonAsync(receiver.ReceiveAsync(Cancel).AsTask());

    /// <summary>Takes until so many have come.</summary>
    private static async Task<byte[][]> TakeAsync(IHubReceiver receiver, int count)
    {
        List<byte[]> all = [];
        while (all.Count < count)
        {
            HubDelivery there = await TakeAsync(receiver);
            all.AddRange(there.Messages.ShouldNotBeNull($"after {all.Count}: {there.Ending}").Select(m => m.ToArray()));
        }
        return [.. all];
    }

    private static async Task ShouldEndAsync(
        IHubReceiver receiver,
        HubEndingKind kind,
        HubCondition condition = HubCondition.None
    )
    {
        HubEnding ending = new(kind, HubStep.Receiving, condition, receiver.Connection);
        (await TakeAsync(receiver)).Ending.ShouldBe(ending);
        // And so it stays.
        (await TakeAsync(receiver)).Ending.ShouldBe(ending);
    }

    /// <summary>The bytes of a message. Nobody here looks into them, so any will do.</summary>
    private static byte[] Message(int n, int length = 5)
    {
        byte[] whole = new byte[length];
        for (int i = 0; i < length; i++)
        {
            whole[i] = (byte)((i * 31) + n);
        }
        return whole;
    }

    private static byte[][] Messages(int first, int count) =>
        [.. Enumerable.Range(first, count).Select(static n => Message(n))];

    [Fact]
    public async Task Receive_WhatIsHeldAndWhatArrives_ComesOnceInOrderAndWhole()
    {
        IHubReceiver receiver = await OpenAsync();
        Task<byte[][]> first = TakeAsync(receiver, 3);
        // The second one comes in four frames.
        await _partition.ArriveAsync(Message(1), Message(2, 200_000), Message(3));
        (await first).ShouldBe([Message(1), Message(2, 200_000), Message(3)]);

        await _partition.ArriveAsync(Message(4));
        (await TakeAsync(receiver, 1)).ShouldBe([Message(4)]);
        (await SoonAsync(receiver.ReceiveAsync(s_fired).AsTask())).IsGivenUp.ShouldBeTrue();
    }

    /// <summary>The memory is the caller's. The library uses its own again for what comes later.</summary>
    [Fact]
    public async Task Receive_AMessageThatWasTaken_StaysAsItIs()
    {
        IHubReceiver receiver = await OpenAsync();
        Task<HubDelivery> taking = TakeAsync(receiver);
        await _partition.ArriveAsync(Message(1, 1_000));
        ReadOnlyMemory<byte> first = (await taking).Messages.ShouldNotBeNull()[0];

        for (int n = 2; n < 60; n++)
        {
            await _partition.ArriveAsync(Message(n, 1_000));
            (await TakeAsync(receiver, 1)).ShouldBe([Message(n, 1_000)]);
        }
        receiver.Close();

        first.ToArray().ShouldBe(Message(1, 1_000));
    }

    [Fact]
    public async Task Open_AUsualRequest_AsksForThePartitionAndForNoMessage()
    {
        await OpenAsync(Request(HubPlace.After(41), epoch: 9));

        Attach asked = await SoonAsync(_partition.Asked);
        Source source = asked.Source.ShouldBeOfType<Source>();
        source.Address.ToString().ShouldBe("orders/ConsumerGroups/$Default/Partitions/3");
        HubSource
            .Of(Request(HubPlace.After(41)), out _)
            .IsConfirmedBy(source)
            .ShouldBeTrue("the filter has not gone out");
        asked.Properties["com.microsoft:epoch"].ShouldBe(9L);
        asked.MaxMessageSize.ShouldBe(2UL * 1024 * 1024);
        _partition.MostOpen.ShouldBe(0u);
        (await SoonAsync(_desk.NextAsync(Cancel))).Name.ShouldBe("amqp://example.servicebus.windows.net/orders");
    }

    [Fact]
    public async Task Open_WithoutAnEpoch_SaysNoneAtAll()
    {
        await OpenAsync();

        (await SoonAsync(_partition.Asked)).Properties.ShouldBeNull();
    }

    /// <summary>Each one has a connection of its own, and the numbers are never used again.</summary>
    [Fact]
    public async Task Open_Twice_HasTwoConnections()
    {
        IHubReceiver first = await OpenAsync();
        await using FakeHub firstHub = _hub.ShouldNotBeNull();
        using FakePartition another = new();
        FakeHub second = await FakeHub.StartAsync(desk: new FakeTokenDesk(), partition: another);
        _hub = second;

        HubOpening opening = await SoonAsync(
            Connector(() => Task.FromResult(new HubStreamOpening(second.Client))).OpenAsync(Request(), Cancel)
        );

        opening.IsOpen.ShouldBeTrue($"{opening.Ending}");
        _receivers.Add(opening.Receiver);
        opening.Receiver.Connection.ShouldBeGreaterThan(first.Connection);
    }

    /// <summary>Without the filter, the hub would begin somewhere else, and nobody would hear of it.</summary>
    [Fact]
    public async Task Open_AHubThatDoesNotConfirmTheFilter_IsABadAnswer()
    {
        _partition.Confirms = static source => new Source { Address = source.Address };

        HubOpening opening = await TryAsync();

        HubEnding ending = opening.Ending.ShouldNotBeNull();
        (ending.Kind, ending.Step).ShouldBe((HubEndingKind.BadAnswer, HubStep.OpeningLink));
        await SoonAsync(_hub.ShouldNotBeNull().Closed);
    }

    /// <summary>The hub names a filter that nobody has asked for. It could hold events back, and nobody would hear of those.</summary>
    [Fact]
    public async Task Open_AHubThatNamesAnotherFilterToo_IsABadAnswer()
    {
        _partition.Confirms = static source =>
        {
            source.FilterSet.Add("another", new DescribedType((AmqpSymbol)"another", "x"));
            return source;
        };

        HubOpening opening = await TryAsync();

        HubEnding ending = opening.Ending.ShouldNotBeNull();
        (ending.Kind, ending.Step).ShouldBe((HubEndingKind.BadAnswer, HubStep.OpeningLink));
        await SoonAsync(_hub.ShouldNotBeNull().Closed);
    }

    /// <summary>
    /// A hub that opens the link and names no source has none for it, and by the protocol ends the link next. If it does not, the opening goes on waiting. It must
    /// not take its own filter for the hub's.
    /// </summary>
    [Fact]
    public async Task Open_AHubThatNamesNoSource_IsNotOpen()
    {
        _partition.Confirms = static _ => null;
        using CancellationTokenSource stop = new();
        Task<HubOpening> opening = TryAsync(stop: stop.Token);
        await SoonAsync(_partition.Asked);
        await SoonAsync(_partition.HasReadAllAsync());
        opening.IsCompleted.ShouldBeFalse();

        await stop.CancelAsync();

        HubEnding ending = (await opening).Ending.ShouldNotBeNull();
        (ending.Kind, ending.Step).ShouldBe((HubEndingKind.GivenUp, HubStep.OpeningLink));
        await SoonAsync(_hub.ShouldNotBeNull().Closed);
    }

    [Theory]
    [InlineData("amqp:link:stolen", nameof(HubEndingKind.AnotherReader))]
    [InlineData("amqp:unauthorized-access", nameof(HubEndingKind.RightRefused))]
    [InlineData("amqp:not-found", nameof(HubEndingKind.NotFound))]
    [InlineData("amqp:resource-limit-exceeded", nameof(HubEndingKind.TooManyReaders))]
    [InlineData("com.microsoft:argument-error", nameof(HubEndingKind.PlaceRefused))]
    [InlineData("com.microsoft:georeplication:invalid-offset", nameof(HubEndingKind.PlaceRefused))]
    [InlineData("com.microsoft:server-busy", nameof(HubEndingKind.Busy))]
    [InlineData("amqp:internal-error", nameof(HubEndingKind.Other))]
    [InlineData("a:new-one", nameof(HubEndingKind.Other))]
    public async Task Open_AHubThatRefusesTheLink_SaysWhy(string condition, string kind)
    {
        _partition.RefusesWith = condition;
        _partition.Confirms = static _ => null;

        HubOpening opening = await TryAsync();

        HubEnding ending = opening.Ending.ShouldNotBeNull();
        (ending.Kind, ending.Step).ShouldBe((Enum.Parse<HubEndingKind>(kind), HubStep.OpeningLink));
        ending.Condition.ShouldBe(HubConditions.Of(new Error { Condition = condition }));
        ending.Connection.ShouldNotBeNull();
        await SoonAsync(_hub.ShouldNotBeNull().Closed);
    }

    /// <summary>Once a message has come, the same words mean something else.</summary>
    [Theory]
    [InlineData("amqp:link:stolen", nameof(HubEndingKind.AnotherReader))]
    [InlineData("amqp:resource-limit-exceeded", nameof(HubEndingKind.Other))]
    [InlineData("com.microsoft:argument-error", nameof(HubEndingKind.Other))]
    [InlineData("amqp:connection:forced", nameof(HubEndingKind.ConnectionFailed))]
    [InlineData("amqp:link:detach-forced", nameof(HubEndingKind.Other))]
    [InlineData(null, nameof(HubEndingKind.ClosedWithoutError))]
    public async Task Receive_AHubThatEndsTheLink_GivesWhatHadComeAndThenTheEnding(string? condition, string kind)
    {
        IHubReceiver receiver = await OpenAsync();
        Task<byte[][]> taking = TakeAsync(receiver, 1);
        await _partition.ArriveAsync(Message(1));
        (await taking).ShouldBe([Message(1)]);
        await _partition.ArriveAsync(Message(2), Message(3));

        await _partition.DetachAsync(condition);

        (await TakeAsync(receiver, 2)).ShouldBe([Message(2), Message(3)]);
        await ShouldEndAsync(
            receiver,
            Enum.Parse<HubEndingKind>(kind),
            HubConditions.Of(condition is null ? null : new Error { Condition = condition })
        );
    }

    [Fact]
    public async Task Receive_AHubThatEndsTheSession_Ends()
    {
        IHubReceiver receiver = await OpenAsync();
        Task<HubDelivery> waiting = TakeAsync(receiver);

        await _partition.EndAsync("com.microsoft:server-busy");

        (await waiting).Ending.ShouldNotBeNull().Kind.ShouldBe(HubEndingKind.Busy);
    }

    [Fact]
    public async Task Receive_AHubThatEndsTheConnection_EndsWithTheConnectionsReason()
    {
        IHubReceiver receiver = await OpenAsync();
        Task<HubDelivery> waiting = TakeAsync(receiver);

        await _hub.ShouldNotBeNull().CloseAsync("com.microsoft:server-busy");

        (await waiting).Ending.ShouldNotBeNull().Condition.ShouldBe(HubCondition.ServerBusy);
        await ShouldEndAsync(receiver, HubEndingKind.Busy, HubCondition.ServerBusy);
    }

    [Fact]
    public async Task Receive_AHubThatHangsUp_Ends()
    {
        IHubReceiver receiver = await OpenAsync();
        Task<HubDelivery> waiting = TakeAsync(receiver);

        _hub.ShouldNotBeNull().HangUp();

        (await waiting).Ending.ShouldNotBeNull().Kind.ShouldBe(HubEndingKind.ConnectionFailed);
    }

    [Fact]
    public async Task Receive_AHubThatFallsSilent_EndsAfterTheLimit()
    {
        IHubReceiver receiver = await OpenAsync();
        Task<HubDelivery> waiting = TakeAsync(receiver);

        _clock.Advance(HubSilence.Limit);

        (await waiting).Ending.ShouldNotBeNull().Kind.ShouldBe(HubEndingKind.ConnectionFailed);
    }

    /// <summary>
    /// Whatever the hub says when the token has run out, it is a break, unless another reader has taken over (decision 0110, point 14).
    /// </summary>
    [Theory]
    [InlineData("amqp:unauthorized-access", false, nameof(HubEndingKind.TokenRanOut))]
    [InlineData("amqp:not-found", false, nameof(HubEndingKind.TokenRanOut))]
    [InlineData("amqp:link:stolen", false, nameof(HubEndingKind.AnotherReader))]
    [InlineData("amqp:unauthorized-access", true, nameof(HubEndingKind.TokenRanOut))]
    [InlineData("amqp:link:stolen", true, nameof(HubEndingKind.AnotherReader))]
    public async Task Receive_AHubThatEndsItAfterTheTokenHasRunOut_SaysSo(
        string condition,
        bool isTheConnection,
        string kind
    )
    {
        _credential.Lasts = TimeSpan.FromSeconds(30);
        IHubReceiver receiver = await OpenAsync();
        _credential.Fails = new InvalidOperationException("made up");
        _clock.Advance(TimeSpan.FromSeconds(31));

        await (isTheConnection ? _hub.ShouldNotBeNull().CloseAsync(condition) : _partition.DetachAsync(condition));

        await ShouldEndAsync(
            receiver,
            Enum.Parse<HubEndingKind>(kind),
            HubConditions.Of(new Error { Condition = condition })
        );
    }

    /// <summary>Without memory for a new token, the read has to end (decision 0110, point 14).</summary>
    [Fact]
    public async Task Receive_NoMemoryToRenewTheToken_Ends()
    {
        // It is due before the hub has been silent for too long.
        _credential.Lasts = HubSilence.Limit - TimeSpan.FromSeconds(10);
        IHubReceiver receiver = await OpenAsync();
        Task<HubDelivery> waiting = TakeAsync(receiver);
        _credential.Fails = Lack();
        // The renewal looks at the clock, and then sets its timer. If the clock moved in between, the timer would be late by as much.
        await SignInStage.UntilAsync(() => _clock.WaitsFor(HubTokenRules.Pause));

        _clock.Advance(_credential.Lasts);

        (await waiting).Ending.ShouldNotBeNull().Kind.ShouldBe(HubEndingKind.ConnectionLacksMemory);
        // The link is still open. What the hub sends now comes behind the ending.
        await _partition.ArriveAsync(Message(1));
        await SoonAsync(_partition.HasReadAllAsync());
        _partition.Sent.ShouldBe(1u);
        await ShouldEndAsync(receiver, HubEndingKind.ConnectionLacksMemory);
    }

    /// <summary>Nobody has asked, so nothing comes. Then no more is ever open than may wait, whoever is slow.</summary>
    [Theory]
    [InlineData(1, long.MaxValue, 1u)]
    [InlineData(2, long.MaxValue, 2u)]
    [InlineData(7, long.MaxValue, 7u)]
    [InlineData(100, 5L * HubReceiver.LargestMessage, 5u)]
    [InlineData(100, 1, 1u)]
    public async Task Receive_ACallerThatDoesNotTake_HoldsTheHubBack(int most, long bytes, uint open)
    {
        IHubReceiver receiver = await OpenAsync(Request(most: most, bytes: bytes));
        await _partition.ArriveAsync(Messages(1, 50));
        _partition.Sent.ShouldBe(0u);
        uint taken = 0;
        while (taken < 50)
        {
            HubDelivery there = await TakeAsync(receiver);
            taken += (uint)there.Messages.ShouldNotBeNull($"{there.Ending}").Count;
            there.Messages.Count.ShouldBeLessThanOrEqualTo((int)open);
            // The hub counts a message only once it has gone out, so the caller can be ahead.
            ((long)_partition.Sent - taken).ShouldBeLessThanOrEqualTo(open);
        }

        _partition.MostOpen.ShouldBe(open);
        taken.ShouldBe(50u);
    }

    /// <summary>
    /// The new number takes the place of the old one, and what is open by the old one can be on its way already. So it is left out. Otherwise more could wait than
    /// may.
    /// </summary>
    [Fact]
    public async Task Receive_SomeAreStillOpen_AsksForTheRestAlone()
    {
        IHubReceiver receiver = await OpenAsync(Request(most: 8));
        (await SoonAsync(receiver.ReceiveAsync(s_fired).AsTask())).IsGivenUp.ShouldBeTrue();
        await _partition.ArriveAsync(Messages(1, 5));

        (await TakeAsync(receiver, 5)).ShouldBe(Messages(1, 5));

        // If all five had come by then, three were open, and it asks for five more. If only four had, it asks for four, and the fifth may have come meanwhile.
        await SignInStage.UntilAsync(() => _partition.Allowed.Count == 2);
        _partition.Allowed.First().ShouldBe(8u);
        _partition.Allowed.Last().ShouldBeInRange(8u, 10u);
    }

    /// <summary>More than the session's window has room for: it is made again only if each message is settled.</summary>
    [Fact]
    public async Task Receive_MoreThanTheSessionHasRoomFor_AllComeInOrder()
    {
        const int Count = 12_000;
        IHubReceiver receiver = await OpenAsync(Request(most: 1_000));
        Task arriving = _partition.ArriveAsync(Messages(0, Count));

        byte[][] came = await TakeAsync(receiver, Count);

        await SoonAsync(arriving);
        for (int n = 0; n < Count; n++)
        {
            came[n].AsSpan().SequenceEqual(Message(n)).ShouldBeTrue($"message {n}");
        }
    }

    /// <summary>
    /// What came before it comes out first, and nothing behind it, also if the hub goes on and does not confirm the end of the link.
    /// </summary>
    [Fact]
    public async Task Receive_AHubThatSendsMoreThanItWasAskedFor_Ends()
    {
        _partition.ConfirmsAnEnd = false;
        IHubReceiver receiver = await OpenAsync(Request(most: 2));
        (await SoonAsync(receiver.ReceiveAsync(s_fired).AsTask())).IsGivenUp.ShouldBeTrue();
        await _partition.ArriveAsync(Message(1), Message(2));
        await SignInStage.UntilAsync(() => _partition.Sent == 2);

        await _partition.SendUnaskedAsync(Message(3));
        // To ask again before the library has seen it would allow it.
        await SoonAsync(_partition.HasLeft);
        await _partition.SendUnaskedAsync(Message(4));
        await SoonAsync(_partition.HasReadAllAsync());

        await ShouldHaveComeBeforeTheEndAsync(receiver, Message(1), Message(2));
    }

    /// <summary>
    /// The hub begins to send a message, and then either ends it or takes it back. In the second case nothing of it comes out, and the read ends behind what had come before,
    /// which nobody has taken yet.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Receive_AMessageThatTheHubEndsOrTakesBack_ComesOnlyIfItIsEnded(bool counts)
    {
        IHubReceiver receiver = await OpenAsync();
        // It makes room for messages.
        (await SoonAsync(receiver.ReceiveAsync(s_fired).AsTask())).IsGivenUp.ShouldBeTrue();
        await _partition.ArriveAsync(Message(1));
        await SignInStage.UntilAsync(() => _partition.Sent == 1);

        await _partition.SendInTwoFramesAsync(Message(2), counts);

        if (counts)
        {
            (await TakeAsync(receiver, 2)).ShouldBe([Message(1), Message(2)]);
        }
        else
        {
            await SoonAsync(_hub.ShouldNotBeNull().Closed);
            await ShouldHaveComeBeforeTheEndAsync(receiver, Message(1));
        }
    }

    [Fact]
    public async Task Receive_AMessageOfTheLargestSize_ComesWhole()
    {
        IHubReceiver receiver = await OpenAsync();
        Task<byte[][]> taking = TakeAsync(receiver, 1);

        await _partition.ArriveAsync(Message(1, HubReceiver.LargestMessage));

        (await taking)[0].AsSpan().SequenceEqual(Message(1, HubReceiver.LargestMessage)).ShouldBeTrue();
    }

    [Fact]
    public async Task Receive_AMessageThatIsTooLarge_EndsBehindTheOnesBefore()
    {
        IHubReceiver receiver = await OpenAsync();
        (await SoonAsync(receiver.ReceiveAsync(s_fired).AsTask())).IsGivenUp.ShouldBeTrue();

        await _partition.ArriveAsync(Message(1), Message(2, HubReceiver.LargestMessage + 1), Message(3));

        await ShouldHaveComeBeforeTheEndAsync(receiver, Message(1));
    }

    [Fact]
    public async Task Receive_AMessageThatIsMissing_EndsBeforeTheNextOne()
    {
        IHubReceiver receiver = await OpenAsync();
        (await SoonAsync(receiver.ReceiveAsync(s_fired).AsTask())).IsGivenUp.ShouldBeTrue();
        await _partition.ArriveAsync(Message(1), Message(2));
        await SignInStage.UntilAsync(() => _partition.Sent == 2);

        _partition.NextNumber++;
        await _partition.ArriveAsync(Message(4), Message(5));

        await ShouldHaveComeBeforeTheEndAsync(receiver, Message(1), Message(2));
        // The first ending stands, whatever the hub says after it.
        await _partition.DetachAsync("com.microsoft:server-busy");
        await SoonAsync(_partition.HasReadAllAsync());
        await ShouldEndAsync(receiver, HubEndingKind.BadAnswer);
    }

    /// <summary>The numbers have 32 bits, and begin anew.</summary>
    [Fact]
    public async Task Receive_NumbersThatBeginAnew_GoOn()
    {
        _partition.NextNumber = uint.MaxValue;
        IHubReceiver receiver = await OpenAsync();
        Task<byte[][]> taking = TakeAsync(receiver, 3);

        await _partition.ArriveAsync(Messages(1, 3));

        (await taking).ShouldBe(Messages(1, 3));
    }

    private static async Task ShouldHaveComeBeforeTheEndAsync(IHubReceiver receiver, params byte[][] before)
    {
        List<byte[]> came = [];
        HubDelivery there;
        while ((there = await TakeAsync(receiver)).Messages is { } messages)
        {
            came.AddRange(messages.Select(static m => m.ToArray()));
        }
        came.ToArray().ShouldBe(before);
        there.Ending.ShouldBe(
            new HubEnding(HubEndingKind.BadAnswer, HubStep.Receiving, Connection: receiver.Connection)
        );
        await ShouldEndAsync(receiver, HubEndingKind.BadAnswer);
    }

    [Fact]
    public async Task Receive_AfterAWaitWasGivenUp_GivesWhatCameMeanwhile()
    {
        IHubReceiver receiver = await OpenAsync();
        using CancellationTokenSource stop = new();
        Task<HubDelivery> waiting = receiver.ReceiveAsync(stop.Token).AsTask();
        await stop.CancelAsync();
        (await SoonAsync(waiting)).IsGivenUp.ShouldBeTrue();

        await _partition.ArriveAsync(Message(1));

        (await TakeAsync(receiver, 1)).ShouldBe([Message(1)]);
    }

    /// <summary>The hub hears that it is over, and nobody asks for a token any more.</summary>
    [Fact]
    public async Task Close_WhileSomebodyWaits_GivesTheWaitUpAndClosesTheConnection()
    {
        IHubReceiver receiver = await OpenAsync();
        Task<HubDelivery> waiting = TakeAsync(receiver);
        int asked = _credential.Asked;

        receiver.Close();

        (await waiting).IsGivenUp.ShouldBeTrue();
        (await SoonAsync(_hub.ShouldNotBeNull().NextAsync(Cancel))).ShouldBeOfType<Close>().Error.ShouldBeNull();
        await SoonAsync(_hub.Closed);
        (await TakeAsync(receiver)).IsGivenUp.ShouldBeTrue();
        _clock.Advance(_credential.Lasts);
        _clock.Waiting.ShouldBe(0);
        _credential.Asked.ShouldBe(asked);
    }

    [Fact]
    public async Task Close_WithMessagesThatNobodyTook_DropsThem()
    {
        IHubReceiver receiver = await OpenAsync();
        (await SoonAsync(receiver.ReceiveAsync(s_fired).AsTask())).IsGivenUp.ShouldBeTrue();
        await _partition.ArriveAsync(Message(1));

        receiver.Close();
        receiver.Close();

        (await TakeAsync(receiver)).IsGivenUp.ShouldBeTrue();
    }

    [Fact]
    public async Task Open_ACallerThatGivesUpBeforeTheLinkIsOpen_HearsSoAndLeavesNothingOpen()
    {
        _partition.IsSilent = true;
        using CancellationTokenSource stop = new();
        Task<HubOpening> opening = TryAsync(stop: stop.Token);
        await SoonAsync(_partition.Asked);

        await stop.CancelAsync();

        HubEnding ending = (await opening).Ending.ShouldNotBeNull();
        (ending.Kind, ending.Step).ShouldBe((HubEndingKind.GivenUp, HubStep.OpeningLink));
        await SoonAsync(_hub.ShouldNotBeNull().Closed);
    }

    [Fact]
    public async Task Open_ACallerThatGivesUpWhileTheTokenIsHandedOver_HearsSoAndLeavesNothingOpen()
    {
        _desk.Status = null;
        using CancellationTokenSource stop = new();
        Task<HubOpening> opening = TryAsync(stop: stop.Token);
        await SoonAsync(_desk.NextAsync(Cancel));

        await stop.CancelAsync();

        HubEnding ending = (await opening).Ending.ShouldNotBeNull();
        (ending.Kind, ending.Step).ShouldBe((HubEndingKind.GivenUp, HubStep.SignIn));
        await SoonAsync(_hub.ShouldNotBeNull().Closed);
    }

    [Fact]
    public async Task Open_AHubThatRefusesTheToken_SaysSoAndLeavesNothingOpen()
    {
        _desk.Status = 401;

        HubEnding ending = (await TryAsync()).Ending.ShouldNotBeNull();

        (ending.Kind, ending.Step).ShouldBe((HubEndingKind.TokenRefused, HubStep.SignIn));
        await SoonAsync(_hub.ShouldNotBeNull().Closed);
    }

    [Fact]
    public async Task Open_ACredentialThatGivesNoToken_SaysSoAndConnectsToNothing()
    {
        _credential.Fails = new InvalidOperationException("made up");

        (await TryAsync()).Ending.ShouldBe(new HubEnding(HubEndingKind.NoToken, HubStep.SignIn));

        _hub.ShouldBeNull();
    }

    [Fact]
    public async Task Open_NoMemoryForTheToken_SaysSo()
    {
        _credential.Fails = Lack();

        (await TryAsync()).Ending.ShouldBe(new HubEnding(HubEndingKind.ConnectionLacksMemory, HubStep.SignIn));
    }

    [Fact]
    public async Task Open_ACallerThatHadGivenUp_ConnectsToNothing()
    {
        (await TryAsync(stop: s_fired)).Ending.ShouldBe(new HubEnding(HubEndingKind.GivenUp, HubStep.SignIn));

        _hub.ShouldBeNull();
    }

    [Fact]
    public async Task Open_ANameThatNoHubHas_AsksForNoToken()
    {
        (await TryAsync(Request(hub: "a/b"))).Ending.ShouldBe(
            new HubEnding(HubEndingKind.NotFound, HubStep.OpeningLink)
        );

        _credential.Asked.ShouldBe(0);
        _hub.ShouldBeNull();
    }

    [Fact]
    public async Task Open_NoStream_GivesItsEnding()
    {
        HubEnding none = new(HubEndingKind.ConnectionFailed, HubStep.Tls);

        HubOpening opening = await SoonAsync(
            Connector(() => Task.FromResult(new HubStreamOpening(none))).OpenAsync(Request(), Cancel)
        );

        opening.Ending.ShouldBe(none);
    }

    /// <summary>No call here fails, whatever goes wrong inside.</summary>
    [Theory]
    [InlineData(true, nameof(HubEndingKind.ConnectionLacksMemory))]
    [InlineData(false, nameof(HubEndingKind.Other))]
    public async Task Open_AStepThatThrows_IsAnEnding(bool lacksMemory, string kind)
    {
        Exception failure = lacksMemory ? Lack() : new InvalidOperationException("made up");

        HubOpening opening = await SoonAsync(
            Connector(() => Task.FromException<HubStreamOpening>(failure)).OpenAsync(Request(), Cancel)
        );

        opening.Ending.ShouldBe(new HubEnding(Enum.Parse<HubEndingKind>(kind), HubStep.Name));
    }

#pragma warning disable CA2201, MA0012 // It stands for the runtime's own one.
    private static OutOfMemoryException Lack() => new("made up");
#pragma warning restore CA2201, MA0012

    /// <summary>Gives a token for each call, or fails.</summary>
    private sealed class Credential : TokenCredential
    {
        public TimeSpan Lasts { get; set; } = TimeSpan.FromHours(1);

        public Exception? Fails { get; set; }

        public int Asked { get; private set; }

        public override AccessToken GetToken(TokenRequestContext requestContext, CancellationToken cancellationToken) =>
            throw new NotSupportedException("Spruit must not block a thread.");

        public override ValueTask<AccessToken> GetTokenAsync(
            TokenRequestContext requestContext,
            CancellationToken cancellationToken
        )
        {
            Asked++;
            return Fails is { } failure
                ? ValueTask.FromException<AccessToken>(failure)
                : ValueTask.FromResult(new AccessToken("made up", DateTimeOffset.UnixEpoch + Lasts));
        }
    }

    /// <summary>One try, and no second one.</summary>
    private sealed class OneTry : IRetryStrategy
    {
        public TimeSpan? WaitBefore(RetryContext next) => next.FailedTries == 0 ? TimeSpan.Zero : null;
    }
}
