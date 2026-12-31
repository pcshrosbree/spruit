using System.Globalization;
using Microsoft.Azure.Amqp;
using Microsoft.Azure.Amqp.Encoding;
using Microsoft.Azure.Amqp.Framing;
using Microsoft.Azure.Amqp.Sasl;
using Shouldly;
using Spruit.EventHubs.Live;
using Spruit.EventHubs.Tests.Reading;
using Spruit.EventHubs.Tests.Retries;
using Xunit;

#pragma warning disable IDISP001, IDISP016, IDISP017 // The class closes the connections. Tests that check how a connection closes also close it themselves.
#pragma warning disable VSTHRD003, IDISP013 // The tests start something, do something else meanwhile, and wait for it only then.

namespace Spruit.EventHubs.Tests.Live;

/// <summary>Greeting a hub, and what is said when a connection ends. The clock stands still until a test moves it.</summary>
public sealed class HubConnectionTests : IAsyncDisposable
{
    private const string HostName = "example.servicebus.windows.net";
    private const long Number = 7;

    /// <summary>Of real time. What does not end fails the test, and does not hold it up for ever.</summary>
    private static readonly TimeSpan s_longEnough = TimeSpan.FromMinutes(2);

    private readonly SetClock _clock = new();
    private readonly List<HubConnection> _opened = [];

    /// <summary>Closes what a test has opened. A hub that does not answer is waited for by the clock, so the clock moves on.</summary>
    public async ValueTask DisposeAsync()
    {
        foreach (HubConnection connection in _opened)
        {
            Task closing = connection.DisposeAsync().AsTask();
            _clock.Advance(HubConnection.CloseLimit);
            await closing.WaitAsync(s_longEnough);
        }
    }

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private static Task<T> SoonAsync<T>(Task<T> task) => task.WaitAsync(s_longEnough, Cancel);

    private static Task SoonAsync(Task task) => task.WaitAsync(s_longEnough, Cancel);

    private Task<HubConnectionOpening> OpenAsync(
        FakeHub hub,
        CancellationToken? stop = null,
        TimeSpan? signOfLife = null
    ) => SoonAsync(HubConnection.OpenAsync(hub.Client, HostName, Number, _clock, stop ?? Cancel, signOfLife));

    private async Task<HubConnection> OpenedAsync(FakeHub hub, TimeSpan? signOfLife = null)
    {
        HubConnectionOpening opening = await OpenAsync(hub, signOfLife: signOfLife);
        opening.Ending.ShouldBeNull();
        return Keep(opening);
    }

    private HubConnection Keep(HubConnectionOpening opening)
    {
        HubConnection connection = opening.Connection.ShouldNotBeNull();
        _opened.Add(connection);
        return connection;
    }

    private Task<HubConnectionOpening> OpenAsync(ScriptedHub hub, CancellationToken? stop = null) =>
        SoonAsync(HubConnection.OpenAsync(hub, HostName, Number, _clock, stop ?? Cancel));

    /// <summary>Why there is no connection.</summary>
    private static HubEnding Refusal(HubEndingKind kind, HubCondition condition = HubCondition.None) =>
        new(kind, HubStep.SignIn, condition, Number);

    private static byte[] Greeting(uint often = 120_000, string? error = null)
    {
        // The library puts half of this into the frame.
        Open open = new() { ContainerId = "fake", IdleTimeOut = often * 2 };
        if (error is not null)
        {
            open.Properties = new Fields
            {
                {
                    "com.microsoft:open-error",
                    new Error { Condition = error }
                },
            };
        }
        return FakeHub.Encode(FrameType.Amqp, open);
    }

    [Fact]
    public async Task Open_HubThatGreets_IsOpenAndHasSaidWhatItWants()
    {
        await using FakeHub hub = await FakeHub.StartAsync();

        HubConnection connection = await OpenedAsync(hub);

        connection.Number.ShouldBe(Number);
        connection.Ended.IsCompleted.ShouldBeFalse();
        hub.Mechanism.ShouldBe("MSSBCBS");
        Open greeting = hub.Greeting.ShouldNotBeNull();
        greeting.HostName.ShouldBe(HostName);
        greeting.IdleTimeOut.ShouldBe(60_000u);
        greeting.MaxFrameSize.ShouldBe(65_536u);
    }

    /// <summary>No token has been asked for yet. So this says nothing about a right, and does not end a read at once.</summary>
    [Fact]
    public async Task Open_LoginRefused_IsAnotherReason()
    {
        await using FakeHub hub = await FakeHub.StartAsync(new FakeGreeting { Login = SaslCode.Auth });

        (await OpenAsync(hub)).Ending.ShouldBe(Refusal(HubEndingKind.Other));
        await SoonAsync(hub.Closed);
    }

    [Theory]
    [InlineData(FakeStep.Login)]
    [InlineData(FakeStep.Outcome)]
    [InlineData(FakeStep.Header)]
    [InlineData(FakeStep.Open)]
    internal async Task Open_HubThatHangsUp_HasFailedAndTheHubHasSaidNothing(FakeStep before)
    {
        await using FakeHub hub = await FakeHub.StartAsync(new FakeGreeting { StopsBefore = before });
        Task<HubConnectionOpening> opening = OpenAsync(hub);
        await SoonAsync(hub.Reached);

        hub.HangUp();

        (await opening).Ending.ShouldBe(Refusal(HubEndingKind.ConnectionFailed));
    }

    [Theory]
    [InlineData(FakeStep.Login)]
    [InlineData(FakeStep.Outcome)]
    [InlineData(FakeStep.Header)]
    [InlineData(FakeStep.Open)]
    internal async Task Open_HubThatFallsSilent_EndsWhenTheCallerGivesUpAndCloses(FakeStep before)
    {
        await using FakeHub hub = await FakeHub.StartAsync(new FakeGreeting { StopsBefore = before });
        using CancellationTokenSource stop = new();
        Task<HubConnectionOpening> opening = OpenAsync(hub, stop.Token);
        await SoonAsync(hub.Reached);
        opening.IsCompleted.ShouldBeFalse();

        await stop.CancelAsync();

        (await opening).Ending.ShouldBe(Refusal(HubEndingKind.GivenUp));
        await SoonAsync(hub.Closed);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Open_HubThatFallsSilent_FailsAfterTwoMinutesOfTheClock(bool isLoggedIn)
    {
        await using ScriptedHub hub = new(
            AfterScript.Silence,
            isLoggedIn ? [ScriptedHub.Login, ScriptedHub.Header] : []
        );
        Task<HubConnectionOpening> opening = OpenAsync(hub);
        await SoonAsync(hub.IsAtItsEnd);

        _clock.Advance(TimeSpan.FromMinutes(2) - TimeSpan.FromTicks(1));
        opening.IsCompleted.ShouldBeFalse();
        _clock.Advance(TimeSpan.FromTicks(1));

        (await opening).Ending.ShouldBe(Refusal(HubEndingKind.ConnectionFailed));
        hub.IsClosed.ShouldBeTrue();
    }

    /// <summary>The library reads on after it has seen this, and then finds the end of the connection.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Open_GreetingThatSpruitCannotTakeAndThenTheEnd_IsABadAnswer(bool isAnotherVersion)
    {
        await using ScriptedHub hub = new(
            AfterScript.End,
            ScriptedHub.Login,
            isAnotherVersion ? [.. "AMQP\x00\x01\x01\x00"u8] : [.. ScriptedHub.Header, .. Greeting(often: 1_000)]
        );

        (await OpenAsync(hub)).Ending.ShouldBe(Refusal(HubEndingKind.BadAnswer));
        hub.IsClosed.ShouldBeTrue();
    }

    /// <summary>
    /// The frame is too large, and while the library gives up because of it, a write fails that was still going on. The library then keeps the
    /// later failure.
    /// </summary>
    [Fact]
    public async Task Open_BadAnswerAndThenAFailedWrite_IsABadAnswer()
    {
        // Two writes for the login. The two that follow wait.
        await using ScriptedHub hub = new(AfterScript.Silence, ScriptedHub.Login, ScriptedHub.Header, [0, 1, 0, 1])
        {
            Writes = 2,
        };

        (await OpenAsync(hub)).Ending.ShouldBe(Refusal(HubEndingKind.BadAnswer));
        hub.HasFailedAWrite.ShouldBeTrue();
    }

    /// <summary>The library reads without a pause for as long as frames are there. The caller gets the connection all the same.</summary>
    [Fact]
    public async Task Open_GreetingAndThenFramesWithoutEnd_IsOpen()
    {
        await using ScriptedHub hub = new(AfterScript.SignsOfLife, ScriptedHub.Login, ScriptedHub.Header, Greeting());

        HubConnection connection = Keep(await OpenAsync(hub));

        connection.Ended.IsCompleted.ShouldBeFalse();
    }

    /// <summary>What comes after it holds the library's thread for ever.</summary>
    [Fact]
    public async Task Open_RefusedAndThenFramesWithoutEnd_SaysWhatTheHubHasSaid()
    {
        await using ScriptedHub hub = new(
            AfterScript.SignsOfLife,
            ScriptedHub.Login,
            ScriptedHub.Header,
            Greeting(error: "amqp:not-found")
        );

        (await OpenAsync(hub)).Ending.ShouldBe(Refusal(HubEndingKind.NotFound, HubCondition.NotFound));
        hub.IsClosed.ShouldBeTrue();
    }

    [Fact]
    public async Task Open_RefusedAndThenGivenUp_SaysWhatTheHubHasSaid()
    {
        using CancellationTokenSource stop = new();
        await using ScriptedHub hub = new(
            AfterScript.Silence,
            ScriptedHub.Login,
            ScriptedHub.Header,
            Greeting(error: "amqp:not-found")
        );
        bool hasTheTokenClosedIt = false;
        hub.AtItsEnd = () =>
        {
            bool wasClosed = hub.IsClosed;
            stop.Cancel();
            hasTheTokenClosedIt = !wasClosed && hub.IsClosed;
        };

        (await OpenAsync(hub, stop.Token)).Ending.ShouldBe(Refusal(HubEndingKind.NotFound, HubCondition.NotFound));
        hasTheTokenClosedIt.ShouldBeTrue();
    }

    /// <summary>
    /// Whoever asked last is called first when a token fires. Here that call takes its time, and meanwhile the hub greets.
    /// </summary>
    [Fact]
    public async Task Open_GivenUpWhileTheCallFromTheTokenIsHeldUp_IsGivenUp()
    {
        await using FakeHub hub = await FakeHub.StartAsync(new FakeGreeting { StopsBefore = FakeStep.Open });
        using CancellationTokenSource stop = new();
        Task<HubConnectionOpening> opening = OpenAsync(hub, stop.Token);
        await SoonAsync(hub.Reached);
        using Blocked heldUp = new();
        await using CancellationTokenRegistration other = stop.Token.Register(heldUp.Wait);
        Task cancelling = OwnThread.RunAsync(stop.Cancel);
        await heldUp.Reached;

        try
        {
            await SoonAsync(hub.SendAsync(new Open { ContainerId = "fake" }));

            (await opening).Ending.ShouldBe(Refusal(HubEndingKind.GivenUp));
        }
        finally
        {
            heldUp.LetGo();
            await SoonAsync(cancelling);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Open_StreamThatCannotBeClosed_SaysWhyItEnded(bool isThereATimer)
    {
#pragma warning disable IDISP004 // It closes the hub.
        await using QuietEnd hub = new(
            new ScriptedHub(AfterScript.End, ScriptedHub.Login) { ClosingFails = new IOException("broken") }
        );
#pragma warning restore IDISP004
        _clock.FailsAt = isThereATimer ? 0 : 1;

        (await OpenAsync(hub.Hub)).Ending.ShouldBe(
            Refusal(isThereATimer ? HubEndingKind.ConnectionFailed : HubEndingKind.Other)
        );
        hub.Hub.IsClosed.ShouldBeTrue();
    }

    /// <summary>
    /// The timer for the silence closes the stream on its own thread, and so can a timer that cancels for the caller. If memory is lacking then,
    /// an exception there would end the whole program.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Open_NoMemoryToCloseOnATimer_SaysWhyItEnded(bool isGivenUp)
    {
#pragma warning disable IDISP004, CA2201 // It closes the hub, and the exception stands in for the runtime's.
        await using QuietEnd hub = new(
            new ScriptedHub(AfterScript.Silence, ScriptedHub.Login)
            {
                ClosingFails = new OutOfMemoryException("made up"),
            }
        );
#pragma warning restore IDISP004, CA2201
        using CancellationTokenSource stop = new();
        Task<HubConnectionOpening> opening = OpenAsync(hub.Hub, stop.Token);
        await SoonAsync(hub.Hub.IsAtItsEnd);

        if (isGivenUp)
        {
            Should.NotThrow(stop.Cancel);
        }
        else
        {
            Should.NotThrow(() => _clock.Advance(HubSilence.Limit));
        }

        (await opening).Ending.ShouldBe(Refusal(isGivenUp ? HubEndingKind.GivenUp : HubEndingKind.ConnectionFailed));
        hub.Hub.IsClosed.ShouldBeTrue();
    }

    /// <summary>
    /// The greeting has ended here, by a lack of memory. So the caller hears of that, the stream is closed, and the timer is let go of once.
    /// </summary>
    [Fact]
    public async Task Open_GreetingEndsWithALackOfMemory_ClosesOnceAndSaysSo()
    {
#pragma warning disable CA2201, MA0012 // It stands in for the runtime's.
        OutOfMemoryException lack = new("made up");
        await using ScriptedHub hub = new(AfterScript.Silence) { AtItsEnd = () => throw lack };
#pragma warning restore CA2201, MA0012
        int closes = 0;
        _clock.OnDispose = () => closes++;

        (await Should.ThrowAsync<OutOfMemoryException>(() => OpenAsync(hub))).ShouldBeSameAs(lack);

        hub.IsClosed.ShouldBeTrue();
        closes.ShouldBe(1);
    }

    /// <summary>The caller gives up, and then memory runs out as the connection reads. The first end counts (decision 0137, point 1).</summary>
    [Fact]
    public async Task Open_GivenUpAndThenALackOfMemory_IsGivenUp()
    {
        using CancellationTokenSource stop = new();
        await using ScriptedHub hub = new(AfterScript.Silence)
        {
            AtItsEnd = () =>
            {
                stop.Cancel();
#pragma warning disable CA2201, MA0012 // It stands in for the runtime's.
                throw new OutOfMemoryException("made up");
#pragma warning restore CA2201, MA0012
            },
        };

        (await OpenAsync(hub, stop.Token)).Ending.ShouldBe(Refusal(HubEndingKind.GivenUp));

        hub.IsClosed.ShouldBeTrue();
    }

    /// <summary>There is not even the memory for the connection's own timer. The caller hears that, and the stream is closed.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Open_NoMemoryForTheConnection_ClosesAndSaysSo(bool isInsideAnother)
    {
        await using ScriptedHub hub = new(AfterScript.Silence);
        LackingClock clock = new(_clock) { Lacks = true, IsInsideAnother = isInsideAnother };

        await Should.ThrowAsync<OutOfMemoryException>(() =>
            SoonAsync(HubConnection.OpenAsync(hub, HostName, Number, clock, Cancel))
        );

        hub.IsClosed.ShouldBeTrue();
    }

    /// <summary>The library reads without a pause, and never comes to look at a token.</summary>
    [Fact]
    public async Task Open_FramesWithoutEnd_EndsWhenTheCallerGivesUpAndCloses()
    {
        await using ScriptedHub hub = new(AfterScript.SignsOfLife, ScriptedHub.Login, ScriptedHub.Header);
        using CancellationTokenSource stop = new();
        Task<HubConnectionOpening> opening = OpenAsync(hub, stop.Token);
        await SoonAsync(hub.IsAtItsEnd);
        opening.IsCompleted.ShouldBeFalse();

        await stop.CancelAsync();

        (await opening).Ending.ShouldBe(Refusal(HubEndingKind.GivenUp));
        hub.IsClosed.ShouldBeTrue();
    }

    /// <summary>What it means that a hub ends a connection: with which condition, and what follows from it.</summary>
    public static TheoryData<string, string, string> Conditions =>
        new()
        {
            { "amqp:connection:forced", nameof(HubEndingKind.ConnectionFailed), nameof(HubCondition.ConnectionForced) },
            { "amqp:unauthorized-access", nameof(HubEndingKind.RightRefused), nameof(HubCondition.UnauthorizedAccess) },
            { "amqp:not-found", nameof(HubEndingKind.NotFound), nameof(HubCondition.NotFound) },
            { "com.microsoft:server-busy", nameof(HubEndingKind.Busy), nameof(HubCondition.ServerBusy) },
            { "amqp:link:stolen", nameof(HubEndingKind.Other), nameof(HubCondition.LinkStolen) },
            { "amqp:resource-limit-exceeded", nameof(HubEndingKind.Other), nameof(HubCondition.ResourceLimitExceeded) },
            { "amqp:link:detach-forced", nameof(HubEndingKind.Other), nameof(HubCondition.DetachForced) },
            { "amqp:internal-error", nameof(HubEndingKind.Other), nameof(HubCondition.InternalError) },
            { "com.microsoft:timeout", nameof(HubEndingKind.Other), nameof(HubCondition.Timeout) },
            { "com.microsoft:argument-error", nameof(HubEndingKind.Other), nameof(HubCondition.ArgumentError) },
            {
                "com.microsoft:georeplication:invalid-offset",
                nameof(HubEndingKind.Other),
                nameof(HubCondition.InvalidOffset)
            },
            { "com.microsoft:entity-updated", nameof(HubEndingKind.Other), nameof(HubCondition.EntityUpdated) },
            { "example:something", nameof(HubEndingKind.Other), nameof(HubCondition.Unknown) },
            // The library uses this one itself for bytes that it cannot read. From the hub, it is a word like any other.
            { "amqp:connection:framing-error", nameof(HubEndingKind.Other), nameof(HubCondition.Unknown) },
        };

    [Theory]
    [MemberData(nameof(Conditions))]
    public async Task Ended_HubEndsTheConnection_SaysWhatTheHubHasSaid(string condition, string kind, string expected)
    {
        await using FakeHub hub = await FakeHub.StartAsync();
        HubConnection connection = await OpenedAsync(hub);

        await hub.CloseAsync(condition);

        (await SoonAsync(connection.Ended)).ShouldBe(
            new HubConnectionEnd(Enum.Parse<HubEndingKind>(kind), Enum.Parse<HubCondition>(expected))
        );
    }

    [Theory]
    [MemberData(nameof(Conditions))]
    public async Task Open_HubThatRefusesInItsGreeting_SaysWhatTheHubHasSaid(
        string condition,
        string kind,
        string expected
    )
    {
        await using FakeHub hub = await FakeHub.StartAsync(new FakeGreeting { OpenError = condition });

        (await OpenAsync(hub)).Ending.ShouldBe(
            Refusal(Enum.Parse<HubEndingKind>(kind), Enum.Parse<HubCondition>(expected))
        );
        await SoonAsync(hub.Closed);
    }

    [Fact]
    public async Task Ended_HubEndsTheConnectionWithoutAReason_SaysThat()
    {
        await using FakeHub hub = await FakeHub.StartAsync();
        HubConnection connection = await OpenedAsync(hub);

        await hub.CloseAsync(null);

        (await SoonAsync(connection.Ended)).ShouldBe(new HubConnectionEnd(HubEndingKind.ClosedWithoutError));
    }

    /// <summary>The answer to the hub's close can't be written. The library then keeps that failure and forgets what the hub has said.</summary>
    [Fact]
    public async Task Ended_AnswerToTheHubsCloseFails_StillSaysWhatTheHubHasSaid()
    {
        await using FakeHub hub = await FakeHub.StartAsync();
        await using ToldClient client = new(hub.Client);
        HubConnectionOpening opening = await SoonAsync(
            HubConnection.OpenAsync(client, HostName, Number, _clock, Cancel)
        );
        HubConnection connection = Keep(opening);
        client.CannotWrite = true;

        await hub.CloseAsync("amqp:unauthorized-access");
        await SoonAsync(client.HasFailedToWrite);

        (await SoonAsync(connection.Ended)).ShouldBe(
            new HubConnectionEnd(HubEndingKind.RightRefused, HubCondition.UnauthorizedAccess)
        );
    }

    /// <summary>
    /// A frame for a session that nobody has opened. The library takes leave of the hub before it says so, and the hub answers that. This is
    /// not the hub's own end.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Ended_FrameThatHasNoPlace_IsABadAnswerWhateverTheHubAnswers(bool answers)
    {
        await using FakeHub hub = await FakeHub.StartAsync();
        hub.AnswersClose = answers;
        HubConnection connection = await OpenedAsync(hub);

        await hub.SendAsync(
            new Flow
            {
                IncomingWindow = 1,
                NextOutgoingId = 1,
                OutgoingWindow = 1,
            }
        );

        (await SoonAsync(connection.Ended)).ShouldBe(new HubConnectionEnd(HubEndingKind.BadAnswer));
        // The library has heard of it too, and takes leave.
        (await SoonAsync(hub.NextAsync(Cancel))).ShouldBeOfType<Close>().Error.ShouldNotBeNull();
    }

    [Fact]
    public async Task Open_GivenUpBefore_Closes()
    {
        await using FakeHub hub = await FakeHub.StartAsync();

        (await OpenAsync(hub, new CancellationToken(canceled: true))).Ending.ShouldBe(Refusal(HubEndingKind.GivenUp));
        await SoonAsync(hub.Closed);
    }

    [Fact]
    public async Task Open_ClockThatGivesNoTimer_IsAnotherReasonAndCloses()
    {
        await using FakeHub hub = await FakeHub.StartAsync();
        _clock.FailsAt = 1;

        (await OpenAsync(hub)).Ending.ShouldBe(Refusal(HubEndingKind.Other));
        await SoonAsync(hub.Closed);
    }

    /// <summary>The library calls this "forced", as if the hub had said so.</summary>
    [Fact]
    public async Task Ended_HubHangsUp_HasFailedAndTheHubHasSaidNothing()
    {
        await using FakeHub hub = await FakeHub.StartAsync();
        HubConnection connection = await OpenedAsync(hub);

        hub.HangUp();

        (await SoonAsync(connection.Ended)).ShouldBe(new HubConnectionEnd(HubEndingKind.ConnectionFailed));
    }

    /// <summary>The first four bytes of a frame are its length. One more than Spruit has said it takes is refused.</summary>
    [Fact]
    public async Task Ended_FrameLargerThanSpruitAllows_IsABadAnswerAndCloses()
    {
        await using FakeHub hub = await FakeHub.StartAsync();
        HubConnection connection = await OpenedAsync(hub);

        await hub.SendAsync([0, 1, 0, 1]);

        (await SoonAsync(connection.Ended)).ShouldBe(new HubConnectionEnd(HubEndingKind.BadAnswer));
        await SoonAsync(hub.Closed);
    }

    [Fact]
    public async Task Ended_SilentForTwoMinutes_HasFailedAndCloses()
    {
        await using FakeHub hub = await FakeHub.StartAsync();
        HubConnection connection = await OpenedAsync(hub);

        _clock.Advance(TimeSpan.FromMinutes(2) - TimeSpan.FromTicks(1));
        connection.Ended.IsCompleted.ShouldBeFalse();
        _clock.Advance(TimeSpan.FromTicks(1));

        (await SoonAsync(connection.Ended)).ShouldBe(new HubConnectionEnd(HubEndingKind.ConnectionFailed));
        await SoonAsync(hub.Closed);
    }

    /// <summary>
    /// The library would end a silent connection by its own timer and the machine's clock, after twice the time that the hub was told. Here
    /// that is a fifth of a second. The library's own sign of life comes after more than four, and the connection is still there.
    /// </summary>
    [Fact]
    public async Task Ended_TimerOfTheLibrary_DoesNotEndAConnectionButKeepsSendingSignsOfLife()
    {
        await using FakeHub hub = await FakeHub.StartAsync(new FakeGreeting { IdleTimeOut = 5_000 });
        HubConnection connection = await OpenedAsync(hub, signOfLife: TimeSpan.FromMilliseconds(100));
        hub.Greeting.ShouldNotBeNull().IdleTimeOut.ShouldBe(100u);

        (await SoonAsync(hub.NextAsync(Cancel))).ShouldBeNull();

        connection.Ended.IsCompleted.ShouldBeFalse();
    }

    [Fact]
    public async Task Dispose_HubThatAnswers_HasBeenToldAndCloses()
    {
        await using FakeHub hub = await FakeHub.StartAsync();
        HubConnection connection = await OpenedAsync(hub);

        await SoonAsync(connection.DisposeAsync().AsTask());

        (await SoonAsync(hub.NextAsync(Cancel))).ShouldBeOfType<Close>().Error.ShouldBeNull();
        await SoonAsync(hub.Closed);
        connection.Ended.IsCompleted.ShouldBeTrue();
        // After these seconds nothing waits for the hub's answer any more, so only the watch for silence could be left.
        _clock.Advance(HubConnection.CloseLimit);
        _clock.Waiting.ShouldBe(0);
    }

    [Fact]
    public async Task Dispose_HubThatDoesNotAnswer_ClosesAfterFiveSecondsOfTheClock()
    {
        await using FakeHub hub = await FakeHub.StartAsync();
        hub.AnswersClose = false;
        HubConnection connection = await OpenedAsync(hub);
        Task closing = connection.DisposeAsync().AsTask();
        (await SoonAsync(hub.NextAsync(Cancel))).ShouldBeOfType<Close>();

        _clock.Advance(TimeSpan.FromSeconds(5) - TimeSpan.FromTicks(1));
        closing.IsCompleted.ShouldBeFalse();
        _clock.Advance(TimeSpan.FromTicks(1));

        await SoonAsync(closing);
        await SoonAsync(hub.Closed);
    }

    /// <summary>Letting go of the timer comes first. If that fails, the rest is done all the same, and the failure comes out.</summary>
    [Fact]
    public async Task Dispose_TimerCannotBeLetGoOf_ClosesAllTheSame()
    {
        await using FakeHub hub = await FakeHub.StartAsync();
        hub.AnswersClose = false;
        HubConnection connection = await OpenedAsync(hub);
        // Without a timer for it, nobody waits for the hub's answer. So the only timer to let go of is the one that watches for silence.
        _clock.FailsAt = _clock.Made + 1;
        _clock.OnDispose = static () => throw new InvalidOperationException("made up");

        Task closing = connection.DisposeAsync().AsTask();

        (await Should.ThrowAsync<InvalidOperationException>(() => SoonAsync(closing))).Message.ShouldBe("made up");
        await SoonAsync(hub.Closed);
        connection.Ended.IsCompleted.ShouldBeTrue();
        _clock.OnDispose = null;
    }

    /// <summary>
    /// The connection breaks while the hub's answer is awaited, and the library is not told of that. It closes at once all the same: the clock stands still here.
    /// </summary>
    [Fact]
    public async Task Dispose_ConnectionBreaksUnnoticedByTheLibrary_ClosesAtOnce()
    {
        await using FakeHub hub = await FakeHub.StartAsync();
        hub.AnswersClose = false;
        BreakingClient client = new(hub.Client);
        HubConnectionOpening opening = await SoonAsync(
            HubConnection.OpenAsync(client, HostName, Number, _clock, Cancel)
        );
        Task closing = opening.Connection.ShouldNotBeNull().DisposeAsync().AsTask();
        (await SoonAsync(hub.NextAsync(Cancel))).ShouldBeOfType<Close>();
        closing.IsCompleted.ShouldBeFalse();

        client.BreakTheRead();

        await SoonAsync(closing);
        await SoonAsync(hub.Closed);
    }

    /// <summary>
    /// The library itself has failed for lack of memory, and the hub says nothing any more. The end says that memory was lacking, and keeps nothing of an exception
    /// around that.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Ended_LibraryLacksMemoryAndTheHubIsSilent_SaysThatMemoryWasLacking(bool isInsideAnother)
    {
        const string Secret = "a word that must go no further";
        await using FakeHub hub = await FakeHub.StartAsync();
        hub.AnswersClose = false;
        HubConnection connection = await OpenedAsync(hub);
#pragma warning disable CA2201, MA0012 // It stands in for the runtime's.
        OutOfMemoryException lack = new("made up");
#pragma warning restore CA2201, MA0012

        connection.NewSession().Connection.SafeClose(isInsideAnother ? new IOException(Secret, lack) : lack);
        Task closing = connection.DisposeAsync().AsTask();
        _clock.Advance(HubConnection.CloseLimit);
        await SoonAsync(closing);

        HubConnectionEnd end = await SoonAsync(connection.Ended);
        end.Kind.ShouldBe(HubEndingKind.ConnectionLacksMemory);
        OutOfMemoryException kept = end.Lack.ShouldNotBeNull();
        ReferenceEquals(kept, lack).ShouldBe(!isInsideAnother);
        kept.ToString().Contains(Secret, StringComparison.Ordinal).ShouldBeFalse();
    }

    /// <summary>The library ends the connection by itself, for each of these reasons, while the hub still answers its goodbye. The reason is the library's, and not that goodbye.</summary>
    [Theory]
    [InlineData(typeof(OutOfMemoryException), nameof(HubEndingKind.ConnectionLacksMemory))]
    [InlineData(typeof(IOException), nameof(HubEndingKind.ConnectionFailed))]
    [InlineData(typeof(InvalidOperationException), nameof(HubEndingKind.BadAnswer))]
    public async Task Ended_LibraryEndsItAndTheHubAnswers_SaysWhyTheLibraryDid(Type reason, string expected)
    {
        await using FakeHub hub = await FakeHub.StartAsync();
        hub.AnswersClose = false;
        await using HubConnection connection = await OpenedAsync(hub);

        connection.NewSession().Connection.SafeClose((Exception)Activator.CreateInstance(reason)!); // Each has a constructor without parameters.

        Performative? said = await SoonAsync(hub.NextAsync(Cancel));
        if (said is End)
        {
            // It ends its session first.
            said = await SoonAsync(hub.NextAsync(Cancel));
        }
        said.ShouldBeOfType<Close>();
        // The hub has not answered yet, and the reason is there.
        (connection.HowItEnded?.Kind).ShouldBe(Enum.Parse<HubEndingKind>(expected));
        connection.Ended.IsCompleted.ShouldBeTrue();
        await hub.CloseAsync(null);
        await SoonAsync(hub.Closed);
        (await SoonAsync(connection.Ended)).Kind.ShouldBe(Enum.Parse<HubEndingKind>(expected));
    }

    /// <summary>The hub has ended the connection, and then it is closed with another reason. That changes nothing.</summary>
    [Fact]
    public async Task Ended_HubEndsItBeforeTheLibrary_SaysWhatTheHubHasSaid()
    {
        await using FakeHub hub = await FakeHub.StartAsync();
        await using HubConnection connection = await OpenedAsync(hub);
        AmqpSession session = connection.NewSession();
        await hub.CloseAsync("amqp:connection:forced");
        HubConnectionEnd first = await SoonAsync(connection.Ended);

        session.Connection.SafeClose(new IOException("made up"));

        first.Condition.ShouldBe(HubCondition.ConnectionForced);
        (await SoonAsync(connection.Ended)).ShouldBe(first);
    }

    /// <summary>The hub is told that the connection isn't needed any more. The library has no reason of its own then, so its goodbye doesn't look like a failure.</summary>
    [Fact]
    public async Task Ended_GoodbyeOfOurOwn_IsNoFailure()
    {
        await using FakeHub hub = await FakeHub.StartAsync();
        HubConnection connection = await OpenedAsync(hub);

        await SoonAsync(connection.DisposeAsync().AsTask());

        (await SoonAsync(connection.Ended)).ShouldBe(new HubConnectionEnd(HubEndingKind.ClosedWithoutError));
    }

    /// <summary>Memory is lacking as the wait for the hub's answer is set up. The stream closes all the same, its timer goes once, and the caller hears of it.</summary>
    [Fact]
    public async Task Dispose_WaitLacksMemory_ClosesOnceAndSaysSo()
    {
        await using FakeHub hub = await FakeHub.StartAsync();
        hub.AnswersClose = false;
        LackingClock clock = new(_clock);
        HubConnectionOpening opening = await SoonAsync(
            HubConnection.OpenAsync(hub.Client, HostName, Number, clock, Cancel)
        );
        HubConnection connection = opening.Connection.ShouldNotBeNull();
        int closes = 0;
        _clock.OnDispose = () => closes++;
        clock.Lacks = true;

        await Should.ThrowAsync<OutOfMemoryException>(() => SoonAsync(connection.DisposeAsync().AsTask()));

        await SoonAsync(hub.Closed);
        closes.ShouldBe(1);
    }

    /// <summary>The library's own end of the connection comes next, and calls whoever listens for it. If that fails, the stream closes all the same.</summary>
    [Fact]
    public async Task Dispose_LibraryCannotEndIt_ClosesAllTheSame()
    {
        await using FakeHub hub = await FakeHub.StartAsync();
        hub.AnswersClose = false;
        HubConnection connection = await OpenedAsync(hub);
        // It listens where the library tells of a session's end, and the library ends the sessions first.
        AmqpSession session = connection.NewSession();
        int calls = 0;
        session.Closed += (_, _) =>
        {
            calls++;
            throw new InvalidOperationException("made up");
        };
        _clock.FailsAt = _clock.Made + 1;

        Task closing = connection.DisposeAsync().AsTask();

        (await Should.ThrowAsync<InvalidOperationException>(() => SoonAsync(closing))).Message.ShouldBe("made up");
        await SoonAsync(hub.Closed);
        calls.ShouldBe(1);
    }
}

/// <summary>A clock that has no memory for another timer from some point on.</summary>
internal sealed class LackingClock(TimeProvider clock) : TimeProvider
{
    public bool Lacks { get; set; }

    /// <summary>Whether another exception holds the lack of memory.</summary>
    public bool IsInsideAnother { get; init; }

    public override long TimestampFrequency => clock.TimestampFrequency;

    public override long GetTimestamp() => clock.GetTimestamp();

    public override DateTimeOffset GetUtcNow() => clock.GetUtcNow();

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) =>
#pragma warning disable CA2201, MA0012 // It stands in for the runtime's.
        !Lacks ? clock.CreateTimer(callback, state, dueTime, period)
        : IsInsideAnother ? throw new InvalidOperationException("made up", new OutOfMemoryException())
        : throw new OutOfMemoryException("made up");
#pragma warning restore CA2201, MA0012
}

/// <summary>Closes a hub that throws when it is closed.</summary>
internal sealed class QuietEnd(ScriptedHub hub) : IAsyncDisposable
{
    public ScriptedHub Hub => hub;

    public ValueTask DisposeAsync()
    {
        // Not by the product's own way to close, which is what the test is about.
        _ = Record.Exception(hub.Dispose);
        return ValueTask.CompletedTask;
    }
}

/// <summary>The client's end of a connection on which a test can let the writes fail.</summary>
internal sealed class ToldClient(Stream inner) : DelegatingStream(inner)
{
    private readonly TaskCompletionSource _hasFailed = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public bool CannotWrite { get; set; }

    /// <summary>What a write fails with then.</summary>
    public Exception Failure { get; init; } = new IOException("broken");

    /// <summary>Ends when a write has failed because of that.</summary>
    public Task HasFailedToWrite => _hasFailed.Task;

    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (!CannotWrite)
        {
            return base.WriteAsync(buffer, cancellationToken);
        }
        _hasFailed.TrySetResult();
        return ValueTask.FromException(Failure);
    }
}

/// <summary>When a connection counts as silent.</summary>
public sealed class HubSilenceTests
{
    private readonly SetClock _clock = new();
    private int _silent;

    [Fact]
    public void Heard_InTime_BeginsTheTwoMinutesAnew()
    {
        using HubSilence silence = new(_clock, () => _silent++);

        _clock.Advance(TimeSpan.FromSeconds(119));
        silence.Heard().ShouldBeTrue();
        _clock.Advance(TimeSpan.FromSeconds(119));
        _silent.ShouldBe(0);
        _clock.Advance(TimeSpan.FromSeconds(1));

        _silent.ShouldBe(1);
    }

    /// <summary>The timer is late, and bytes come after the time was up. They don't undo the silence.</summary>
    [Fact]
    public void Heard_AfterTheTimeAndBeforeALateTimer_IsTooLateAndSaidOnce()
    {
        using RequestClock clock = new();
        using HubSilence silence = new(clock, () => _silent++);
        clock.Now = TimeSpan.FromSeconds(120);

        silence.Heard().ShouldBeFalse();

        _silent.ShouldBe(1);
        clock.Fire();
        silence.Heard().ShouldBeFalse();
        _silent.ShouldBe(1);
    }

    /// <summary>Whoever reads is held up between the look at the clock and what follows. The bytes count from when they came.</summary>
    [Fact]
    public void Heard_HeldUpAfterTheLookAtTheClock_CountsFromWhenTheBytesCame()
    {
        using RequestClock clock = new();
        using HubSilence silence = new(clock, () => _silent++);
        clock.Now = TimeSpan.FromSeconds(119);
        clock.AfterNextLook = () => clock.Now = TimeSpan.FromSeconds(130);

        silence.Heard().ShouldBeTrue();

        clock.Now = TimeSpan.FromSeconds(238);
        clock.Fire().ShouldBeFalse();
        clock.Now = TimeSpan.FromSeconds(239);
        clock.Fire();
        _silent.ShouldBe(1);
    }

    /// <summary>Bytes come in time while the timer, which is due, has looked at the old ones. It looks again.</summary>
    [Fact]
    public void Look_BytesThatComeMeanwhile_AreNotOverlooked()
    {
        using RequestClock clock = new();
        using HubSilence silence = new(clock, () => _silent++);
        bool wasInTime = false;
        // The timer looks at the clock when the time is up. Just then, bytes come that were read before.
        clock.Now = TimeSpan.FromSeconds(120);
        clock.AfterNextLook = () =>
        {
            clock.Now = TimeSpan.FromSeconds(119);
            wasInTime = silence.Heard();
            clock.Now = TimeSpan.FromSeconds(120);
        };

        clock.Fire().ShouldBeFalse();

        wasInTime.ShouldBeTrue();
        _silent.ShouldBe(0);
    }

    /// <summary>The timer says it just after whoever reads has looked at the clock. The bytes are too late all the same.</summary>
    [Fact]
    public void Heard_TimerThatSaysItMeanwhile_IsTooLateAndSaidOnce()
    {
        using RequestClock clock = new();
        using HubSilence silence = new(clock, () => _silent++);
        clock.Now = TimeSpan.FromSeconds(120);
        clock.AfterNextLook = () => clock.Fire();

        silence.Heard().ShouldBeFalse();

        _silent.ShouldBe(1);
    }

    [Fact]
    public void Heard_JustBeforeTheTime_IsInTime()
    {
        using RequestClock clock = new();
        using HubSilence silence = new(clock, () => _silent++);
        clock.Now = TimeSpan.FromSeconds(120) - TimeSpan.FromTicks(1);

        silence.Heard();
        clock.Now += TimeSpan.FromSeconds(1);

        clock.Fire().ShouldBeFalse();
        _silent.ShouldBe(0);
    }

    [Fact]
    public void Silent_ForLong_IsSaidOnce()
    {
        using HubSilence silence = new(_clock, () => _silent++);

        for (int minute = 0; minute < 10; minute++)
        {
            _clock.Advance(TimeSpan.FromMinutes(1));
        }

        _silent.ShouldBe(1, _clock.GetUtcNow().ToString(CultureInfo.InvariantCulture));
    }

    [Fact]
    public void Dispose_WhileItWatches_SaysNothingAnyMore()
    {
        HubSilence silence = new(_clock, () => _silent++);

        silence.Dispose();
        _clock.Advance(TimeSpan.FromMinutes(3));

        (_silent, _clock.Waiting).ShouldBe((0, 0));
        silence.Heard().ShouldBeFalse();
        _silent.ShouldBe(0);
    }
}
