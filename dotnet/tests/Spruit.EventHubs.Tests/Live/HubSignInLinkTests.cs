using System.Runtime.CompilerServices;
using Azure.Core;
using Shouldly;
using Spruit.EventHubs.Live;
using Xunit;

#pragma warning disable IDISP001, IDISP003 // The class closes what it has opened.
#pragma warning disable VSTHRD003 // The tests start something, do something else meanwhile, and wait for it only then.

namespace Spruit.EventHubs.Tests.Live;

/// <summary>
/// The sign-in on a real connection to a hub that speaks AMQP. The times are short: a connection on which nothing comes for two minutes counts as broken.
/// </summary>
public sealed class HubSignInLinkTests : IAsyncDisposable
{
    private const string HostName = "example.servicebus.windows.net";
    private const long Number = 7;

    /// <summary>It stands for a token, and must not be in anything that comes back.</summary>
    private const string Secret = "a-word-that-stands-for-a-token";

    private readonly SignInStage _stage = new();
    private readonly FakeTokenDesk _desk = new();
    private FakeHub? _hub;
    private HubConnection? _connection;
    private HubTokenLink? _link;

    public async ValueTask DisposeAsync()
    {
        if (_connection is not null)
        {
            Task closing = _connection.DisposeAsync().AsTask();
            _stage.Clock.Advance(HubConnection.CloseLimit);
            await closing.WaitAsync(TimeSpan.FromMinutes(2), SignInStage.Cancel);
        }
        if (_hub is not null)
        {
            await _hub.DisposeAsync();
        }
    }

    private async Task<HubSeat> ConnectedAsync(Func<Stream, Stream>? on = null)
    {
        _hub = await FakeHub.StartAsync(desk: _desk);
        HubConnectionOpening opening = await SignInStage.SoonAsync(
            HubConnection.OpenAsync(
                on?.Invoke(_hub.Client) ?? _hub.Client,
                HostName,
                Number,
                _stage.Clock,
                SignInStage.Cancel
            )
        );
        _connection = opening.Connection.ShouldNotBeNull();
        _link = new HubTokenLink(_connection, HostName);
        return _stage.SignIn.On(_connection, _link);
    }

    private Task<HandedOver> CameAsync() => SignInStage.SoonAsync(_desk.NextAsync(SignInStage.Cancel));

    /// <summary>The token goes to the hub of this sign-in, and the new one goes the same way.</summary>
    [Fact]
    public async Task Renewal_OnARealConnection_ReachesTheHub()
    {
        HubSeat seat = await ConnectedAsync();
        HubTokenUse use = await _stage.WithAFetchedOneAsync(Secret, 360);
        HubTokenResult result = await _stage.OpenAsync(seat, use);
        result.IsTaken.ShouldBeTrue();
        HandedOver first = await CameAsync();
        using HubReceiving receiving = seat.Receives();
        await _stage.SleepsUntilAsync(60);
        _stage.At(60);
        (await _stage.AskedAsync()).Give("two", 3600);

        HandedOver second = await CameAsync();

        string.Equals(first.Token, Secret, StringComparison.Ordinal).ShouldBeTrue();
        (first.Name, second.Name, second.Token).ShouldBe(
            ("amqp://example.servicebus.windows.net/orders", "amqp://example.servicebus.windows.net/orders", "two")
        );
        await SignInStage.UntilAsync(() => _stage.SignIn.Rules.Held is { Token.Token: "two" });
        // What can be printed shows no token. The control: the token itself does.
        string.Concat(use, use.Token, result, seat, receiving, _stage.SignIn, _stage.SignIn.Rules, seat.Taken)
            .Contains(Secret, StringComparison.Ordinal)
            .ShouldBeFalse();
        use.Token.ShouldNotBeNull().Token.Token.Contains(Secret, StringComparison.Ordinal).ShouldBeTrue();
    }

    /// <summary>Memory runs out as the connection writes. The opening that waits for its token there hears that the connection has ended for that.</summary>
    [Fact]
    public async Task SignInAsync_WriteLacksMemory_SaysWhyTheConnectionEnded()
    {
        ToldClient? client = null;
        HubSeat seat = await ConnectedAsync(inner => client = new ToldClient(inner) { Failure = Lack() });
        HubTokenUse use = await _stage.WithAFetchedOneAsync(Secret, 360);
        client.ShouldNotBeNull().CannotWrite = true;

        (await _stage.OpenAsync(seat, use)).ShouldBe(
            new HubTokenResult(new HubEnding(HubEndingKind.ConnectionLacksMemory, HubStep.SignIn, Connection: Number))
        );
    }

    /// <summary>
    /// The connection runs out of memory while the renewal hands a token over on it: as that goes out, or while the hub's answer is awaited. The library hears
    /// nothing. The hand-over ends at once all the same, and not only when its time is up, since the clock stands still here. The read on another connection goes on.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Renewal_ConnectionLacksMemory_EndsTheHandOverAtOnceAndNoOtherRead(bool isTheWrite)
    {
        ToldClient? told = null;
        BreakingClient? client = null;
        HubSeat seat = await ConnectedAsync(inner =>
            client = new BreakingClient(told = new ToldClient(inner) { Failure = Lack() })
        );
        HubTokenUse use = await _stage.WithAFetchedOneAsync(Secret, 360);
        (await _stage.OpenAsync(seat, use)).IsTaken.ShouldBeTrue();
        await CameAsync();
        using HubReceiving receiving = seat.Receives();
        (HubSeat elsewhere, StageLine line) = _stage.Connection();
        using HubReceiving other = await _stage.ReceivingAsync(elsewhere, line);
        await _stage.SleepsUntilAsync(60);
        _desk.Status = null;
        told.ShouldNotBeNull().CannotWrite = isTheWrite;
        _stage.At(60);
        (await _stage.AskedAsync()).Give("two", 3600);
        (await line.NextAsync()).Take();
        if (!isTheWrite)
        {
            await CameAsync();
            client.ShouldNotBeNull().BreakTheRead();
        }

        // Each comes on a thread of its own: that the hand-over is over, and that the connection is.
        await _stage.IsOverAsync(seat);
        await SignInStage.UntilAsync(() => seat.IsOver);
        await _stage.IsOverAsync(elsewhere);
        _connection!.HowItEnded.ShouldNotBeNull().Kind.ShouldBe(HubEndingKind.ConnectionLacksMemory); // It was opened above.
        other.HasToEnd.IsCompleted.ShouldBeFalse();
        (_stage.SignIn.Rules.Receivers, _stage.SignIn.Rules.Held?.Token.Token).ShouldBe((1, "two"));
    }

#pragma warning disable CA2201, MA0012 // It stands in for the runtime's.
    private static OutOfMemoryException Lack() => new("made up");
#pragma warning restore CA2201, MA0012

    /// <summary>
    /// Hubs of one namespace can share a connection. One of them is closed, and the connection lives on. Nothing of that hub stays in memory, its token and the
    /// program's credential included.
    /// </summary>
    [Fact]
    public async Task Close_ConnectionLivesOn_LetsTheHubGo()
    {
        HubSeat seat = await ConnectedAsync();
        HubConnection connection = _connection.ShouldNotBeNull();
        WeakReference closed = await ClosedHubAsync(connection, _link.ShouldNotBeNull());

        await SignInStage.UntilAsync(() =>
        {
#pragma warning disable S1215 // Whether something can be collected is the question here.
            GC.Collect();
#pragma warning restore S1215
            return !closed.IsAlive;
        });

        connection.HowItEnded.ShouldBeNull();
        (await _stage.OpenAsync(seat, await _stage.WithAFetchedOneAsync("one", 3600))).IsTaken.ShouldBeTrue();
        GC.KeepAlive(connection);
    }

    /// <summary>
    /// A program's call can carry something along, such as the trace of one request. It is not kept for as long as the connection lives.
    /// </summary>
    [Fact]
    public async Task On_CallCarriesSomethingAlong_DoesNotKeepIt()
    {
        await ConnectedAsync();
        HubConnection connection = _connection.ShouldNotBeNull();
        WeakReference carried = OnWithSomethingAlong(connection, _link.ShouldNotBeNull());

        await SignInStage.UntilAsync(() =>
        {
#pragma warning disable S1215 // Whether something can be collected is the question here.
            GC.Collect();
#pragma warning restore S1215
            return !carried.IsAlive;
        });

        connection.HowItEnded.ShouldBeNull();
        GC.KeepAlive(connection);
    }

    /// <summary>It is made here, so that no variable of the test holds it.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private WeakReference OnWithSomethingAlong(HubConnection connection, HubTokenLink link)
    {
        AsyncLocal<object?> along = new() { Value = new object() };
        WeakReference carried = new(along.Value);
        _stage.SignIn.On(connection, link);
        along.Value = null;
        return carried;
    }

    /// <summary>
    /// The program has suppressed the flow of what its call carries along already. By Microsoft's page, .NET could throw then. It doesn't, the flow stays
    /// suppressed for the program, and the connection works: a token is handed over on it, and its end is heard.
    /// </summary>
    [Fact]
    public async Task On_FlowIsSuppressedAlready_WorksAndLeavesItSo()
    {
        await ConnectedAsync();
        HubSeat seat = OnWithTheFlowSuppressed(_connection.ShouldNotBeNull(), _link.ShouldNotBeNull());

        (await _stage.OpenAsync(seat, await _stage.WithAFetchedOneAsync("one", 3600))).IsTaken.ShouldBeTrue();

        await _hub.ShouldNotBeNull().SendAsync(0, _desk.EndOf(null));
        await SignInStage.UntilAsync(() => seat.IsOver);
    }

    /// <summary>Nothing is awaited here, since the flow has to be given back on the same thread.</summary>
    private HubSeat OnWithTheFlowSuppressed(HubConnection connection, HubTokenLink link)
    {
        using AsyncFlowControl suppressed = ExecutionContext.SuppressFlow();
        HubSeat seat = _stage.SignIn.On(connection, link);
        ExecutionContext.IsFlowSuppressed().ShouldBeTrue();
        return seat;
    }

    /// <summary>Another hub on the same connection, with a taken token, and closed. It is made here, so that no variable of the test holds it.</summary>
    private async Task<WeakReference> ClosedHubAsync(HubConnection connection, HubTokenLink link)
    {
        SignInStage other = new(_stage.Clock, "parcels");
        HubSeat seat = other.SignIn.On(connection, link);
        (await other.OpenAsync(seat, await other.WithAFetchedOneAsync("theirs", 3600))).IsTaken.ShouldBeTrue();
        await CameAsync();
        other.SignIn.Close();
        seat.Taken.ShouldBeNull();
        return new WeakReference(other.SignIn);
    }

    /// <summary>
    /// The hub answers a renewed token only after the renewal has given up, and refuses it. Nobody hears of that: the held token stays, no read ends, and the
    /// next attempt goes on as always.
    /// </summary>
    [Fact]
    public async Task Renewal_HubRefusesTooLate_ChangesNothing()
    {
        HubSeat seat = await ConnectedAsync();
        (await _stage.OpenAsync(seat, await _stage.WithAFetchedOneAsync("one", 330))).IsTaken.ShouldBeTrue();
        await CameAsync();
        using HubReceiving receiving = seat.Receives();
        // By 120, the connection would count as silent if the hub's late answer had not been read yet.
        await _stage.SleepsUntilAsync(30);
        _desk.Status = null;
        _stage.At(30);
        (await _stage.AskedAsync()).Give("two", 3600);
        HandedOver late = await CameAsync();
        await _stage.SleepsUntilAsync(60);
        _stage.At(60);
        await _stage.IsOverAsync(seat);

        await _desk.AnswerAsync(late.Request, 401);

        // The hub's answers come in order. So once this one is there, the late one was read.
        _desk.Status = 202;
        (
            await SignInStage.SoonAsync(
                _link
                    .ShouldNotBeNull()
                    .HandOverAsync(
                        new AccessToken("for another hub", DateTimeOffset.MaxValue),
                        "other",
                        SignInStage.Cancel
                    )
            )
        ).ShouldBeNull();
        await CameAsync();
        (_stage.SignIn.Rules.Held?.Token.Token, seat.Taken?.Token.Token).ShouldBe(("one", "one"));
        await _stage.SleepsUntilAsync(90);
        _stage.At(90);
        (await _stage.AskedAsync()).Give("three", 3700);
        (await CameAsync()).Token.ShouldBe("three");
        await SignInStage.UntilAsync(() => _stage.SignIn.Rules.Held is { Token.Token: "three" });
        receiving.HasToEnd.IsCompleted.ShouldBeFalse();
        (seat.Taken?.Token.Token).ShouldBe("three");
    }

    /// <summary>
    /// Two hubs of a namespace share a connection. The renewal of one lacks memory, and only its read ends. The other hub's token is renewed on that connection
    /// as always.
    /// </summary>
    [Fact]
    public async Task Renewal_LacksMemoryForOneHub_LeavesTheOtherOnTheSameConnection()
    {
        HubSeat seat = await ConnectedAsync();
        SignInStage other = new(_stage.Clock, "others");
        HubSeat beside = other.SignIn.On(_connection.ShouldNotBeNull(), _link.ShouldNotBeNull());
        (await _stage.OpenAsync(seat, await _stage.WithAFetchedOneAsync("one", 330))).IsTaken.ShouldBeTrue();
        (await other.OpenAsync(beside, await other.WithAFetchedOneAsync("its own", 330))).IsTaken.ShouldBeTrue();
        await CameAsync();
        await CameAsync();
        using HubReceiving ends = seat.Receives();
        using HubReceiving goesOn = beside.Receives();
        await SignInStage.UntilAsync(() => _stage.Clock.TimersFor(TimeSpan.FromSeconds(30)) == 2);
        _stage.At(30);
#pragma warning disable CA2201, MA0012 // It stands for a lack of memory. Only the runtime throws a real one.
        (await _stage.AskedAsync()).Fail(new OutOfMemoryException());
#pragma warning restore CA2201, MA0012

        await SignInStage.SoonAsync(ends.HasToEnd);

        (await other.AskedAsync()).Give("its next", 3600);
        HandedOver came = await CameAsync();
        (came.Token, came.Name).ShouldBe(("its next", "amqp://example.servicebus.windows.net/others"));
        await SignInStage.UntilAsync(() => other.SignIn.Rules.Held is { Token.Token: "its next" });
        goesOn.HasToEnd.IsCompleted.ShouldBeFalse();
    }

    /// <summary>The hub ends the connection while an opening waits for its answer. That one hears why, and so does each later one.</summary>
    [Fact]
    public async Task SignInAsync_HubEndsTheConnection_SaysWhy()
    {
        HubSeat seat = await ConnectedAsync();
        _desk.Status = null;
        HubTokenUse use = await _stage.WithAFetchedOneAsync("one", 3600);
        Task<HubTokenResult> opening = _stage.OpenAsync(seat, use);
        await CameAsync();

        await _hub.ShouldNotBeNull().SendAsync(0, _desk.EndOf(null));

        HubEnding ended = (await opening).Ending.ShouldNotBeNull();
        (ended.Kind, ended.Step, ended.Connection).ShouldBe(
            (HubEndingKind.ClosedWithoutError, HubStep.SignIn, (long?)Number)
        );
        await SignInStage.UntilAsync(() => seat.IsOver);
        (await _stage.OpenAsync(seat, await _stage.WithTheHeldOneAsync())).Ending.ShouldBe(ended);
        seat.Receives().Dispose();
        _stage.SignIn.Rules.Receivers.ShouldBe(0);
    }
}

/// <summary>The client's end of a connection. The read that waits on it can end with a lack of memory.</summary>
internal sealed class BreakingClient(Stream inner) : DelegatingStream(inner)
{
    private readonly TaskCompletionSource<int> _breaks = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>The read that waits, or the next one, fails. The library is not told of that.</summary>
#pragma warning disable CA2201, MA0012 // It stands in for the runtime's.
    public void BreakTheRead() => _breaks.TrySetException(new OutOfMemoryException("made up"));
#pragma warning restore CA2201, MA0012

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        Task<int> read = base.ReadAsync(buffer, cancellationToken).AsTask();
        return await await Task.WhenAny(read, _breaks.Task);
    }
}
