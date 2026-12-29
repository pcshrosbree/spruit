using Azure.Core;
using Microsoft.Azure.Amqp.Framing;
using Shouldly;
using Spruit.EventHubs.Live;
using Spruit.EventHubs.Tests.Reading;
using Xunit;

#pragma warning disable IDISP001, IDISP003 // The class closes what it has opened.
#pragma warning disable VSTHRD003 // The tests start something, do something else meanwhile, and wait for it only then.

namespace Spruit.EventHubs.Tests.Live;

/// <summary>Handing a token over, and what is said if the hub does not take it. The clock stands still.</summary>
public sealed class HubTokenLinkTests : IAsyncDisposable
{
    private const string HostName = "example.servicebus.windows.net";
    private const string Hub = "orders";
    private const long Number = 7;

    /// <summary>It stands for a token, and must not be in anything that comes back.</summary>
    private const string Secret = "a-word-that-stands-for-a-token";

    /// <summary>Of real time. What does not end fails the test, and does not hold it up for ever.</summary>
    private static readonly TimeSpan s_longEnough = TimeSpan.FromMinutes(2);

    private static readonly AccessToken s_token = new(Secret, DateTimeOffset.UnixEpoch.AddHours(1));

    private readonly SetClock _clock = new();
    private readonly FakeTokenDesk _desk = new();
    private FakeHub? _hub;
    private HubConnection? _connection;

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    public async ValueTask DisposeAsync()
    {
        if (_connection is not null)
        {
            Task closing = _connection.DisposeAsync().AsTask();
            _clock.Advance(HubConnection.CloseLimit);
            await closing.WaitAsync(s_longEnough);
        }
        if (_hub is not null)
        {
            await _hub.DisposeAsync();
        }
    }

    private static Task<T> SoonAsync<T>(Task<T> task) => task.WaitAsync(s_longEnough, Cancel);

    private async Task<HubTokenLink> OpenedAsync(bool canBeClosed = true, Func<Stream, Stream>? on = null)
    {
        _hub = await FakeHub.StartAsync(desk: _desk);
        HubConnectionOpening opening = await SoonAsync(
            HubConnection.OpenAsync(
                on is not null ? on(_hub.Client)
                    : canBeClosed ? _hub.Client
                    : new DeafClient(_hub.Client),
                HostName,
                Number,
                _clock,
                Cancel
            )
        );
        _connection = opening.Connection.ShouldNotBeNull();
        return new HubTokenLink(_connection, HostName);
    }

    private static Task<HubEnding?> HandOverAsync(
        HubTokenLink link,
        CancellationToken? stop = null,
        AccessToken? token = null
    ) => SoonAsync(link.HandOverAsync(token ?? s_token, Hub, stop ?? Cancel));

    private static HubEnding Refusal(HubEndingKind kind, HubCondition condition = HubCondition.None) =>
        new(kind, HubStep.SignIn, condition, Number);

    [Fact]
    public async Task HandOver_HubThatTakesIt_HasGotTheTokenAndWhatItIsFor()
    {
        HubTokenLink link = await OpenedAsync();

        (await HandOverAsync(link)).ShouldBeNull();

        HandedOver came = await SoonAsync(_desk.NextAsync(Cancel));
        string.Equals(came.Token, Secret, StringComparison.Ordinal).ShouldBeTrue();
        came.Operation.ShouldBe("put-token");
        came.Type.ShouldBe("jwt");
        came.Name.ShouldBe("amqp://example.servicebus.windows.net/orders");
        came.ExpiresOn.ShouldBe(s_token.ExpiresOn.UtcDateTime);
    }

    [Theory]
    [InlineData(200, null)]
    [InlineData(202, null)]
    [InlineData(401, nameof(HubEndingKind.TokenRefused))]
    [InlineData(404, nameof(HubEndingKind.NotFound))]
    [InlineData(201, nameof(HubEndingKind.Other))]
    [InlineData(403, nameof(HubEndingKind.Other))]
    [InlineData(500, nameof(HubEndingKind.Other))]
    public async Task HandOver_HubThatAnswers_SaysWhatTheNumberMeans(int status, string? kind)
    {
        _desk.Status = status;
        HubTokenLink link = await OpenedAsync();

        HubEnding? ending = await HandOverAsync(link);

        ending.ShouldBe(kind is null ? null : Refusal(Enum.Parse<HubEndingKind>(kind)));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("202")]
    [InlineData(202L)]
    public async Task HandOver_AnswerWithoutAProperNumber_IsABadAnswer(object? status)
    {
        _desk.Status = null;
        HubTokenLink link = await OpenedAsync();
        Task<HubEnding?> asking = HandOverAsync(link);
        HandedOver came = await SoonAsync(_desk.NextAsync(Cancel));

        await _desk.AnswerAsync(came.Request, status);

        (await asking).ShouldBe(Refusal(HubEndingKind.BadAnswer));
    }

    [Fact]
    public async Task HandOver_AnswerToAnotherRequest_IsNotTakenForIts()
    {
        _desk.Status = null;
        HubTokenLink link = await OpenedAsync();
        Task<HubEnding?> asking = HandOverAsync(link);
        HandedOver came = await SoonAsync(_desk.NextAsync(Cancel));

        await _desk.AnswerAsync("another", 202);
        await _desk.AnswerAsync(came.Request, 401);

        (await asking).ShouldBe(Refusal(HubEndingKind.TokenRefused));
    }

    /// <summary>The answers come in the other order.</summary>
    [Fact]
    public async Task HandOver_TwoAtTheSameTime_EachHearsItsOwnAnswerOnTheSameLinks()
    {
        _desk.Status = null;
        HubTokenLink link = await OpenedAsync();
        Task<HubEnding?> first = HandOverAsync(link);
        HandedOver one = await SoonAsync(_desk.NextAsync(Cancel));
        Task<HubEnding?> second = HandOverAsync(link);
        HandedOver two = await SoonAsync(_desk.NextAsync(Cancel));

        await _desk.AnswerAsync(two.Request, 401);
        (await second).ShouldBe(Refusal(HubEndingKind.TokenRefused));
        first.IsCompleted.ShouldBeFalse();
        await _desk.AnswerAsync(one.Request, 202);

        (await first).ShouldBeNull();
        (one.Links, two.Links).ShouldBe((1, 1));
    }

    [Theory]
    [InlineData(65_536, null)]
    [InlineData(65_537, nameof(HubEndingKind.BadAnswer))]
    public async Task HandOver_LongAnswer_IsTakenUpToTheLimit(int length, string? kind)
    {
        _desk.Status = null;
        HubTokenLink link = await OpenedAsync();
        Task<HubEnding?> asking = HandOverAsync(link);
        HandedOver came = await SoonAsync(_desk.NextAsync(Cancel));

        await _desk.AnswerAsync(came.Request, 202, length);

        (await asking).ShouldBe(kind is null ? null : Refusal(Enum.Parse<HubEndingKind>(kind)));
    }

    [Theory]
    [InlineData(
        "amqp:unauthorized-access",
        nameof(HubEndingKind.RightRefused),
        nameof(HubCondition.UnauthorizedAccess)
    )]
    [InlineData("com.microsoft:server-busy", nameof(HubEndingKind.Busy), nameof(HubCondition.ServerBusy))]
    public async Task HandOver_HubThatRefusesTheLinks_SaysWhatTheHubHasSaid(
        string condition,
        string kind,
        string expected
    )
    {
        _desk.RefusesLinksWith = condition;
        HubTokenLink link = await OpenedAsync();

        (await HandOverAsync(link)).ShouldBe(
            Refusal(Enum.Parse<HubEndingKind>(kind), Enum.Parse<HubCondition>(expected))
        );
        _connection!.Ended.IsCompleted.ShouldBeFalse(); // It was opened above.
    }

    [Theory]
    [InlineData("amqp:internal-error", nameof(HubEndingKind.Other), nameof(HubCondition.InternalError))]
    [InlineData(null, nameof(HubEndingKind.ClosedWithoutError), nameof(HubCondition.None))]
    public async Task HandOver_HubThatEndsTheLinkInTheMiddle_SaysWhatTheHubHasSaidAndTheNextOpensNewOnes(
        string? condition,
        string kind,
        string expected
    )
    {
        _desk.Status = null;
        HubTokenLink link = await OpenedAsync();
        Task<HubEnding?> asking = HandOverAsync(link);
        await SoonAsync(_desk.NextAsync(Cancel));

        await _desk.DetachAsync(condition);

        (await asking).ShouldBe(Refusal(Enum.Parse<HubEndingKind>(kind), Enum.Parse<HubCondition>(expected)));
        _desk.Status = 202;
        (await HandOverAsync(link)).ShouldBeNull();
        (await SoonAsync(_desk.NextAsync(Cancel))).Links.ShouldBe(2);
    }

    [Fact]
    public async Task HandOver_HubThatRefusesTheSession_SaysWhatTheHubHasSaid()
    {
        _desk.RefusesSessionWith = "com.microsoft:server-busy";
        HubTokenLink link = await OpenedAsync();

        (await HandOverAsync(link)).ShouldBe(Refusal(HubEndingKind.Busy, HubCondition.ServerBusy));
    }

    /// <summary>The link for answers is still there, but no answer comes on it. The hub hears that it is not needed any more.</summary>
    [Fact]
    public async Task HandOver_HubThatEndsTheSendingLinkInTheMiddle_IsOverAndEndsTheRest()
    {
        _desk.Status = null;
        HubTokenLink link = await OpenedAsync();
        Task<HubEnding?> asking = HandOverAsync(link);
        await SoonAsync(_desk.NextAsync(Cancel));

        await _desk.EndAsync(Ended.LinkThere);

        (await asking).ShouldBe(Refusal(HubEndingKind.ClosedWithoutError));
        await _desk.HasLeftTheSession.WaitAsync(s_longEnough, Cancel);
    }

    /// <summary>The hub may send 50 answers at first. A connection that lives for days gets more tokens than that.</summary>
    [Fact]
    public async Task HandOver_MoreOftenThanTheHubMayAnswerAtFirst_GoesOnOnTheSameLinks()
    {
        HubTokenLink link = await OpenedAsync();

        for (int i = 0; i < 60; i++)
        {
            (await HandOverAsync(link)).ShouldBeNull();
            (await SoonAsync(_desk.NextAsync(Cancel))).Links.ShouldBe(1);
        }
    }

    /// <summary>The client ends the link because of the long answer, and the hub does not confirm it. The next one does not leave the first behind.</summary>
    [Fact]
    public async Task HandOver_EndThatTheHubDoesNotConfirm_IsHeardOnceTheNextOneComes()
    {
        _desk.Status = null;
        _desk.ConfirmsAnEnd = false;
        HubTokenLink link = await OpenedAsync();
        Task<HubEnding?> asking = HandOverAsync(link);
        HandedOver came = await SoonAsync(_desk.NextAsync(Cancel));
        await _desk.AnswerAsync(came.Request, 202, 65_537);
        await _desk.HasEndedALink.WaitAsync(s_longEnough, Cancel);
        _desk.Status = 202;

        (await HandOverAsync(link)).ShouldBeNull();

        (await asking).ShouldBe(Refusal(HubEndingKind.BadAnswer));
        (await SoonAsync(_desk.NextAsync(Cancel))).Links.ShouldBe(2);
    }

    /// <summary>
    /// Whoever asked last is called first when a token fires. Here that call takes its time, and meanwhile the links open.
    /// </summary>
    [Fact]
    public async Task HandOver_GivenUpWhileTheCallFromTheTokenIsHeldUp_SendsNothing()
    {
        TaskCompletionSource opens = new();
        _desk.OpensAfter = opens.Task;
        HubTokenLink link = await OpenedAsync();
        using CancellationTokenSource stop = new();
        Task<HubEnding?> given = HandOverAsync(link, stop.Token, new AccessToken("given up", s_token.ExpiresOn));
        using Blocked heldUp = new();
        await using CancellationTokenRegistration other = stop.Token.Register(heldUp.Wait);
        Task cancelling = OwnThread.RunAsync(stop.Cancel);
        await heldUp.Reached;

        opens.SetResult();

        try
        {
            (await HandOverAsync(link, token: new AccessToken("other", s_token.ExpiresOn))).ShouldBeNull();
            (await HandOverAsync(link, token: new AccessToken("last", s_token.ExpiresOn))).ShouldBeNull();
        }
        finally
        {
            heldUp.LetGo();
            await cancelling.WaitAsync(s_longEnough, Cancel);
        }
        (await given).ShouldBe(Refusal(HubEndingKind.GivenUp));
        (await SoonAsync(_desk.NextAsync(Cancel))).Token.ShouldBe("other");
        (await SoonAsync(_desk.NextAsync(Cancel))).Token.ShouldBe("last");
    }

    /// <summary>Hands a token over that the hub does not answer, and gives up once it has arrived.</summary>
    private async Task<HandedOver> GiveUpAsync(HubTokenLink link)
    {
        using CancellationTokenSource stop = new();
        Task<HubEnding?> asking = HandOverAsync(link, stop.Token);
        HandedOver came = await SoonAsync(_desk.NextAsync(Cancel));
        await stop.CancelAsync();
        (await asking).ShouldBe(Refusal(HubEndingKind.GivenUp));
        return came;
    }

    [Theory]
    [InlineData(9, 1)]
    [InlineData(10, 2)]
    public async Task HandOver_AfterSomeWithoutAnAnswer_KeepsTheLinksUpToALimit(int unanswered, int links)
    {
        _desk.Status = null;
        HubTokenLink link = await OpenedAsync();
        for (int i = 0; i < unanswered; i++)
        {
            (await GiveUpAsync(link)).Links.ShouldBe(1);
        }
        _desk.Status = 202;

        (await HandOverAsync(link)).ShouldBeNull();

        (await SoonAsync(_desk.NextAsync(Cancel))).Links.ShouldBe(links);
    }

    /// <summary>
    /// The hub lets the client send one token, and no other. This one is answered, so the links are open, and each further token waits in the
    /// library as soon as the call returns.
    /// </summary>
    private async Task<HubTokenLink> OpenedForOneTokenAsync(int waiting)
    {
        _desk.Allowed = 1;
        HubTokenLink link = await OpenedAsync();
        (await HandOverAsync(link, token: new AccessToken("first", s_token.ExpiresOn))).ShouldBeNull();
        (await SoonAsync(_desk.NextAsync(Cancel))).Token.ShouldBe("first");
        for (int i = 0; i < waiting; i++)
        {
            using CancellationTokenSource stop = new();
            Task<HubEnding?> asking = HandOverAsync(link, stop.Token, new AccessToken($"old {i}", s_token.ExpiresOn));
            await stop.CancelAsync();
            (await asking).ShouldBe(Refusal(HubEndingKind.GivenUp));
        }
        return link;
    }

    /// <summary>
    /// It shows that the library holds them, so that the next test shows something. The newest comes last, so the hub gets no older one
    /// after it.
    /// </summary>
    [Fact]
    public async Task HandOver_HubThatLetsTheClientSendLate_GetsTheTokensThatWaitedInTheirOrder()
    {
        await OpenedForOneTokenAsync(waiting: 9);

        await _desk.AllowMoreAsync();

        for (int i = 0; i < 9; i++)
        {
            (await SoonAsync(_desk.NextAsync(Cancel))).Token.ShouldBe($"old {i}");
        }
    }

    /// <summary>At the limit, the links end, and what waited on them is never sent. The hub has not confirmed the end when it lets the client send.</summary>
    [Fact]
    public async Task HandOver_TenTokensThatWait_AreGoneWithTheirLinks()
    {
        _desk.ConfirmsAnEnd = false;
        HubTokenLink link = await OpenedForOneTokenAsync(waiting: 10);
        // Nobody has to come for that.
        await _desk.HasLeftTheSession.WaitAsync(s_longEnough, Cancel);
        await _desk.AllowMoreAsync();
        _desk.Allowed = 100;

        (await HandOverAsync(link, token: new AccessToken("new", s_token.ExpiresOn))).ShouldBeNull();
        // It comes behind that permission, so whatever that has set free would have come before.
        await _desk.EndAsync(Ended.LinkBack);
        await _desk.HasLeft.WaitAsync(s_longEnough, Cancel);
        (await HandOverAsync(link, token: new AccessToken("last", s_token.ExpiresOn))).ShouldBeNull();

        HandedOver next = await SoonAsync(_desk.NextAsync(Cancel));
        (next.Token, next.Links).ShouldBe(("new", 2));
        HandedOver last = await SoonAsync(_desk.NextAsync(Cancel));
        (last.Token, last.Links).ShouldBe(("last", 3));
    }

    /// <summary>The answer comes after its caller has gone, so nothing is open for that token any more.</summary>
    [Fact]
    public async Task HandOver_AfterALateAnswer_CountsOneLess()
    {
        _desk.Status = null;
        HubTokenLink link = await OpenedAsync();
        HandedOver late = await GiveUpAsync(link);
        for (int i = 0; i < 8; i++)
        {
            await GiveUpAsync(link);
        }
        await _desk.AnswerAsync(late.Request, 202);
        _desk.Status = 202;
        (await HandOverAsync(link)).ShouldBeNull(); // Its answer comes behind the late one.
        await SoonAsync(_desk.NextAsync(Cancel));
        _desk.Status = null;
        (await GiveUpAsync(link)).Links.ShouldBe(1);
        (await GiveUpAsync(link)).Links.ShouldBe(1); // Nine were left before it, and now there are ten.
        _desk.Status = 202;

        (await HandOverAsync(link)).ShouldBeNull();

        (await SoonAsync(_desk.NextAsync(Cancel))).Links.ShouldBe(2);
    }

    [Fact]
    public async Task HandOver_WaitingWhileTheLimitIsReached_HearsThatTheLinksAreOver()
    {
        _desk.Status = null;
        HubTokenLink link = await OpenedAsync();
        Task<HubEnding?> asking = HandOverAsync(link);
        await SoonAsync(_desk.NextAsync(Cancel));
        for (int i = 0; i < 9; i++)
        {
            await GiveUpAsync(link);
        }
        asking.IsCompleted.ShouldBeFalse();

        await GiveUpAsync(link);

        (await asking).ShouldBe(Refusal(HubEndingKind.Other));
    }

    /// <summary>Their tokens never went out, so the hub owes no answer.</summary>
    [Fact]
    public async Task HandOver_ManyGivenUpWhileTheLinksOpen_DoNotCount()
    {
        TaskCompletionSource opens = new();
        _desk.OpensAfter = opens.Task;
        HubTokenLink link = await OpenedAsync();
        for (int i = 0; i < 12; i++)
        {
            using CancellationTokenSource stop = new();
            Task<HubEnding?> asking = HandOverAsync(link, stop.Token);
            await stop.CancelAsync();
            (await asking).ShouldBe(Refusal(HubEndingKind.GivenUp));
        }
        opens.SetResult();

        (await HandOverAsync(link)).ShouldBeNull();

        (await SoonAsync(_desk.NextAsync(Cancel))).Links.ShouldBe(1);
    }

    /// <summary>Those that somebody waits for do not count: many hubs of a namespace can share a connection.</summary>
    [Fact]
    public async Task HandOver_ManyAtTheSameTime_AllShareTheLinks()
    {
        _desk.Status = null;
        HubTokenLink link = await OpenedAsync();
        List<(Task<HubEnding?> Asking, HandedOver Came)> all = [];
        for (int i = 0; i < 20; i++)
        {
            Task<HubEnding?> asking = HandOverAsync(link);
            all.Add((asking, await SoonAsync(_desk.NextAsync(Cancel))));
        }

        foreach ((_, HandedOver came) in all)
        {
            await _desk.AnswerAsync(came.Request, 202);
        }

        foreach ((Task<HubEnding?> asking, HandedOver came) in all)
        {
            (await asking).ShouldBeNull();
            came.Links.ShouldBe(1);
        }
    }

    /// <summary>A hub can close links on which nothing happens. The next token is not the one that finds out.</summary>
    [Theory]
    [InlineData(Ended.LinkBack)]
    [InlineData(Ended.LinkThere)]
    [InlineData(Ended.Session)]
    internal async Task HandOver_LinksThatEndedMeanwhile_OpensNewOnes(Ended ended)
    {
        HubTokenLink link = await OpenedAsync();
        (await HandOverAsync(link)).ShouldBeNull();
        (await SoonAsync(_desk.NextAsync(Cancel))).Links.ShouldBe(1);
        await _desk.EndAsync(ended);
        await _desk.HasLeft.WaitAsync(s_longEnough, Cancel);

        (await HandOverAsync(link)).ShouldBeNull();

        (await SoonAsync(_desk.NextAsync(Cancel))).Links.ShouldBe(2);
    }

    [Fact]
    public async Task HandOver_HubThatEndsTheSession_SaysWhatTheHubHasSaid()
    {
        _desk.Status = null;
        HubTokenLink link = await OpenedAsync();
        Task<HubEnding?> asking = HandOverAsync(link);
        await SoonAsync(_desk.NextAsync(Cancel));

        await _desk.EndAsync("com.microsoft:server-busy");

        (await asking).ShouldBe(Refusal(HubEndingKind.Busy, HubCondition.ServerBusy));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task HandOver_ConnectionThatEnds_SaysWhyThatEnded(bool isInTheMiddle)
    {
        _desk.Status = null;
        HubTokenLink link = await OpenedAsync();
        Task<HubEnding?>? asking = isInTheMiddle ? HandOverAsync(link) : null;
        if (isInTheMiddle)
        {
            await SoonAsync(_desk.NextAsync(Cancel));
        }

        await _hub!.CloseAsync("com.microsoft:server-busy"); // It was started above.
        await SoonAsync(_connection!.Ended);

        (await (asking ?? HandOverAsync(link))).ShouldBe(Refusal(HubEndingKind.Busy, HubCondition.ServerBusy));
    }

    /// <summary>
    /// Memory runs out as the connection writes. That ends the connection, and the hand-over with it. The next hand-over hears the same.
    /// </summary>
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task HandOver_WriteLacksMemory_EndsWithTheConnection(bool areTheLinksOpen, bool isInsideAnother)
    {
#pragma warning disable CA2201, MA0012 // It stands in for the runtime's.
        OutOfMemoryException lack = new("made up");
#pragma warning restore CA2201, MA0012
        ToldClient? client = null;
        // The outer one's text can say anything, so it goes no further.
        Exception failure = isInsideAnother ? new IOException(Secret, lack) : lack;
        HubTokenLink link = await OpenedAsync(on: inner => client = new ToldClient(inner) { Failure = failure });
        if (areTheLinksOpen)
        {
            (await HandOverAsync(link)).ShouldBeNull();
        }
        client.ShouldNotBeNull().CannotWrite = true;

        (await HandOverAsync(link)).ShouldBe(Refusal(HubEndingKind.ConnectionLacksMemory));
        (await HandOverAsync(link)).ShouldBe(Refusal(HubEndingKind.ConnectionLacksMemory));

        HubConnectionEnd end = _connection!.HowItEnded.ShouldNotBeNull(); // It was opened above.
        end.Kind.ShouldBe(HubEndingKind.ConnectionLacksMemory);
        OutOfMemoryException kept = end.Lack.ShouldNotBeNull();
        ReferenceEquals(kept, lack).ShouldBe(!isInsideAnother);
        kept.ToString().Contains(Secret, StringComparison.Ordinal).ShouldBeFalse();
    }

    /// <summary>
    /// The connection is over because the hub was silent. The library still reads from it, and does not know. Neither the one who waits nor the
    /// next one waits for the library.
    /// </summary>
    [Fact]
    public async Task HandOver_ConnectionThatEndsUnnoticedByTheLibrary_SaysWhyThatEnded()
    {
        _desk.Status = null;
        HubTokenLink link = await OpenedAsync(canBeClosed: false);
        Task<HubEnding?> asking = HandOverAsync(link);
        await SoonAsync(_desk.NextAsync(Cancel));

        _clock.Advance(HubSilence.Limit);

        (await asking).ShouldBe(Refusal(HubEndingKind.ConnectionFailed));
        (await HandOverAsync(link)).ShouldBe(Refusal(HubEndingKind.ConnectionFailed));
    }

    /// <summary>Everything is in one piece, so the client reads the end right after the answer.</summary>
    [Theory]
    [InlineData(Ended.LinkBack)]
    [InlineData(Ended.LinkThere)]
    [InlineData(Ended.Session)]
    [InlineData(null)]
    internal async Task HandOver_AnswerAndThenTheEnd_IsTheAnswer(Ended? then)
    {
        for (int i = 0; i < 20; i++)
        {
            await using HubTokenLinkTests one = new();
            one._desk.Status = null;
            HubTokenLink link = await one.OpenedAsync();
            Task<HubEnding?> asking = HandOverAsync(link);
            HandedOver came = await SoonAsync(one._desk.NextAsync(Cancel));

            await one._desk.AnswerAsync(came.Request, 401, then: one._desk.EndOf(then));

            (await asking).ShouldBe(Refusal(HubEndingKind.TokenRefused));
        }
    }

    /// <summary>Both hear the same reason, and the links that the next one opens are there for the one after it too.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HandOver_TwoWhoseLinksEnd_BothHearWhyAndTheNextTwoShareNewLinks(bool isTheSession)
    {
        _desk.Status = null;
        HubTokenLink link = await OpenedAsync();
        Task<HubEnding?> first = HandOverAsync(link);
        Task<HubEnding?> second = HandOverAsync(link);
        await SoonAsync(_desk.NextAsync(Cancel));
        await SoonAsync(_desk.NextAsync(Cancel));

        await (
            isTheSession ? _desk.EndAsync("com.microsoft:server-busy") : _desk.DetachAsync("com.microsoft:server-busy")
        );

        HubEnding busy = Refusal(HubEndingKind.Busy, HubCondition.ServerBusy);
        (await first).ShouldBe(busy);
        (await second).ShouldBe(busy);
        _desk.Status = 202;
        (await HandOverAsync(link)).ShouldBeNull();
        (await HandOverAsync(link)).ShouldBeNull();
        (await SoonAsync(_desk.NextAsync(Cancel))).Links.ShouldBe(2);
        (await SoonAsync(_desk.NextAsync(Cancel))).Links.ShouldBe(2);
    }

    /// <summary>A token whose caller has gone is not sent once the links are open.</summary>
    [Fact]
    public async Task HandOver_GivenUpWhileTheLinksOpen_SendsOnlyTheOthersToken()
    {
        TaskCompletionSource opens = new();
        _desk.OpensAfter = opens.Task;
        HubTokenLink link = await OpenedAsync();
        using CancellationTokenSource stop = new();
        Task<HubEnding?> given = HandOverAsync(link, stop.Token, new AccessToken("given up", s_token.ExpiresOn));
        Task<HubEnding?> other = HandOverAsync(link, token: new AccessToken("other", s_token.ExpiresOn));

        await stop.CancelAsync();
        (await given).ShouldBe(Refusal(HubEndingKind.GivenUp));
        opens.SetResult();

        (await other).ShouldBeNull();
        (await HandOverAsync(link, token: new AccessToken("last", s_token.ExpiresOn))).ShouldBeNull();
        (await SoonAsync(_desk.NextAsync(Cancel))).Token.ShouldBe("other");
        (await SoonAsync(_desk.NextAsync(Cancel))).Token.ShouldBe("last");
    }

    /// <summary>The links stay: another token is under way on them.</summary>
    [Fact]
    public async Task HandOver_GivenUp_EndsAndDisturbsNoOther()
    {
        _desk.Status = null;
        HubTokenLink link = await OpenedAsync();
        Task<HubEnding?> other = HandOverAsync(link);
        HandedOver others = await SoonAsync(_desk.NextAsync(Cancel));
        using CancellationTokenSource stop = new();
        Task<HubEnding?> asking = HandOverAsync(link, stop.Token);
        HandedOver late = await SoonAsync(_desk.NextAsync(Cancel));

        await stop.CancelAsync();

        (await asking).ShouldBe(Refusal(HubEndingKind.GivenUp));
        Task<HubEnding?> next = HandOverAsync(link);
        HandedOver came = await SoonAsync(_desk.NextAsync(Cancel));
        await _desk.AnswerAsync(late.Request, 401);
        other.IsCompleted.ShouldBeFalse();
        await _desk.AnswerAsync(came.Request, 202);
        (await next).ShouldBeNull();
        await _desk.AnswerAsync(others.Request, 404);
        (await other).ShouldBe(Refusal(HubEndingKind.NotFound));
        came.Links.ShouldBe(1);
    }

    [Fact]
    public async Task HandOver_GivenUpBefore_SendsNothing()
    {
        HubTokenLink link = await OpenedAsync();

        (
            await HandOverAsync(
                link,
                new CancellationToken(canceled: true),
                new AccessToken("given up", s_token.ExpiresOn)
            )
        ).ShouldBe(Refusal(HubEndingKind.GivenUp));

        (await HandOverAsync(link, token: new AccessToken("other", s_token.ExpiresOn))).ShouldBeNull();
        (await HandOverAsync(link, token: new AccessToken("last", s_token.ExpiresOn))).ShouldBeNull();
        (await SoonAsync(_desk.NextAsync(Cancel))).Token.ShouldBe("other");
        (await SoonAsync(_desk.NextAsync(Cancel))).Token.ShouldBe("last");
    }
}

/// <summary>The client's end of a connection, which stays open when it is closed. The hub of the test closes it.</summary>
internal sealed class DeafClient(Stream inner) : DelegatingStream(inner)
{
#pragma warning disable CA2215 // To stay open is what it is for.
    protected override void Dispose(bool disposing) { }

    public override ValueTask DisposeAsync() => ValueTask.CompletedTask;
#pragma warning restore CA2215
}
