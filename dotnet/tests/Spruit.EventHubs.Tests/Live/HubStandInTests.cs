using Shouldly;
using Spruit.EventHubs.Live;
using Xunit;

namespace Spruit.EventHubs.Tests.Live;

/// <summary>The stand-in keeps the contract.</summary>
public sealed class HubStandInTests : HubContractTests
{
    private static readonly DateTimeOffset s_time = DateTimeOffset.FromUnixTimeMilliseconds(LiveMessages.Time);

    private protected override IHubConnector Connector => Hub;

    /// <summary>A test that runs a reader goes on when only the test can bring something, and it sees that here.</summary>
    [Fact]
    public async Task OpenCalls_WhileACallWaits_CountsIt()
    {
        IHubReceiver receiver = await OpenAsync(Request());
        Hub.OpenCalls.ShouldBe(0);
        Task<HubDelivery> wait = TakeAsync(receiver);
        Hub.OpenCalls.ShouldBe(1);
        Hub.Partition().Arrive(Events(1, 1));
        Hub.OpenCalls.ShouldBe(0);
        (await wait).Messages.ShouldNotBeNull();
        receiver.Close();
    }

    /// <summary>It counts the bytes of each message as they are. A tighter bound than the shared list has.</summary>
    [Theory]
    [InlineData(4, long.MaxValue, 4)]
    [InlineData(100, 4, 2)]
    [InlineData(100, 1, 1)]
    public async Task Receive_ACallerThatDoesNotTake_LeavesExactlySoManyWaiting(int most, long bytes, int waiting)
    {
        IHubReceiver receiver = await OpenAsync(Request(most: most, bytes: bytes));
        await ShouldHaveNothingAsync(receiver);
        Hub.Partition().Arrive(Events(1, 50));
        Hub.Sent.ShouldBe(waiting);
        (await TakeAsync(receiver, 50)).ShouldBe(Enumerable.Range(1, 50));
        Hub.MostWaiting.ShouldBe(waiting);
    }

    [Fact]
    public async Task Receive_WhileAnotherCallWaits_IsAnErrorOfTheCaller()
    {
        IHubReceiver receiver = await OpenAsync(Request());
        Task<HubDelivery> wait = TakeAsync(receiver);
        await Should.ThrowAsync<InvalidOperationException>(() => TakeAsync(receiver));
        receiver.Close();
        (await wait).IsGivenUp.ShouldBeTrue();
    }

    /// <summary>What no run against a real hub has shown fails the test, instead of being guessed.</summary>
    [Fact]
    public async Task Receive_WhenTheNextEventHasAgedOut_FailsTheTest()
    {
        Hub.Partition().Arrive(Events(1, 5));
        IHubReceiver receiver = await OpenAsync(Request(most: 1));
        Hub.Partition().AgeOut(4);
        await Should.ThrowAsync<InvalidOperationException>(() => TakeAsync(receiver));
    }

    [Fact]
    public async Task Open_AnOffsetThatNoEventHas_FailsTheTest()
    {
        await Should.ThrowAsync<InvalidOperationException>(() => OpenAsync(Request(HubPlace.At("77"))));
    }

    /// <summary>As in the run against a real hub: an event of exactly that time is left out. It counts whole milliseconds.</summary>
    [Theory]
    [InlineData(0, 1)]
    [InlineData(1, 2)]
    [InlineData(2, 4)]
    public async Task Open_ATime_BeginsBehindIt(int milliseconds, int first)
    {
        Hub.Partition()
            .Arrive([
                .. Events(1, 2).Select(static one => one with { Time = s_time.AddMilliseconds(one.Number) }),
                .. Events(3, 3).Select(static one => one with { Time = s_time.AddMilliseconds(2.5) }),
                .. Events(4, 4).Select(static one => one with { Time = s_time.AddMilliseconds(4) }),
            ]);

        IHubReceiver receiver = await OpenAsync(Request(HubPlace.After(s_time.AddMilliseconds(milliseconds))));

        (await TakeAsync(receiver, 1))[0].ShouldBe(first);
        receiver.Close();
    }

    /// <summary>The first two events have gone. One has no time, and the other one is later than the ones that are left.</summary>
    [Fact]
    public async Task Open_ATimeAndEventsThatHaveGone_GoesByTheOthers()
    {
        Hub.Partition()
            .Arrive([
                .. Events(1, 1),
                .. Events(2, 2).Select(static one => one with { Time = s_time.AddMilliseconds(9) }),
                .. Events(3, 4).Select(static one => one with { Time = s_time.AddMilliseconds(one.Number) }),
            ]);
        Hub.Partition().AgeOut(2);

        IHubReceiver receiver = await OpenAsync(Request(HubPlace.After(s_time.AddMilliseconds(3))));

        (await TakeAsync(receiver, 1))[0].ShouldBe(4);
        receiver.Close();
    }

    [Fact]
    public async Task Open_ATimeAndAnEventWithoutOne_FailsTheTest()
    {
        Hub.Partition().Arrive(Events(1, 1));
        await Should.ThrowAsync<InvalidOperationException>(() =>
            OpenAsync(Request(HubPlace.After(DateTimeOffset.UnixEpoch)))
        );
    }

    [Fact]
    public void Arrive_ANumberThatIsNotGreater_FailsTheTest()
    {
        Hub.Partition().Arrive(Events(1, 5));
        Should.Throw<InvalidOperationException>(() => Hub.Partition().Arrive(Events(5, 5)));
    }

    [Fact]
    public async Task Openings_ARefusedOne_IsNotedToo()
    {
        ReceiverRequest request = Request(HubPlace.At(3));
        (await SoonAsync(Hub.OpenAsync(request, CancellationToken.None))).IsOpen.ShouldBeFalse();
        Hub.Openings.ShouldBe([request]);
    }

    /// <summary>What the hub says about the end of a receiver comes over the connection too.</summary>
    [Fact]
    public async Task Receive_EndedDuringASilence_HearsOfItAfterwards()
    {
        IHubReceiver receiver = await OpenAsync(Request());
        Hub.Current.FallSilent();
        Hub.Partition().EndReceivers(HubEndingKind.AnotherReader, HubCondition.LinkStolen);
        await ShouldHaveNothingAsync(receiver);
        Hub.Current.Resume();
        (await TakeAsync(receiver)).Ending.ShouldNotBeNull().Kind.ShouldBe(HubEndingKind.AnotherReader);
    }

    [Fact]
    public async Task Open_ASixthReceiver_IsRefused()
    {
        List<IHubReceiver> open = [];
        for (int i = 0; i < 5; i++)
        {
            open.Add(await OpenAsync(Request()));
        }
        HubEnding refused = (
            await SoonAsync(Hub.OpenAsync(Request(), CancellationToken.None))
        ).Ending.ShouldNotBeNull();
        refused.Kind.ShouldBe(HubEndingKind.TooManyReaders);
        open[0].Close();
        (await SoonAsync(Hub.OpenAsync(Request(), CancellationToken.None))).IsOpen.ShouldBeTrue();
    }

    /// <summary>A call that waits counts also if the hub has ended the receiver and the news cannot get through.</summary>
    [Fact]
    public async Task OpenCalls_OfAReceiverThatEndsInASilence_CountsUntilItHears()
    {
        IHubReceiver receiver = await OpenAsync(Request());
        Task<HubDelivery> wait = TakeAsync(receiver);
        Hub.Current.FallSilent();
        Hub.Partition().EndReceivers(HubEndingKind.AnotherReader);
        Hub.OpenCalls.ShouldBe(1);
        Hub.Current.Resume();
        Hub.OpenCalls.ShouldBe(0);
        (await wait).Ending.ShouldNotBeNull();
    }

    [Fact]
    public async Task Arrive_MemoryThatTheTestGoesOnWritingTo_IsCopied()
    {
        byte[] written = Message(1);
        Hub.Partition().Arrive(new HeldEvent(1, "10", written));
        written[1] = 0;
        IHubReceiver receiver = await OpenAsync(Request());
        (await TakeAsync(receiver, 1)).ShouldBe([1]);
    }

    /// <summary>Only "behind -1" was tried, and that is the beginning.</summary>
    [Fact]
    public async Task Open_AtANumberBelowZero_FailsTheTest()
    {
        Hub.Partition().Arrive(Events(1, 1));
        foreach (HubPlace place in new[] { HubPlace.At(-1), HubPlace.At(-2), HubPlace.After(-2) })
        {
            await Should.ThrowAsync<InvalidOperationException>(() => OpenAsync(Request(place)));
        }
        (await TakeAsync(await OpenAsync(Request(HubPlace.After(-1))), 1)).ShouldBe([1]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Open_AtANumberThatTheHubHasLeftOut_FailsTheTest(bool after)
    {
        Hub.Partition().Arrive([.. Events(1, 1), .. Events(3, 3)]);
        HubPlace place = after ? HubPlace.After(2) : HubPlace.At(2);
        await Should.ThrowAsync<InvalidOperationException>(() => OpenAsync(Request(place)));
    }

    /// <summary>There is no greater number, so a sum would begin again at the smallest one.</summary>
    [Fact]
    public async Task Open_AfterTheGreatestNumberOfAll_Waits()
    {
        Hub.Partition().Arrive(Events(1, 1));
        Hub.Partition().Arrive(new HeldEvent(long.MaxValue, "x", Message(2)));
        IHubReceiver receiver = await OpenAsync(Request(HubPlace.After(long.MaxValue)));
        (
            await SoonAsync(receiver.ReceiveAsync(new CancellationToken(canceled: true)).AsTask())
        ).IsGivenUp.ShouldBeTrue();
    }

    [Fact]
    public async Task Open_AnotherHubOrGroup_FailsTheTest()
    {
        await OpenAsync(Request());
        foreach (
            ReceiverRequest other in new[]
            {
                Request() with
                {
                    Namespace = "other",
                },
                Request() with
                {
                    Hub = "other",
                },
                Request() with
                {
                    ConsumerGroup = "other",
                },
            }
        )
        {
            await Should.ThrowAsync<InvalidOperationException>(() => OpenAsync(other));
        }
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(1, 0)]
    public async Task Open_WithALimitOfNothing_FailsTheTest(int most, long bytes)
    {
        await Should.ThrowAsync<InvalidOperationException>(() => OpenAsync(Request(most: most, bytes: bytes)));
    }

    [Fact]
    public async Task Open_OnASilentConnection_FailsTheTest()
    {
        Hub.Current.FallSilent();
        await Should.ThrowAsync<InvalidOperationException>(() => OpenAsync(Request()));
    }

    /// <summary>A broken connection is never used again. One that is still good stays in use if another one breaks.</summary>
    [Fact]
    public async Task Break_OfTheConnectionInUse_OpensTheNextReceiverOnAnother()
    {
        StandInConnection broken = Hub.Current;
        broken.Break();
        IHubReceiver first = await OpenAsync(Request());
        first.Connection.ShouldNotBe(broken.Number);
        broken.Break();
        IHubReceiver second = await OpenAsync(Request());
        second.Connection.ShouldBe(first.Connection);
    }

    [Fact]
    public void NewConnection_OfAnotherHub_HasAnotherNumber()
    {
        new HubStandIn().Current.Number.ShouldNotBe(new HubStandIn().Current.Number);
    }
}
